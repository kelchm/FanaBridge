using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FanaBridge.Core.Tuning
{
    /// <summary>
    /// Force feedback adjustment by button: pick a setting, step it up or
    /// down, switch setups, undo. Presses only record what is wanted; one
    /// background job at a time talks to the base, so a press never waits for
    /// it, and presses close together go out as one write.
    ///
    /// A value is only ever written to the setup it was chosen on. On Auto
    /// Setup nothing is changed, because the game owns those values.
    /// </summary>
    public sealed class ForceFeedbackControls
    {
        // Presses this close together are one write; a long run of them still
        // goes out this often, so the wheel follows along.
        internal const int REST_MS = 120;
        internal const int MAX_WAIT_MS = 400;
        // A base without tuning support never answers, and each read holds the
        // transport for up to a second. After these, only a press asks again.
        internal const int LOAD_ATTEMPTS = 3;
        internal const int LOAD_RETRY_MS = 5000;

        private const string AutoSetupText = "Auto Setup can't be changed. Pick another setup first.";
        private const string AutoSetupNotSavedText = "Auto Setup can't be saved. Pick another setup first.";
        private const string SavedText = "Saved to the base.";
        private const string NoReplyText = "The base didn't return its tuning settings.";

        private readonly FanatecTuningController _controller;
        private readonly Func<bool> _available;
        private readonly Func<bool> _sensitivityKnown;
        private readonly Action<string> _logWarn;

        // Everything below is under _lock, which is a leaf: nothing is sent,
        // read, tapped or logged while holding it.
        private readonly object _lock = new object();
        private readonly Queue<(Action<object> Job, object Session)> _jobs = new Queue<(Action<object>, object)>();
        private readonly Dictionary<ForceFeedbackSetting, int> _targets = new Dictionary<ForceFeedbackSetting, int>();
        private readonly Dictionary<byte, byte[]> _originals = new Dictionary<byte, byte[]>();
        private bool _jobRunning;
        private bool _flushQueued;
        // A read that only finds out what the base holds is waiting or running.
        private bool _loadQueued;
        private long _firstPressMs;
        private long _lastPressMs;
        private byte[] _state;
        private ForceFeedbackSetting _selected = ForceFeedbackSetting.Strength;
        private string _message = "";
        private IDisposable _observation;
        // Replaced on every reset, so work started for an earlier connection
        // can tell that its result no longer counts.
        private object _session = new object();
        // The connection _state came from. Changes go to that one only.
        private object _connection;
        // Setup switches and undos not finished yet, and the presses made
        // since. While there are any, a press waits its turn behind them.
        private int _inOrder;
        // Counts the switches and undos that failed. A press waiting behind one
        // is dropped: it was meant for what should have come of it.
        private int _failures;
        // Counts the writes that failed. A save waiting behind one is dropped too.
        private int _writeFailures;
        // Counts the reads the base didn't answer. What was waiting behind one
        // gives up too, as each read holds the transport for up to a second.
        private int _unanswered;
        private bool _active;
        private int _loadAttempts;
        private long _nextLoadMs;

        // Test seams.
        internal Action<Action> RunInBackground = job => Task.Run(job);
        internal Action<int> Sleep = Thread.Sleep;
        internal Func<long> ClockMs = () => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        /// <param name="controller">Talks to the base.</param>
        /// <param name="available">Whether the base may be read and written now. Called from any thread.</param>
        /// <param name="sensitivityKnown">Whether the connected base's sensitivity scale is known.</param>
        /// <param name="logWarn">Optional warning logger.</param>
        public ForceFeedbackControls(
            FanatecTuningController controller,
            Func<bool> available,
            Func<bool> sensitivityKnown,
            Action<string> logWarn = null)
        {
            _controller = controller ?? throw new ArgumentNullException(nameof(controller));
            _available = available ?? throw new ArgumentNullException(nameof(available));
            _sensitivityKnown = sensitivityKnown ?? throw new ArgumentNullException(nameof(sensitivityKnown));
            _logWarn = logWarn ?? (_ => { });
        }

        // ── What to show ─────────────────────────────────────────────────

        /// <summary>The setting the up and down controls act on.</summary>
        public ForceFeedbackSetting Selected { get { lock (_lock) return _selected; } }

        /// <summary>Why the last press changed nothing, or that the settings were saved, or empty.</summary>
        public string Message { get { lock (_lock) return _message; } }

        /// <summary>The setup in use, as the wheel's menu names it, or empty when not known.</summary>
        public string SetupName
        {
            get
            {
                lock (_lock)
                    return _state == null ? "" : TuningReport.SetupName(
                        TuningReport.IsStandardMenu(_state), TuningReport.SetupNumber(_state));
            }
        }

        /// <summary>
        /// A setting's value as text, or empty when not known. A value chosen
        /// but not yet written shows at once.
        /// </summary>
        public string ValueText(ForceFeedbackSetting setting)
        {
            // An angle worked out on an unknown scale would be a wrong one.
            if (setting == ForceFeedbackSetting.Sensitivity && !_sensitivityKnown()) return "";
            lock (_lock)
            {
                int? value = ValueLocked(setting);
                return value == null ? "" : setting.Format(value.Value);
            }
        }

        private int? ValueLocked(ForceFeedbackSetting setting) =>
            _targets.TryGetValue(setting, out int target) ? target
            : _state != null ? setting.Read(_state) : null;

        // ── Following the base ───────────────────────────────────────────

        /// <summary>
        /// Called every frame. Starts following the base once it can be
        /// reached and lets go when it can't. Never waits for the base.
        /// </summary>
        public void Tick()
        {
            if (!_available())
            {
                bool wasActive;
                lock (_lock) wasActive = _active;
                // The same base may be back in a moment, after a hardware test
                // say, so what undo goes back to is kept.
                if (wasActive) LetGo(forgetOriginals: false);
                return;
            }

            lock (_lock)
            {
                _active = true;
                if (_state != null || _jobRunning || _loadAttempts >= LOAD_ATTEMPTS) return;
                long now = ClockMs();
                if (_loadAttempts > 0 && now < _nextLoadMs) return;
                _loadAttempts++;
                _nextLoadMs = now + LOAD_RETRY_MS;
            }
            EnqueueLoad();
        }

        /// <summary>
        /// Forgets everything known about the base. For a connection that came
        /// or went: what follows may be another base.
        /// </summary>
        public void Reset() => LetGo(forgetOriginals: true);

        private void LetGo(bool forgetOriginals)
        {
            IDisposable observation;
            lock (_lock)
            {
                observation = _observation;
                _observation = null;
                _session = new object();
                _active = false;
                _state = null;
                _targets.Clear();
                if (forgetOriginals) _originals.Clear();
                _connection = null;
                _inOrder = 0;
                _message = "";
                _loadAttempts = 0;
                // The queued jobs belong to the session that just ended.
                _flushQueued = false;
                _loadQueued = false;
            }
            observation?.Dispose();
        }

        // Presses while nothing is known share one read: each unanswered one
        // holds the transport for up to a second.
        private void EnqueueLoad()
        {
            lock (_lock)
            {
                if (_loadQueued) return;
                _loadQueued = true;
            }
            Enqueue(session =>
            {
                try { CurrentOrLoad(session); }
                finally
                {
                    lock (_lock)
                        if (ReferenceEquals(session, _session)) _loadQueued = false;
                }
            });
        }

        private void Load(object session)
        {
            bool observing;
            lock (_lock) observing = _observation != null;
            if (!observing)
            {
                // Taken first: if the connection changes in between, changes are refused.
                var connection = _controller.Connection;
                var observation = _controller.Observe(report => Accept(report, session));
                bool stale;
                lock (_lock)
                {
                    stale = !ReferenceEquals(session, _session);
                    if (!stale)
                    {
                        _observation = observation;
                        _connection = connection;
                    }
                }
                if (stale)
                {
                    observation.Dispose();
                    return;
                }
            }

            var state = _controller.ReadTuningStateRaw();
            if (state != null)
            {
                Accept(state, session);
                return;
            }
            Say(NoReplyText, session);
            lock (_lock)
                if (ReferenceEquals(session, _session)) _unanswered++;
        }

        // Runs on the transport's reader thread for reports the base pushes.
        private void Accept(byte[] report, object session)
        {
            lock (_lock)
            {
                if (!ReferenceEquals(session, _session)) return;
                byte setup = TuningReport.SetupByte(report);
                if (_state != null && TuningReport.SetupByte(_state) != setup)
                    _targets.Clear();
                if (_state == null && _message == NoReplyText)
                    _message = "";
                // What was saved is no longer what the base is using.
                if (_message == SavedText && _state != null && !TuningReport.SameValues(_state, report))
                    _message = "";
                _state = report;
                _loadAttempts = 0;
                if (!_originals.ContainsKey(setup))
                    _originals[setup] = (byte[])report.Clone();
            }
        }

        private void Say(string message, object session)
        {
            lock (_lock)
                if (ReferenceEquals(session, _session)) _message = message;
        }

        // ── Controls ─────────────────────────────────────────────────────

        /// <summary>Selects the next (+1) or previous (-1) setting, wrapping around.</summary>
        public void SelectSetting(int direction)
        {
            var all = ForceFeedbackSetting.All.Where(IsAdjustable).ToList();
            lock (_lock)
            {
                int at = all.IndexOf(_selected);
                _selected = at < 0 ? all[0] : all[(at + (direction > 0 ? 1 : all.Count - 1)) % all.Count];
                _message = "";
            }
        }

        /// <summary>Steps the selected setting up (+1) or down (-1).</summary>
        public void AdjustSelected(int direction) => Adjust(Selected, direction);

        /// <summary>
        /// Selects a setting and steps it up (+1) or down (-1), by its smallest
        /// step for a <paramref name="fine"/> press.
        /// </summary>
        public void Adjust(ForceFeedbackSetting setting, int direction, bool fine = false)
        {
            if (!_available()) return;
            bool waits;
            int failures;
            lock (_lock)
            {
                failures = _failures;
                waits = _inOrder > 0;
                if (waits) _selected = setting;
            }
            // It belongs after the switch or undo asked for before it.
            if (waits) EnqueueInOrder(session =>
            {
                lock (_lock)
                    if (failures != _failures) return;
                AdjustNow(setting, direction, fine, session);
            });
            else AdjustNow(setting, direction, fine, null);
        }

        // session: the one it was pressed in, when it had to wait. Null: now.
        private void AdjustNow(ForceFeedbackSetting setting, int direction, bool fine, object session)
        {
            bool adjustable = IsAdjustable(setting);
            bool known;
            lock (_lock)
            {
                if (session != null && !ReferenceEquals(session, _session)) return;
                known = _state != null;
                if (known)
                {
                    if (!adjustable)
                    {
                        _message = setting.Name + " can't be changed on this base yet.";
                        return;
                    }
                    _selected = setting;
                    if (TuningReport.IsAutoSetup(_state))
                    {
                        _message = AutoSetupText;
                        return;
                    }
                    int? value = ValueLocked(setting);
                    if (value == null)
                    {
                        _message = "The base reports a " + setting.Name + " value FanaBridge doesn't know.";
                        return;
                    }

                    _message = "";
                    _targets[setting] = setting.Next(value.Value, direction, fine);
                    _lastPressMs = ClockMs();
                    if (_flushQueued) return;
                    _flushQueued = true;
                    _firstPressMs = _lastPressMs;
                }
            }

            // Nothing known yet: this press only finds out where the setting is.
            if (known) Enqueue(FlushOnceRested);
            else EnqueueLoad();
        }

        /// <summary>
        /// Moves to the next (+1) or previous (-1) setup, stopping at the ends.
        /// Skips Auto Setup, which has its own control.
        /// </summary>
        public void StepSetup(int direction) => SwitchSetup(state =>
        {
            int last = TuningReport.IsStandardMenu(state) ? 0x02 : 0x06;
            int wanted = TuningReport.SetupNumber(state) + (direction > 0 ? 1 : -1);
            return (byte)Math.Max(0x02, Math.Min(last, wanted));
        });

        /// <summary>Switches to a setup: 1 is Auto Setup, 2 to 6 are Setup 1 to 5.</summary>
        public void SelectSetup(byte setupNumber) => SwitchSetup(_ => setupNumber);

        private void SwitchSetup(Func<byte[], byte> choose)
        {
            if (!_available()) return;
            int unanswered = Unanswered;
            EnqueueInOrder(session =>
            {
                // What was chosen on this setup belongs to it, so it goes first.
                Flush(session);
                var state = CurrentOrLoad(session, unanswered);
                if (state == null)
                {
                    DropWaiting(session);
                    return;
                }

                byte setup = choose(state);
                if (setup == TuningReport.SetupNumber(state))
                {
                    Say("", session);
                    return;
                }
                var result = _controller.SelectSetup(setup, ConnectionOf(session));
                Finish(result, session);
                if (result.Status != TuningWriteStatus.Applied) DropWaiting(session);
            });
        }

        /// <summary>
        /// Switches to a setup in turn with the presses, for the settings page.
        /// Nothing is sent when <paramref name="expectedConnection"/> has ended.
        /// </summary>
        /// <param name="done">Always told how it went, on any thread.</param>
        public void SelectSetup(byte setupNumber, object expectedConnection, Action<TuningWriteResult> done) =>
            Send(() => _controller.SelectSetup(setupNumber, expectedConnection), done);

        /// <summary>
        /// Writes values in turn with the presses, for the settings page:
        /// presses made before it are written first, so an older one can't
        /// replace it. The setup and connection expected work as in
        /// <see cref="FanatecTuningController.WriteFields"/>.
        /// </summary>
        /// <param name="done">Always told how it went, on any thread.</param>
        public void Write(
            IReadOnlyList<KeyValuePair<TuningField, byte>> changes, byte? expectedSetup, object expectedConnection,
            Action<TuningWriteResult> done) =>
            Send(() => _controller.WriteFields(changes, expectedSetup, expectedConnection), done);

        private void Send(Func<TuningWriteResult> send, Action<TuningWriteResult> done)
        {
            if (!_available())
            {
                done(new TuningWriteResult(TuningWriteStatus.NotConnected, null));
                return;
            }
            EnqueueInOrder(session =>
            {
                TuningWriteResult result;
                try
                {
                    Flush(session);
                    result = send();
                }
                catch
                {
                    done(new TuningWriteResult(TuningWriteStatus.SendFailed, null));
                    throw;
                }

                // Not connected may only mean the page was behind: what is known
                // here then belongs to the new connection.
                if (result.Status != TuningWriteStatus.NotConnected)
                {
                    bool following;
                    lock (_lock) following = _observation != null;
                    if (following) Finish(result, session);
                    if (result.Status != TuningWriteStatus.Applied) DropWaiting(session);
                }
                done(result);
            });
        }

        /// <summary>
        /// Puts the force feedback settings of the setup in use back to what
        /// they were when FanaBridge first saw it on this connection. Presses
        /// made before it don't outlast it; those made after it do.
        /// </summary>
        /// <param name="expectedSetup">Only undo while this setup is in use. Null: whichever is.</param>
        /// <param name="expectedConnection">
        /// Only undo on this <see cref="FanatecTuningController.Connection"/>; on another, nothing is
        /// changed and the result is <see cref="TuningWriteStatus.NotConnected"/>. Null: whichever is in use.
        /// </param>
        /// <param name="done">Told how it went if anything had to be done, on the background job's thread.</param>
        public void Undo(
            byte? expectedSetup = null, object expectedConnection = null, Action<TuningWriteResult> done = null)
        {
            if (!_available()) return;
            int unanswered = Unanswered;
            EnqueueInOrder(session =>
            {
                var state = CurrentOrLoad(session, unanswered);
                var connection = ConnectionOf(session);
                // Asked for looking at another connection's values, so this one's are left alone.
                if (expectedConnection != null && !ReferenceEquals(expectedConnection, connection))
                {
                    DropWaiting(session);
                    done?.Invoke(new TuningWriteResult(TuningWriteStatus.NotConnected, null));
                    return;
                }
                lock (_lock)
                    if (ReferenceEquals(session, _session)) _targets.Clear();
                if (state == null)
                {
                    DropWaiting(session);
                    return;
                }
                if (TuningReport.IsAutoSetup(state))
                {
                    Say(AutoSetupText, session);
                    return;
                }

                var changes = UndoFor(state);
                if (changes.Count == 0)
                {
                    Say("Nothing to undo.", session);
                    return;
                }
                byte setup = TuningReport.SetupByte(state);
                var result = expectedSetup != null && expectedSetup != setup
                    ? new TuningWriteResult(TuningWriteStatus.SetupChanged, state)
                    : _controller.WriteFields(changes, setup, connection);
                Finish(result, session);
                if (result.Status != TuningWriteStatus.Applied) DropWaiting(session);
                done?.Invoke(result);
            });
        }

        /// <summary>
        /// Has the base store its tuning settings, so that an emergency stop
        /// doesn't lose them. Presses made before it are written first. If one of
        /// those fails, or on Auto Setup, nothing is saved and the result is
        /// <see cref="TuningWriteStatus.Refused"/>.
        /// </summary>
        /// <param name="expectedSetup">Only save while this setup is in use. Null: whichever is.</param>
        /// <param name="expectedConnection">Only save on this connection, as in <see cref="Undo"/>.</param>
        /// <param name="done">Told how it went, on the background job's thread.</param>
        public void Save(
            byte? expectedSetup = null, object expectedConnection = null, Action<TuningWriteResult> done = null)
        {
            if (!_available()) return;
            int failures, writeFailures, unanswered = Unanswered;
            lock (_lock)
            {
                failures = _failures;
                writeFailures = _writeFailures;
            }
            EnqueueInOrder(session =>
            {
                var state = CurrentOrLoad(session, unanswered);
                var connection = ConnectionOf(session);
                if (expectedConnection != null && !ReferenceEquals(expectedConnection, connection))
                {
                    done?.Invoke(new TuningWriteResult(TuningWriteStatus.NotConnected, null));
                    return;
                }
                if (state == null)
                {
                    done?.Invoke(new TuningWriteResult(TuningWriteStatus.ReadFailed, null));
                    return;
                }
                byte setup = TuningReport.SetupByte(state);
                if (TuningReport.IsAutoSetup(state))
                {
                    Say(AutoSetupNotSavedText, session);
                    done?.Invoke(new TuningWriteResult(
                        expectedSetup != null && expectedSetup != setup
                            ? TuningWriteStatus.SetupChanged : TuningWriteStatus.Refused, state));
                    return;
                }

                Flush(session);
                // The message already says what went wrong.
                bool lost;
                lock (_lock)
                {
                    lost = failures != _failures || writeFailures != _writeFailures;
                    if (lost && ReferenceEquals(session, _session)) state = _state;
                }
                if (lost)
                {
                    done?.Invoke(new TuningWriteResult(TuningWriteStatus.Refused, state));
                    return;
                }

                var result = _controller.Save(expectedSetup ?? setup, connection);
                Finish(result, session);
                Say(SaveMessageFor(result.Status), session);
                done?.Invoke(result);
            });
        }

        private static string SaveMessageFor(TuningWriteStatus status)
        {
            switch (status)
            {
                case TuningWriteStatus.Applied: return SavedText;
                case TuningWriteStatus.SetupChanged: return "Nothing was saved: the setup changed first.";
                case TuningWriteStatus.NotConnected:
                case TuningWriteStatus.ReadFailed: return MessageFor(status);
                default: return "The save couldn't be confirmed.";
            }
        }

        /// <summary>
        /// What would put the force feedback settings in <paramref name="state"/>
        /// back to what its setup held when FanaBridge first saw it on this
        /// connection. Empty when they are the same, and on Auto Setup.
        /// </summary>
        public IReadOnlyList<KeyValuePair<TuningField, byte>> UndoFor(byte[] state)
        {
            byte[] original;
            lock (_lock)
                if (!_originals.TryGetValue(TuningReport.SetupByte(state), out original)
                    || TuningReport.IsAutoSetup(state))
                    return new KeyValuePair<TuningField, byte>[0];

            // Raw bytes, so a value this version can't name goes back too.
            return ForceFeedbackSetting.All
                .Where(s => s.Field.Raw(state) != s.Field.Raw(original))
                .Select(s => new KeyValuePair<TuningField, byte>(s.Field, s.Field.Raw(original)))
                .ToList();
        }

        private bool IsAdjustable(ForceFeedbackSetting setting) =>
            setting != ForceFeedbackSetting.Sensitivity || _sensitivityKnown();

        // ── Talking to the base (background job only) ────────────────────

        // For a session that has ended this is an object no connection matches.
        private object ConnectionOf(object session)
        {
            lock (_lock) return ReferenceEquals(session, _session) ? _connection : session;
        }

        private int Unanswered { get { lock (_lock) return _unanswered; } }

        // unanswered: the count when it was asked for. The base isn't read
        // again when a read since then went without an answer.
        private byte[] CurrentOrLoad(object session, int? unanswered = null)
        {
            lock (_lock)
            {
                if (!ReferenceEquals(session, _session)) return null;
                if (_state != null) return _state;
                if (unanswered != null && unanswered != _unanswered) return null;
            }
            Load(session);
            lock (_lock) return ReferenceEquals(session, _session) ? _state : null;
        }

        private void FlushOnceRested(object session)
        {
            while (true)
            {
                lock (_lock)
                {
                    long now = ClockMs();
                    if (now - _lastPressMs >= REST_MS || now - _firstPressMs >= MAX_WAIT_MS) break;
                }
                Sleep(20);
            }
            lock (_lock) _flushQueued = false;
            Flush(session);
        }

        private void Flush(object session)
        {
            Dictionary<ForceFeedbackSetting, int> sent;
            byte setup;
            lock (_lock)
            {
                if (!ReferenceEquals(session, _session) || _state == null || _targets.Count == 0) return;
                sent = new Dictionary<ForceFeedbackSetting, int>(_targets);
                setup = TuningReport.SetupByte(_state);
                // Up and back down again, or already at the end of the range.
                if (sent.All(t => t.Key.Read(_state) == t.Value))
                {
                    _targets.Clear();
                    return;
                }
            }

            var changes = sent
                .Select(t => new KeyValuePair<TuningField, byte>(t.Key.Field, t.Key.Encode(t.Value)))
                .ToList();
            var result = _controller.WriteFields(changes, setup, ConnectionOf(session));
            Finish(result, session, sent);
            if (result.Status != TuningWriteStatus.Applied)
                lock (_lock)
                    if (ReferenceEquals(session, _session)) _writeFailures++;
        }

        private void Finish(
            TuningWriteResult result, object session, Dictionary<ForceFeedbackSetting, int> sent = null)
        {
            if (result.State != null) Accept(result.State, session);
            lock (_lock)
            {
                if (!ReferenceEquals(session, _session)) return;
                // Unknown again: the next press asks the base before changing anything.
                if (result.State == null) _state = null;

                if (result.Status == TuningWriteStatus.Applied)
                {
                    _message = "";
                    if (sent == null) return;
                    // One pressed further meanwhile is still wanted, and has its own write queued.
                    foreach (var target in sent)
                        if (_targets.TryGetValue(target.Key, out int now) && now == target.Value)
                            _targets.Remove(target.Key);
                    return;
                }

                _targets.Clear();
                _message = MessageFor(result.Status);
            }
        }

        private static string MessageFor(TuningWriteStatus status)
        {
            switch (status)
            {
                case TuningWriteStatus.NotConnected: return "The wheel base isn't connected.";
                case TuningWriteStatus.ReadFailed: return NoReplyText;
                case TuningWriteStatus.Refused: return "The Standard tuning menu doesn't have that setup.";
                case TuningWriteStatus.SetupChanged: return "Nothing was changed: the setup changed first.";
                case TuningWriteStatus.NotApplied: return "The base didn't take the change.";
                default: return "The change couldn't be confirmed.";
            }
        }

        // Work left over from an ended session has no say over presses made since.
        private void DropWaiting(object session)
        {
            lock (_lock)
                if (ReferenceEquals(session, _session)) _failures++;
        }

        // For what has to happen in the order it was asked for.
        private void EnqueueInOrder(Action<object> job) => Enqueue(session =>
        {
            try { job(session); }
            finally
            {
                lock (_lock)
                    if (ReferenceEquals(session, _session)) _inOrder--;
            }
        }, inOrder: true);

        private void Enqueue(Action<object> job, bool inOrder = false)
        {
            lock (_lock)
            {
                // Counted in the session it is queued for: a reset starts the count again.
                var session = _session;
                if (inOrder) _inOrder++;
                _jobs.Enqueue((job, session));
                if (_jobRunning) return;
                _jobRunning = true;
            }
            RunInBackground(RunJobs);
        }

        private void RunJobs()
        {
            while (true)
            {
                Action<object> job;
                object session;
                lock (_lock)
                {
                    if (_jobs.Count == 0)
                    {
                        _jobRunning = false;
                        return;
                    }
                    (job, session) = _jobs.Dequeue();
                }
                try { job(session); }
                catch (Exception ex)
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(session, _session))
                        {
                            _targets.Clear();
                            _failures++;
                            _message = "The change failed.";
                        }
                    }
                    _logWarn("FanatecTuning: force feedback control failed: " + ex.Message);
                }
            }
        }
    }
}
