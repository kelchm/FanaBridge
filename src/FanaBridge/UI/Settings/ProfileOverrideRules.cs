using System;
using System.Collections.Generic;
using FanaBridge.Core.Devices.Profiles;

namespace FanaBridge.UI.Settings
{
    /// <summary>
    /// Subject and profile choice carried by a rendered profile-picker item so
    /// selection acts on the attachment the picker showed rather than re-reading
    /// whatever happens to be attached when the click arrives.
    /// </summary>
    internal sealed class ProfilePickerChoice
    {
        public string WheelCode { get; }
        public string ModuleCode { get; }
        public string MatchKey { get; }
        public string OverrideKey { get; }

        public ProfilePickerChoice(string wheelCode, string moduleCode, string overrideKey)
        {
            WheelCode = wheelCode;
            ModuleCode = moduleCode;
            MatchKey = WheelProfileStore.MakeMatchKey(wheelCode, moduleCode);
            OverrideKey = overrideKey;
        }
    }

    /// <summary>
    /// Pure copy-on-write helpers for saved profile overrides and subject-bound
    /// restart prompt evaluation, kept free of WPF so they can be unit tested.
    /// Overrides are keyed by the attachment's match key
    /// (<see cref="WheelProfileStore.MakeMatchKey"/>), with values from
    /// <see cref="WheelProfileStore.MakeOverrideKey"/>. Every mutation helper
    /// returns a fresh case-insensitive map without mutating its input.
    /// </summary>
    internal static class ProfileOverrideRules
    {
        /// <summary>
        /// Returns a new override map applying a rendered picker choice for its
        /// own attachment, independent of what is currently attached.
        /// </summary>
        public static Dictionary<string, string> ApplyPickerChoice(
            IReadOnlyDictionary<string, string> overrides,
            ProfilePickerChoice choice,
            WheelProfile autoResolved)
        {
            if (choice == null || string.IsNullOrEmpty(choice.MatchKey) || string.IsNullOrEmpty(choice.OverrideKey))
                return CopyCaseInsensitive(overrides);

            return ApplySelection(overrides, choice.MatchKey, choice.OverrideKey, autoResolved);
        }

        /// <summary>
        /// Returns a new override map recording the user's profile pick for an
        /// attachment. No override is stored when the pick is what automatic
        /// resolution chooses anyway, so the attachment keeps following the default.
        /// </summary>
        /// <param name="autoResolved">What resolution picks with no override.</param>
        public static Dictionary<string, string> ApplySelection(
            IReadOnlyDictionary<string, string> overrides, string matchKey,
            string selectedOverrideKey, WheelProfile autoResolved)
        {
            var next = CopyCaseInsensitive(overrides);
            if (string.IsNullOrEmpty(matchKey))
                return next;

            string autoOverrideKey = autoResolved != null
                ? WheelProfileStore.MakeOverrideKey(autoResolved)
                : null;

            if (string.Equals(selectedOverrideKey, autoOverrideKey, StringComparison.OrdinalIgnoreCase))
                next.Remove(matchKey);
            else
                next[matchKey] = selectedOverrideKey;

            return next;
        }

        /// <summary>
        /// Returns a new override map with <paramref name="matchKey"/> pinned to
        /// <paramref name="overrideKey"/> (used when the wizard saves a new profile).
        /// </summary>
        public static Dictionary<string, string> WithOverride(
            IReadOnlyDictionary<string, string> overrides, string matchKey, string overrideKey)
        {
            var next = CopyCaseInsensitive(overrides);
            if (!string.IsNullOrEmpty(matchKey))
                next[matchKey] = overrideKey;
            return next;
        }

        /// <summary>
        /// Returns a new override map with the deleted profile's override cleared —
        /// only when that override named the deleted profile, so a pin to some
        /// other profile survives. Sets <paramref name="removed"/> to true when an
        /// override was removed.
        /// </summary>
        /// <param name="matchKey">The deleted profile's own attachment, not
        /// whatever happens to be attached when the delete completes.</param>
        public static Dictionary<string, string> ClearAfterDelete(
            IReadOnlyDictionary<string, string> overrides, string matchKey,
            string deletedOverrideKey, out bool removed)
        {
            var next = CopyCaseInsensitive(overrides);
            if (string.IsNullOrEmpty(matchKey))
            {
                removed = false;
                return next;
            }

            removed = next.TryGetValue(matchKey, out var stored)
                && string.Equals(stored, deletedOverrideKey, StringComparison.OrdinalIgnoreCase)
                && next.Remove(matchKey);
            return next;
        }

        /// <summary>
        /// Evaluates whether editing <paramref name="wheelCode"/> /
        /// <paramref name="moduleCode"/> requires a SimHub restart prompt — always
        /// scoped to the edited attachment rather than whatever happens to be
        /// attached now.
        /// </summary>
        public static bool TryEvaluateSubjectRestartPrompt(
            string wheelCode,
            string moduleCode,
            IReadOnlyDictionary<string, string> overrides,
            WheelCapabilities registeredCapabilities,
            Func<string, string, bool> isDeviceAwaitingRestart,
            out string reason,
            out string detail)
        {
            reason = null;
            detail = null;
            if (string.IsNullOrEmpty(wheelCode))
                return false;

            string matchKey = WheelProfileStore.MakeMatchKey(wheelCode, moduleCode);
            string overrideKey = null;
            if (!string.IsNullOrEmpty(matchKey) && overrides != null)
                overrides.TryGetValue(matchKey, out overrideKey);

            var profile = WheelProfileStore.Resolve(wheelCode, moduleCode, overrideKey, out _);
            var caps = profile != null ? new WheelCapabilities(profile) : WheelCapabilities.None;
            if (caps.Name == null)
                return false;

            if (registeredCapabilities == null)
            {
                if (isDeviceAwaitingRestart != null && isDeviceAwaitingRestart(wheelCode, moduleCode))
                {
                    reason = "This profile needs a new SimHub device";
                    detail = "SimHub hasn't loaded it yet. Restarting SimHub makes it available to add.";
                    return true;
                }
                return false;
            }

            string restartReason = caps.GetRestartReason(registeredCapabilities);
            if (restartReason != null)
            {
                reason = restartReason;
                detail = "SimHub builds this device's LED editor, Screen and Tuning tabs, and its name in the Devices list once, and only rebuilds them when it restarts.";
                return true;
            }

            return false;
        }

        private static Dictionary<string, string> CopyCaseInsensitive(
            IReadOnlyDictionary<string, string> source)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (source != null)
                foreach (var kv in source)
                    if (kv.Key != null)
                        result[kv.Key] = kv.Value;
            return result;
        }
    }
}
