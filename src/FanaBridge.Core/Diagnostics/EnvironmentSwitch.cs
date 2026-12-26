using System;

namespace FanaBridge.Core.Diagnostics
{
    /// <summary>
    /// A developer's on/off switch in the environment of the SimHub process: on when the variable
    /// is <c>1</c> or <c>true</c>.
    /// </summary>
    public static class EnvironmentSwitch
    {
        public static bool IsOn(string variable)
        {
            try
            {
                string value = Environment.GetEnvironmentVariable(variable)?.Trim();
                return value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }
            catch (System.Security.SecurityException)
            {
                return false;
            }
        }
    }
}
