using System;
using Microsoft.Win32;

namespace SmartHdrManager
{
    /// <summary>What the app should do with Windows Night Light while HDR is on.</summary>
    public static class NightLightModes
    {
        public const string Unchanged = "Unchanged";
        public const string On = "On";
        public const string Off = "Off";

        public static string Normalize(string? mode) =>
            string.Equals(mode, On, StringComparison.OrdinalIgnoreCase) ? On
            : string.Equals(mode, Off, StringComparison.OrdinalIgnoreCase) ? Off
            : Unchanged;
    }

    /// <summary>
    /// Reads and changes the on/off state of Windows Night Light.
    ///
    /// Only the state value is touched. The separate settings value (strength, schedule, preview) is
    /// never read or written, so the user's 20 % strength and their schedule stay exactly as they are.
    /// The registry format is undocumented; <see cref="NightLightFormat"/> rejects anything it does not
    /// understand, so an unknown Windows build is left alone instead of being corrupted.
    ///
    /// All writes are serialized. No administrator rights are needed (HKCU).
    /// </summary>
    internal static class NightLightController
    {
        private const string StateKeyPath =
            @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\" +
            @"default$windows.data.bluelightreduction.bluelightreductionstate\" +
            @"windows.data.bluelightreduction.bluelightreductionstate";

        private const string ValueName = "Data";
        private const ulong TimestampStepSeconds = 2;

        private static readonly object Gate = new();
        private static ulong _highestWrittenModified;

        /// <summary>Reads the current Night Light state. Does not write anything.</summary>
        internal static bool TryRead(out NightLightState? state, out string error)
        {
            lock (Gate) return TryReadLocked(out state, out error);
        }

        /// <summary>
        /// Changes Night Light on or off. <paramref name="previous"/> is the state before the change;
        /// keep it to restore later. <paramref name="appliedModified"/> is the CloudStore timestamp of
        /// the value the app wrote (or the current one when no change was needed). Returns false only
        /// when the read or write failed.
        /// </summary>
        internal static bool TrySetEnabled(bool enabled, out bool changed, out NightLightState? previous,
                                          out ulong appliedModified, out string error)
        {
            lock (Gate)
            {
                changed = false;
                previous = null;
                appliedModified = 0;
                if (!TryReadLocked(out NightLightState? current, out error)) return false;
                previous = current;
                if (current!.Enabled == enabled)
                {
                    appliedModified = current.ModifiedUnixSeconds;
                    error = string.Empty;
                    return true;
                }
                if (!current.Usable)
                {
                    error = "Windows Night Light is not usable on this display.";
                    return false;
                }

                ulong modified = NextModified(current.ModifiedUnixSeconds);
                NightLightState updated = current
                    .WithEnabled(enabled)
                    .WithManualTransition(FileTimeNow())
                    .WithModified(modified);

                // Another writer (the user, Quick Settings, the schedule) may have changed the value
                // while we were preparing this one. Never overwrite a newer value.
                if (!TryReadLocked(out NightLightState? latest, out error)) return false;
                if (latest == null || !SameRaw(current, latest))
                {
                    error = "Windows Night Light changed while the app was preparing the change; nothing was written.";
                    return false;
                }

                if (!WriteLocked(updated, out error)) return false;
                _highestWrittenModified = modified;
                appliedModified = modified;
                changed = true;
                return true;
            }
        }

        /// <summary>
        /// Restores <paramref name="original"/> if the value still is the state this app set
        /// (<paramref name="expectedCurrentEnabled"/>) and no scheduled transition has taken over.
        /// If the user or the schedule changed it in the meantime, the newer change wins and nothing
        /// is written.
        /// </summary>
        internal static bool TryRestore(NightLightState original, bool expectedCurrentEnabled,
                                       ulong appliedModified, out bool restored, out string message)
        {
            lock (Gate)
            {
                restored = false;
                if (!TryReadLocked(out NightLightState? current, out string readError))
                {
                    message = readError;
                    return false;
                }

                if (NightLightPolicy.ShouldSkipRestore(current!, original, expectedCurrentEnabled,
                                                       appliedModified, out message))
                    return true;

                ulong modified = NextModified(current!.ModifiedUnixSeconds);
                NightLightState target = original
                    .WithManualTransition(FileTimeNow())
                    .WithModified(modified);

                // Do not overwrite a write that landed after the state we based this restore on.
                if (!TryReadLocked(out NightLightState? latest, out string latestError))
                {
                    message = latestError;
                    return false;
                }
                if (latest == null || !SameRaw(current, latest))
                {
                    message = "Night light changed while the app was restoring it – left as it is.";
                    return true;
                }

                if (!WriteLocked(target, out string writeError))
                {
                    message = writeError;
                    return false;
                }

                _highestWrittenModified = modified;
                restored = true;
                message = string.Empty;
                return true;
            }
        }

        private static bool TryReadLocked(out NightLightState? state, out string error)
        {
            state = null;
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StateKeyPath, writable: false);
                if (key == null)
                {
                    error = "Windows Night Light is not set up on this PC. Open Windows Settings › Display › Night light once, then try again.";
                    return false;
                }

                object? value = key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value is not byte[] data)
                {
                    error = "Windows Night Light has no readable state value on this PC.";
                    return false;
                }

                if (!NightLightFormat.TryDecode(data, out NightLightState? decoded, out string decodeError))
                {
                    error = "Windows Night Light uses an unsupported format on this Windows build: " + decodeError;
                    return false;
                }

                decoded!.RawBytes = data;
                if (!RoundTripsExactly(decoded))
                {
                    error = "Windows Night Light uses a layout this app cannot reproduce exactly, so it was left untouched.";
                    return false;
                }

                state = decoded;
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = "Windows Night Light could not be read: " + ex.Message;
                return false;
            }
        }

        private static bool WriteLocked(NightLightState state, out string error)
        {
            byte[] bytes;
            try
            {
                bytes = state.Encode();
            }
            catch (Exception ex)
            {
                error = "Windows Night Light could not be encoded: " + ex.Message;
                return false;
            }

            // Never write a value we cannot read back ourselves. This catches a codec mistake before it
            // reaches the registry; an unknown Windows layout is already rejected by TryReadLocked.
            if (!NightLightFormat.TryDecode(bytes, out NightLightState? verify, out string verifyError) ||
                verify == null || !SameState(state, verify))
            {
                error = "Windows Night Light was not changed because the new value did not round-trip safely" +
                        (verifyError.Length > 0 ? ": " + verifyError : ".");
                return false;
            }

            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StateKeyPath, writable: true);
                if (key == null)
                {
                    error = "Windows Night Light cannot be changed (the registry key could not be opened).";
                    return false;
                }

                key.SetValue(ValueName, bytes, RegistryValueKind.Binary);
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = "Windows Night Light could not be changed: " + ex.Message;
                return false;
            }
        }

        private static bool SameState(NightLightState a, NightLightState b) =>
            a.Status == b.Status &&
            a.TransitionCauseValue == b.TransitionCauseValue &&
            a.LastTransitionFileTime == b.LastTransitionFileTime &&
            a.Usable == b.Usable &&
            a.ModifiedUnixSeconds == b.ModifiedUnixSeconds &&
            SameFields(a.OuterUnknown, b.OuterUnknown) &&
            SameFields(a.ContainerUnknown, b.ContainerUnknown) &&
            SameFields(a.WrapperUnknown, b.WrapperUnknown) &&
            SameFields(a.StateUnknown, b.StateUnknown);

        private static bool SameRaw(NightLightState a, NightLightState b) =>
            a.RawBytes.Length > 0 && a.RawBytes.AsSpan().SequenceEqual(b.RawBytes);

        private static bool SameFields(UnknownFields a, UnknownFields b)
        {
            if (a.Fields.Count != b.Fields.Count) return false;
            for (int i = 0; i < a.Fields.Count; i++)
            {
                UnknownField left = a.Fields[i], right = b.Fields[i];
                if (left.Id != right.Id || left.Type != right.Type) return false;
                if (!left.Value.AsSpan().SequenceEqual(right.Value)) return false;
            }
            return true;
        }

        /// <summary>
        /// True when the decoder and encoder reproduce the exact value Windows wrote. If they cannot, the
        /// layout contains something we do not model; changing it could corrupt Night Light, so we don't.
        /// </summary>
        private static bool RoundTripsExactly(NightLightState state)
        {
            if (state.RawBytes.Length == 0) return false;
            try
            {
                return state.Encode().AsSpan().SequenceEqual(state.RawBytes);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// CloudStore ignores a state write whose timestamp is not newer than the stored one. Windows
        /// Settings advances it by at least two seconds per write; do the same, and also stay above our
        /// own last write in case another writer stored a lower value in the meantime.
        /// </summary>
        private static ulong NextModified(ulong stored)
        {
            ulong now = unchecked((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            ulong next = Math.Max(now, AddStep(stored));
            return Math.Max(next, AddStep(_highestWrittenModified));
        }

        private static ulong AddStep(ulong value) =>
            value > ulong.MaxValue - TimestampStepSeconds ? ulong.MaxValue : value + TimestampStepSeconds;

        private static ulong FileTimeNow() =>
            unchecked((ulong)DateTime.UtcNow.ToFileTimeUtc());
    }
}
