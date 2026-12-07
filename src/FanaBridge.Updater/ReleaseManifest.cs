#nullable enable
using System;
using Newtonsoft.Json.Linq;

namespace FanaBridge.Updater
{
    /// <summary>
    /// The small JSON file published beside a release zip, e.g.
    /// <c>{"minimumSimHubVersion":"9.13.4"}</c>. Unknown fields are ignored.
    /// </summary>
    public static class ReleaseManifest
    {
        /// <summary>
        /// Reads <c>minimumSimHubVersion</c>. A manifest without the field succeeds
        /// with null; malformed JSON or a value that isn't a version fails with
        /// <paramref name="error"/> set.
        /// </summary>
        public static bool TryParse(string? json, out string? minimumSimHubVersion, out string? error)
        {
            minimumSimHubVersion = null;
            error = null;

            JObject root;
            try
            {
                root = JObject.Parse(json ?? string.Empty);
            }
            catch (Exception ex)
            {
                error = "manifest JSON is malformed: " + ex.Message;
                return false;
            }

            JToken? token = root["minimumSimHubVersion"];
            if (token == null || token.Type == JTokenType.Null)
                return true;

            string? value = token.Type == JTokenType.String ? ((string?)token)?.Trim() : null;
            if (!UpdateVersion.TryParse(value, out _))
            {
                error = "minimumSimHubVersion is not a version: " + token.ToString(Newtonsoft.Json.Formatting.None);
                return false;
            }

            minimumSimHubVersion = value;
            return true;
        }
    }
}
