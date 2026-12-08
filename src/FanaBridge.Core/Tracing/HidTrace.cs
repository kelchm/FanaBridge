#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace FanaBridge.Core.Tracing
{
    /// <summary>
    /// The process-wide HID trace. Off unless the <c>FANABRIDGE_TRACE</c>
    /// environment variable names a directory, or a tool starts a session
    /// itself. One session, and one writer thread, per process. When off,
    /// every instrumented call site costs one volatile read and a null check:
    /// <code>HidTrace.Session?.Sent(...)</code>
    /// See docs/hardware-testing.md.
    /// </summary>
    public static class HidTrace
    {
        /// <summary>Names the directory a SimHub session writes its trace to.</summary>
        public const string EnvironmentVariable = "FANABRIDGE_TRACE";

        private static readonly object StartLock = new object();
        private static volatile TraceSession? _session;
        private static bool _environmentChecked;
        private static bool _exitHooked;

        /// <summary>The active session, or null when tracing is off.</summary>
        public static TraceSession? Session => _session;

        /// <summary>
        /// Starts a session from <see cref="EnvironmentVariable"/> if it is set and
        /// no session is active. Reads the variable once per process; later calls
        /// return at once. Never throws and does no I/O on the calling thread: the
        /// writer thread builds the path and opens the file, and any failure
        /// there faults the trace, not the caller.
        /// </summary>
        public static void StartFromEnvironment()
        {
            if (_environmentChecked) return;
            string? directory = null;
            try { directory = Environment.GetEnvironmentVariable(EnvironmentVariable); }
            catch { }
            StartFromEnvironment(directory);
        }

        internal static void StartFromEnvironment(string? directory)
        {
            try
            {
                lock (StartLock)
                {
                    if (_environmentChecked) return;
                    _environmentChecked = true;
                    if (string.IsNullOrWhiteSpace(directory) || _session != null) return;
                    StartLocked(directory!.Trim(), "plugin", null, openOnlyWhileTransportsLive: true);
                }
            }
            catch (Exception ex)
            {
                try { Log.Warn("FanaBridge: HID trace not started: " + ex.Message); } catch { }
            }
        }

        /// <summary>
        /// Starts a session writing a new file in <paramref name="directory"/>,
        /// open until <see cref="Stop"/>. <paramref name="source"/> names the
        /// writer in the header ("plugin", "lab"); <paramref name="headerFields"/>
        /// are added to the header line. Throws when a session is already
        /// active. A path the writer cannot open faults the session
        /// (<see cref="TraceSession.Faulted"/>) instead of throwing.
        /// </summary>
        public static TraceSession Start(string directory, string source,
            IReadOnlyList<KeyValuePair<string, object?>>? headerFields = null)
        {
            if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("A directory is required.", nameof(directory));
            lock (StartLock)
            {
                if (_session != null) throw new InvalidOperationException("A trace session is already active.");
                return StartLocked(directory, source, headerFields, openOnlyWhileTransportsLive: false);
            }
        }

        private static TraceSession StartLocked(string directory, string source,
            IReadOnlyList<KeyValuePair<string, object?>>? headerFields, bool openOnlyWhileTransportsLive)
        {
            var session = TraceSession.ForDirectory(source, directory, headerFields, openOnlyWhileTransportsLive);
            Install(session);
            HookExitLocked();
            return session;
        }

        private static void HookExitLocked()
        {
            if (_exitHooked) return;
            _exitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += (s, e) =>
            {
                try { Stop(TimeSpan.FromSeconds(1)); } catch { }
            };
        }

        /// <summary>
        /// Builds a session writing a new file in <paramref name="directory"/>
        /// without making it the process's trace. Its writer opens the file
        /// at once (<see cref="TraceSession.WaitUntilOpen"/> says whether it
        /// could), and markers put on it directly are recorded, but no
        /// transport records into it until <see cref="Attach"/>. For a caller
        /// that has to know its trace can be written before it starts
        /// something it means to record, and that must not record what
        /// happens before then. Close it with <see cref="TraceSession.Close"/>
        /// if it is never attached.
        /// </summary>
        public static TraceSession Prepare(string directory, string source,
            IReadOnlyList<KeyValuePair<string, object?>>? headerFields = null)
        {
            if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("A directory is required.", nameof(directory));
            return TraceSession.ForDirectory(source, directory, headerFields, openOnlyWhileTransportsLive: false);
        }

        /// <summary>
        /// Makes a session from <see cref="Prepare"/> the process's trace:
        /// from here every transport records into it, until <see cref="Stop"/>.
        /// Throws when a session is already active.
        /// </summary>
        public static void Attach(TraceSession session)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            lock (StartLock)
            {
                if (_session != null) throw new InvalidOperationException("A trace session is already active.");
                Install(session);
                HookExitLocked();
            }
        }

        /// <summary>
        /// Detaches the active session and closes it, waiting at most
        /// <paramref name="timeout"/> for its writer. Process exit calls this
        /// with one second; plugin teardown does not (it asks for an
        /// asynchronous close instead). Call only from a thread that holds no
        /// FanaBridge lock.
        /// </summary>
        public static bool Stop(TimeSpan timeout)
        {
            TraceSession? session;
            lock (StartLock)
            {
                session = _session;
                _session = null;
            }
            return session == null || session.Close(timeout);
        }

        /// <summary>Installs a session directly (tests), or detaches with null.</summary>
        internal static void Install(TraceSession? session) => _session = session;

        /// <summary>Test hook: stops any session and lets the environment be read again.</summary>
        internal static void ResetForTest()
        {
            Stop(TimeSpan.FromSeconds(5));
            lock (StartLock) _environmentChecked = false;
        }

        /// <summary>The session file name: source, UTC start time and process id.</summary>
        internal static string FileName(string source, DateTime startUtc, int pid) =>
            "fanabridge-" + source + "-" + startUtc.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
            + "-" + pid.ToString(CultureInfo.InvariantCulture) + ".jsonl";
    }
}
