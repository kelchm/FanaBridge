#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace FanaBridge.Core.Tracing
{
    /// <summary>
    /// The process-wide HID trace. Off unless the <c>FANABRIDGE_TRACE</c>
    /// environment variable names a directory, or a tool starts a session
    /// itself. When off, every instrumented call site costs one volatile read
    /// and a null check:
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
        /// return at once. Does no I/O on the calling thread: the writer thread
        /// creates the directory and the file.
        /// </summary>
        public static void StartFromEnvironment()
        {
            if (_environmentChecked) return;
            StartFromEnvironment(Environment.GetEnvironmentVariable(EnvironmentVariable));
        }

        internal static void StartFromEnvironment(string? directory)
        {
            lock (StartLock)
            {
                if (_environmentChecked) return;
                _environmentChecked = true;
                if (string.IsNullOrWhiteSpace(directory) || _session != null) return;
                StartLocked(directory!.Trim(), "plugin", null);
            }
        }

        /// <summary>
        /// Starts a session writing a new file in <paramref name="directory"/>.
        /// <paramref name="source"/> names the writer in the header ("plugin",
        /// "lab"); <paramref name="headerFields"/> are added to the header line.
        /// Throws when a session is already active.
        /// </summary>
        public static TraceSession Start(string directory, string source,
            IReadOnlyList<KeyValuePair<string, object?>>? headerFields = null)
        {
            if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("A directory is required.", nameof(directory));
            lock (StartLock)
            {
                if (_session != null) throw new InvalidOperationException("A trace session is already active.");
                return StartLocked(directory, source, headerFields);
            }
        }

        private static TraceSession StartLocked(string directory, string source,
            IReadOnlyList<KeyValuePair<string, object?>>? headerFields)
        {
            string path = Path.Combine(directory, FileName(source, PreciseClock.UtcNow(), SafePid()));
            var session = new TraceSession(source, () => TraceSession.OpenFile(path), path, headerFields);
            Install(session);
            if (!_exitHooked)
            {
                _exitHooked = true;
                AppDomain.CurrentDomain.ProcessExit += (s, e) => Stop(TimeSpan.FromSeconds(1));
            }
            return session;
        }

        /// <summary>
        /// Detaches the active session and closes it, waiting at most
        /// <paramref name="timeout"/> for its writer. Call only from a thread
        /// that holds no FanaBridge lock.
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

        private static int SafePid()
        {
            try { using (var p = Process.GetCurrentProcess()) return p.Id; }
            catch { return 0; }
        }
    }
}
