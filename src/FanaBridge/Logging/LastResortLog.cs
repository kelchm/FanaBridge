using System;

namespace FanaBridge.Logging
{
    /// <summary>
    /// Reports a failure that may itself be a missing or refused library.
    /// SimHub's logger is a log4net type, so code that names it can't run when
    /// FanaBridge and SimHub disagree on log4net. This reaches it by reflection.
    /// </summary>
    internal static class LastResortLog
    {
        /// <summary>Never throws; false when SimHub's logger didn't take it.</summary>
        public static bool Error(string message, Exception ex = null)
        {
            try
            {
                object log = Type.GetType("SimHub.Logging, SimHub.Logging", throwOnError: true)
                    .GetProperty("Current").GetValue(null);
                log.GetType().GetMethod("Error", new[] { typeof(object) })
                    .Invoke(log, new object[] { message + " " + ex });
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
