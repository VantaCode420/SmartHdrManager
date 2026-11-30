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
    /// Reads and changes the on/off state of Windows Night Light, and temporarily changes its strength
    /// while HDR is on.
    ///
    /// The state value is only on/off. The separate settings value holds strength, schedule and preview;
    /// the slider changes only the color temperature, keeps every other field (including unknown ones)
    /// and the original settings are restored when HDR ends. The registry format is undocumented;
    /// <see cref="NightLightFormat"/> and <see cref="NightLightSettingsFormat"/> reject anything they do
    /// not understand, so an unknown Windows build is left alone instead of being corrupted.
    ///
    /// All writes are serialized. No administrator rights are needed (HKCU).
    /// </summary>
    internal static class NightLightController
    {
        private const string StateKeyPath =
            @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\" +
            @"default$windows.data.bluelightreduction.bluelightreductionstate\" +
            @"windows.data.bluelightreduction.bluelightreductionstate";

        private const string SettingsKeyPath =
            @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\" +
            @"default$windows.data.bluelightreduction.settings\" +
            @"windows.data.bluelightreduction.settings";

        private const string SettingsCloudKeyPath =
            @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Cloud\" +
            @"default$windows.data.bluelightreduction.settings\" +
            @"windows.data.bluelightreduction.settings";

        private const string ValueName = "Data";
        private const ulong TimestampStepSeconds = 2;

        private static readonly object Gate = new();
        private static ulong _highestWrittenModified;
        private static ulong _highestSettingsModified;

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

        /// <summary>Reads the Night Light settings (strength, schedule, preview). Does not write.</summary>
        internal static bool TryReadSettings(out NightLightSettings? settings, out string error)
        {
            lock (Gate) return TryReadSettingsLocked(out settings, out _, out error);
        }

        /// <summary>
        /// Temporarily sets the Night Light strength (0–100 %) while HDR is on. <paramref name="previewing"/>
        /// keeps the stored tint visible while Windows applies it; pass false to clear the preview.
        /// The caller keeps <paramref name="previous"/> to restore the original settings.
        /// </summary>
        internal static bool TrySetStrength(int percent, bool previewing, out bool changed,
                                            out NightLightSettings? previous,
                                            out ulong appliedModified, out string error)
        {
            lock (Gate)
            {
                changed = false;
                previous = null;
                appliedModified = 0;
                if (!TryReadSettingsLocked(out NightLightSettings? current, out ulong cloudTimestamp, out error))
                    return false;
                previous = current;

                int kelvin = KelvinFromPercent(percent);
                if (current!.EffectiveColorTemperature == kelvin && current.Previewing == previewing)
                {
                    appliedModified = current.ModifiedUnixSeconds;
                    error = string.Empty;
                    return true;
                }

                ulong modified = NextSettingsModified(current.ModifiedUnixSeconds, cloudTimestamp);
                NightLightSettings updated = current
                    .WithColorTemperature(kelvin)
                    .WithPreviewing(previewing)
                    .WithModified(modified);

                if (!TryReadSettingsLocked(out NightLightSettings? latest, out _, out error)) return false;
                if (latest == null || !SameRawSettings(current, latest))
                {
                    error = "Windows Night Light settings changed while the app was preparing the strength; nothing was written.";
                    return false;
                }

                if (!WriteSettingsLocked(updated, out error)) return false;
                _highestSettingsModified = modified;
                appliedModified = modified;
                changed = true;
                return true;
            }
        }

        /// <summary>
        /// Restores the original Night Light settings unless Windows or the user wrote newer settings
        /// while HDR was on. Preview is always cleared.
        /// </summary>
        internal static bool TryRestoreSettings(NightLightSettings original, ulong appliedModified,
                                                out bool restored, out string message)
        {
            lock (Gate)
            {
                restored = false;
                if (!TryReadSettingsLocked(out NightLightSettings? current, out ulong cloudTimestamp, out string readError))
                {
                    message = readError;
                    return false;
                }

                if (NightLightPolicy.ShouldSkipSettingsRestore(current!, appliedModified, out message))
                    return true;

                ulong modified = NextSettingsModified(current!.ModifiedUnixSeconds, cloudTimestamp);
                NightLightSettings target = original
                    .WithPreviewing(false)
                    .WithModified(modified);

                if (!TryReadSettingsLocked(out NightLightSettings? latest, out _, out string latestError))
                {
                    message = latestError;
                    return false;
                }
                if (latest == null || !SameRawSettings(current, latest))
                {
                    message = "Night light settings changed while the app was restoring them – left as they are.";
                    return true;
                }

                if (!WriteSettingsLocked(target, out string writeError))
                {
                    message = writeError;
                    return false;
                }

                _highestSettingsModified = modified;
                restored = true;
                message = string.Empty;
                return true;
            }
        }

        internal static int KelvinFromPercent(int percent) => NightLightStrength.KelvinFromPercent(percent);

        internal static int PercentFromKelvin(int kelvin) => NightLightStrength.PercentFromKelvin(kelvin);

        private static bool TryReadSettingsLocked(out NightLightSettings? settings, out ulong cloudTimestamp,
                                                  out string error)
        {
            settings = null;
            cloudTimestamp = 0;
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: false);
                if (key == null)
                {
                    error = "Windows Night Light settings are not available on this PC.";
                    return false;
                }

                object? value = key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value is not byte[] data)
                {
                    error = "Windows Night Light has no readable settings value on this PC.";
                    return false;
                }

                if (!NightLightSettingsFormat.TryDecode(data, out NightLightSettings? decoded, out string decodeError))
                {
                    error = "Windows Night Light settings use an unsupported format: " + decodeError;
                    return false;
                }

                decoded!.RawBytes = data;
                if (!RoundTripsExactly(decoded))
                {
                    error = "Windows Night Light settings use a layout this app cannot reproduce exactly, so they were left untouched.";
                    return false;
                }

                TryReadCloudTimestampLocked(out cloudTimestamp);
                settings = decoded;
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = "Windows Night Light settings could not be read: " + ex.Message;
                return false;
            }
        }

        private static bool TryReadCloudTimestampLocked(out ulong timestamp)
        {
            timestamp = 0;
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsCloudKeyPath, writable: false);
                if (key == null) return false;
                if (key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not byte[] data)
                    return false;

                var reader = new CompactBinaryReader(data);
                reader.ReadMarshaledHeader();
                ulong? found = null;
                var ignored = new UnknownFields();
                reader.ReadFields((r, id, type) =>
                {
                    if (id == 1)
                    {
                        if (type != BondType.UInt64) throw new NightLightFormatException("The Night Light Cloud timestamp has an unexpected type.");
                        found = r.ReadUInt64();
                    }
                    else
                    {
                        ignored.Capture(r, id, type);
                    }
                });
                reader.ExpectEnd();
                if (found == null) return false;
                timestamp = found.Value;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool WriteSettingsLocked(NightLightSettings settings, out string error)
        {
            byte[] bytes;
            try
            {
                bytes = settings.Encode();
            }
            catch (Exception ex)
            {
                error = "Windows Night Light settings could not be encoded: " + ex.Message;
                return false;
            }

            if (!NightLightSettingsFormat.TryDecode(bytes, out NightLightSettings? verify, out string verifyError) ||
                verify == null || !SameSettings(settings, verify))
            {
                error = "Windows Night Light settings were not changed because the new value did not round-trip safely" +
                        (verifyError.Length > 0 ? ": " + verifyError : ".");
                return false;
            }

            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: true);
                if (key == null)
                {
                    error = "Windows Night Light settings cannot be changed (the registry key could not be opened).";
                    return false;
                }

                key.SetValue(ValueName, bytes, RegistryValueKind.Binary);
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = "Windows Night Light settings could not be changed: " + ex.Message;
                return false;
            }
        }

        private static bool RoundTripsExactly(NightLightSettings settings)
        {
            if (settings.RawBytes.Length == 0) return false;
            try
            {
                return settings.Encode().AsSpan().SequenceEqual(settings.RawBytes);
            }
            catch
            {
                return false;
            }
        }

        private static bool SameRawSettings(NightLightSettings a, NightLightSettings b) =>
            a.RawBytes.Length > 0 && a.RawBytes.AsSpan().SequenceEqual(b.RawBytes);

        private static bool SameSettings(NightLightSettings a, NightLightSettings b) =>
            a.ScheduleEnabled == b.ScheduleEnabled &&
            a.OnSunSchedule == b.OnSunSchedule &&
            a.ColorTemperature == b.ColorTemperature &&
            a.Previewing == b.Previewing &&
            a.ModifiedUnixSeconds == b.ModifiedUnixSeconds &&
            SameBlock(a.SetHoursStart, b.SetHoursStart) &&
            SameBlock(a.SetHoursEnd, b.SetHoursEnd) &&
            SameBlock(a.Sunset, b.Sunset) &&
            SameBlock(a.Sunrise, b.Sunrise) &&
            SameFields(a.OuterUnknown, b.OuterUnknown) &&
            SameFields(a.ContainerUnknown, b.ContainerUnknown) &&
            SameFields(a.WrapperUnknown, b.WrapperUnknown) &&
            SameFields(a.SettingsUnknown, b.SettingsUnknown);

        private static bool SameBlock(NightLightTimeBlock? a, NightLightTimeBlock? b)
        {
            if (a == null || b == null) return a == b;
            return a.Hour == b.Hour && a.Minute == b.Minute && SameFields(a.Unknown, b.Unknown);
        }

        private static ulong NextSettingsModified(ulong stored, ulong cloudTimestamp)
        {
            ulong now = unchecked((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            ulong next = Math.Max(now, AddStep(stored));
            next = Math.Max(next, AddStep(cloudTimestamp));
            return Math.Max(next, AddStep(_highestSettingsModified));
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
