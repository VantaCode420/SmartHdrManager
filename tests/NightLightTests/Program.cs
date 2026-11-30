using System;
using System.Linq;
using SmartHdrManager;

// The byte fixtures below are from win-nightlight-lib (MIT, Copyright (c) 2025 Kevin Xiao),
// https://github.com/kvnxiao/win-nightlight-cli. See THIRD-PARTY-NOTICES.md.
internal static class NightLightTests
{
    private const ulong Modified = 1_800_000_000UL;
    private const ulong FileTime = 134_444_736_001_234_567UL;   // 2027-01-15 08:00:00.1234567 UTC

    private static readonly byte[] Inactive = Hex(
        "43420100 0A020100 2A 068995FCBE06 2A 2B0E13 " +
        "43420100 D00A02 C614A9F6E2D3EFEAE6ED01 00 " +
        "00 00 00");

    private static readonly byte[] Active = Hex(
        "43420100 0A020100 2A 068995FCBE06 2A 2B0E15 " +
        "43420100 1000 D00A02 C614A9F6E2D3EFEAE6ED01 00 " +
        "00 00 00");

    private static readonly byte[] Live = Hex(
        "43420100 0A020100 2A 069DED93CE06 2A 2B0E13 " +
        "43420100 D00A02 C614B09FD1E6F89FAFEE01 00 " +
        "00 00 00");

    private static readonly byte[] Unusable = Hex(
        "43420100 0A020100 2A 068995FCBE06 2A 2B0E16 " +
        "43420100 D00A02 C614A9F6E2D3EFEAE6ED01 C21E00 00 " +
        "00 00 00");

    private static readonly byte[] WithUnknownField = Hex(
        "43420100 0A020100 2A 068995FCBE06 2A 2B0E15 " +
        "43420100 A201 D00A02 C614A9F6E2D3EFEAE6ED01 00 " +
        "00 00 00");

    private static readonly byte[] ActiveScheduled = Hex(
        "43420100 0A020100 2A 068995FCBE06 2A 2B0E12 " +
        "43420100 1000 C614A9F6E2D3EFEAE6ED01 00 " +
        "00 00 00");

    private static readonly byte[] StatusAsBool = Hex(
        "43420100 0A020100 2A 068995FCBE06 2A 2B0E15 " +
        "43420100 0200 D00A02 C614A9F6E2D3EFEAE6ED01 00 " +
        "00 00 00");

    private static readonly byte[] ExpectedActive = Hex(
        "43420100 0A020100 2A 0680A4A7DA06 2A 2B0E15 " +
        "43420100 1000 D00A02 C61487AD99DAE698E9EE01 00 " +
        "00 00 00");

    private static readonly byte[] ExpectedInactive = Hex(
        "43420100 0A020100 2A 0680A4A7DA06 2A 2B0E13 " +
        "43420100 D00A02 C61487AD99DAE698E9EE01 00 " +
        "00 00 00");

    private static readonly byte[] SettingsSetHours = Hex(
        "43420100 0A020100 2A 06ECA0F4BE06 2A 2B0E26 " +
        "43420100 0201 C20A00 CA140E012E0F00 CA1E00 CF28CC2B CA320E132E1700 CA3C0E072E0C00 00 " +
        "00 00 00");

    private static readonly byte[] SettingsLive = Hex(
        "43420100 0A020100 2A 06EFD487D606 2A 2B0E21 " +
        "43420100 CA140E1500 CA1E0E0700 CF28C435 CA320E132E1100 CA3C0E062E2600 00 " +
        "00 00 00");

    private static readonly byte[] SettingsPreviewing = Hex(
        "43420100 0A020100 2A 06ECA0F4BE06 2A 2B0E29 " +
        "43420100 0201 C20A00 CA140E012E0F00 CA1E00 CF28CC2B CA320E132E1700 CA3C0E072E0C00 C24601 00 " +
        "00 00 00");

    private static readonly byte[] SettingsWithoutTemperature = Hex(
        "43420100 0A020100 2A 06E8DAFBF905 2A 2B0E15 " +
        "43420100 CA140E1500 CA1E0E0700 CA3200 CA3C00 00 " +
        "00 00 00");

    private static readonly byte[] SettingsWithUnknownFields = Hex(
        "43420100 0A020100 2A 06ECA0F4BE06 2A 0605 2B0E29 " +
        "43420100 0201 C20A00 CA140E012E0F00 CA1E00 CF28CC2B D02D0A CA320E132E1700 CA3C0E072E0C00 00 " +
        "00 4201 00 4607 00");

    private static readonly byte[] SettingsWithUnknownFields3400 = Hex(
        "43420100 0A020100 2A 06ECA0F4BE06 2A 0605 2B0E29 " +
        "43420100 0201 C20A00 CA140E012E0F00 CA1E00 CF289035 D02D0A CA320E132E1700 CA3C0E072E0C00 00 " +
        "00 4201 00 4607 00");

    private static readonly byte[] SettingsUserLive = Hex(
        "43420100 0A020100 2A 0686D5B6D806 2A 2B0E23 " +
        "43420100 0201 CA140E1500 CA1E0E0700 CF288238 CA320E112E2500 CA3C0E082E0800 00 " +
        "00 00 00");

    private static int _passed, _failed;

    private static int Main()
    {
        FixtureRoundTrips();
        DecodeValues();
        SetEnabledExact();
        UnknownFieldPreserved();
        ModifiedTimestamp();
        RejectsMalformed();
        DoesNotMutate();
        RestorePolicyTests();
        SettingsRoundTrips();
        SettingsValues();
        SettingsColorTemperature();
        SettingsUnknownFields();
        StrengthMapping();
        SettingsRestorePolicyTests();

        Console.WriteLine($"{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void FixtureRoundTrips()
    {
        var fixtures = new (string Name, byte[] Data)[]
        {
            ("inactive", Inactive),
            ("active", Active),
            ("live", Live),
            ("unusable", Unusable),
            ("unknown field", WithUnknownField),
            ("active scheduled", ActiveScheduled)
        };

        foreach (var (name, data) in fixtures)
        {
            Check(NightLightFormat.TryDecode(data, out NightLightState? state, out string error),
                $"decode {name}" + (error.Length > 0 ? $" ({error})" : ""));
            Check(state != null && Same(state.Encode(), data), $"round-trip {name} byte-for-byte");
        }
    }

    private static void DecodeValues()
    {
        NightLightState state = Decode(Inactive);
        Check(!state.Enabled, "inactive decode: off");
        Check(state.TransitionCause == NightLightTransitionCause.Manual, "inactive decode: manual transition");
        Check(state.ModifiedUnixSeconds == 1_742_670_473, "inactive decode: modified timestamp");
        Check(state.Usable, "inactive decode: usable");

        state = Decode(Active);
        Check(state.Enabled, "active decode: on");
        Check(state.TransitionCause == NightLightTransitionCause.Manual, "active decode: manual transition");

        state = Decode(ActiveScheduled);
        Check(state.Enabled, "scheduled decode: on");
        Check(state.TransitionCause == NightLightTransitionCause.Scheduled, "scheduled decode: scheduled transition");

        state = Decode(Unusable);
        Check(!state.Usable, "unusable decode: usable flag false");

        Check(!NightLightFormat.TryDecode(StatusAsBool, out _, out _), "rejects status with the wrong Bond type");
    }

    private static void SetEnabledExact()
    {
        NightLightState off = Decode(Inactive);
        NightLightState on = off.WithEnabled(true).WithManualTransition(FileTime).WithModified(Modified);
        Check(Same(on.Encode(), ExpectedActive), "turning on writes the expected bytes");
        Check(on.Enabled && on.TransitionCause == NightLightTransitionCause.Manual, "turning on records a manual transition");

        NightLightState active = Decode(Active);
        NightLightState offAgain = active.WithEnabled(false).WithManualTransition(FileTime).WithModified(Modified);
        Check(Same(offAgain.Encode(), ExpectedInactive), "turning off writes the expected bytes");
        Check(!offAgain.Enabled && offAgain.TransitionCause == NightLightTransitionCause.Manual, "turning off records a manual transition");
    }

    private static void UnknownFieldPreserved()
    {
        NightLightState state = Decode(WithUnknownField);
        Check(Same(state.Encode(), WithUnknownField), "unknown state field survives an unchanged round-trip");

        NightLightState changed = state.WithEnabled(true).WithManualTransition(FileTime).WithModified(Modified);
        byte[] encoded = changed.Encode();
        Check(Contains(encoded, new byte[] { 0xA2, 0x01 }), "unknown state field is kept when the state changes");
        Check(NightLightFormat.TryDecode(encoded, out NightLightState? decoded, out _) &&
              decoded!.StateUnknown.Fields.Any(f => f.Id == 5 && f.Type == BondType.Bool) &&
              Same(decoded.Encode(), encoded), "changed value with unknown field round-trips");
    }

    private static void ModifiedTimestamp()
    {
        NightLightState state = Decode(Inactive).WithModified(1_234_567_890);
        byte[] encoded = state.Encode();
        Check(NightLightFormat.TryDecode(encoded, out NightLightState? decoded, out _) &&
              decoded!.ModifiedUnixSeconds == 1_234_567_890, "modified timestamp is written and read back");
    }

    private static void RejectsMalformed()
    {
        Check(!NightLightFormat.TryDecode(Array.Empty<byte>(), out _, out _), "rejects empty data");
        Check(!NightLightFormat.TryDecode(Append(Inactive, 0x00), out _, out _), "rejects trailing data");
        Check(!NightLightFormat.TryDecode(Inactive.Take(Inactive.Length / 2).ToArray(), out _, out _), "rejects truncated data");
        Check(!NightLightFormat.TryDecode(new byte[] { 0x43, 0x42, 0x01, 0x00, 0x00 }, out _, out _), "rejects a value without a container");

        bool allPrefixesRejected = true;
        for (int length = 0; length < Active.Length; length++)
            if (NightLightFormat.TryDecode(Active.Take(length).ToArray(), out _, out _)) allPrefixesRejected = false;
        Check(allPrefixesRejected, "rejects every truncated prefix");

        byte[] badStatus = Replace(Active, new byte[] { 0x10, 0x00, 0xD0, 0x0A, 0x02 },
                                           new byte[] { 0x10, 0x02, 0xD0, 0x0A, 0x02 });
        Check(!NightLightFormat.TryDecode(badStatus, out _, out _), "rejects an unknown status value");

        byte[] badCause = Replace(Active, new byte[] { 0xD0, 0x0A, 0x02 },
                                          new byte[] { 0xD0, 0x0A, 0x04 });
        Check(!NightLightFormat.TryDecode(badCause, out _, out _), "rejects an unknown transition cause");
    }

    private static void DoesNotMutate()
    {
        NightLightState original = Decode(Active);
        _ = original.WithEnabled(false);
        Check(original.Enabled, "WithEnabled does not mutate the original state");
    }

    private static void RestorePolicyTests()
    {
        NightLightState on = State(true, NightLightTransitionCause.Manual, 100);
        NightLightState off = State(false, NightLightTransitionCause.Manual, 102);

        Check(NightLightPolicy.ShouldSkipRestore(on, on, expectedCurrentEnabled: false,
            appliedModified: 102, out _), "already back at the original state: skip restore");

        Check(!NightLightPolicy.ShouldSkipRestore(off, on, expectedCurrentEnabled: false,
            appliedModified: 102, out _), "our own changed state: restore");

        NightLightState scheduledOff = State(false, NightLightTransitionCause.Scheduled, 120);
        Check(NightLightPolicy.ShouldSkipRestore(scheduledOff, on, expectedCurrentEnabled: false,
            appliedModified: 102, out string scheduleMessage), "newer scheduled state: skip restore");
        Check(scheduleMessage.Contains("schedule", StringComparison.OrdinalIgnoreCase),
            "newer scheduled state: message mentions the schedule");

        NightLightState scheduledBeforeWrite = State(false, NightLightTransitionCause.Scheduled, 90);
        Check(!NightLightPolicy.ShouldSkipRestore(scheduledBeforeWrite, on, expectedCurrentEnabled: false,
            appliedModified: 102, out _), "scheduled cause older than our write: restore");

        NightLightState manualSame = State(false, NightLightTransitionCause.Manual, 120);
        Check(!NightLightPolicy.ShouldSkipRestore(manualSame, on, expectedCurrentEnabled: false,
            appliedModified: 102, out _), "manual write to the same state: restore");

        Check(NightLightPolicy.ShouldSkipRestore(on, off, expectedCurrentEnabled: false,
            appliedModified: 102, out string unexpectedMessage), "state matching neither side: skip restore");
        Check(unexpectedMessage.Length > 0, "state matching neither side: message explains why");
    }

    private static void SettingsRoundTrips()
    {
        var fixtures = new (string Name, byte[] Data)[]
        {
            ("settings set hours", SettingsSetHours),
            ("settings live", SettingsLive),
            ("settings previewing", SettingsPreviewing),
            ("settings without temperature", SettingsWithoutTemperature),
            ("settings unknown fields", SettingsWithUnknownFields),
            ("settings user live", SettingsUserLive)
        };

        foreach (var (name, data) in fixtures)
        {
            Check(NightLightSettingsFormat.TryDecode(data, out NightLightSettings? settings, out string error),
                $"decode {name}" + (error.Length > 0 ? $" ({error})" : ""));
            Check(settings != null && Same(settings.Encode(), data), $"round-trip {name} byte-for-byte");
        }
    }

    private static void SettingsValues()
    {
        NightLightSettings setHours = DecodeSettings(SettingsSetHours);
        Check(setHours.ScheduleEnabled && !setHours.OnSunSchedule, "settings set hours: schedule fields");
        Check(setHours.SetHoursStart?.Hour == 1 && setHours.SetHoursStart?.Minute == 15 &&
              setHours.SetHoursEnd?.Hour == 0 && setHours.SetHoursEnd?.Minute == 0,
              "settings set hours: start 01:15, end 00:00");
        Check(setHours.ColorTemperature == 2790, "settings set hours: 2790 K");
        Check(setHours.Sunset?.Hour == 19 && setHours.Sunset?.Minute == 23 &&
              setHours.Sunrise?.Hour == 7 && setHours.Sunrise?.Minute == 12,
              "settings set hours: sunset 19:23, sunrise 07:12");

        NightLightSettings live = DecodeSettings(SettingsLive);
        Check(!live.ScheduleEnabled && live.OnSunSchedule, "settings live: schedule off, sunset type kept");
        Check(live.SetHoursStart?.Hour == 21 && live.SetHoursEnd?.Hour == 7, "settings live: 21:00–07:00");

        NightLightSettings preview = DecodeSettings(SettingsPreviewing);
        Check(preview.Previewing, "settings previewing: preview flag");

        NightLightSettings withoutTemperature = DecodeSettings(SettingsWithoutTemperature);
        Check(withoutTemperature.ColorTemperature == null && withoutTemperature.EffectiveColorTemperature == 6500,
            "settings without temperature: defaults to 6500 K");

        NightLightSettings userLive = DecodeSettings(SettingsUserLive);
        Check(userLive.ColorTemperature == 3585 && userLive.EffectiveColorTemperature == 3585,
            "settings user live: 3585 K");
        Check(userLive.ScheduledStart() == (21, 0) && userLive.ScheduledEnd() == (7, 0),
            "settings user live: 21:00–07:00");

        Check(!NightLightSettingsFormat.TryDecode(StatusAsBool, out _, out _),
            "settings decoder rejects a state value");
    }

    private static void SettingsColorTemperature()
    {
        NightLightSettings settings = DecodeSettings(SettingsSetHours);
        NightLightSettings changed = settings.WithColorTemperature(3400);
        byte[] encoded = changed.Encode();
        Check(NightLightSettingsFormat.TryDecode(encoded, out NightLightSettings? decoded, out _) &&
              decoded!.ColorTemperature == 3400, "settings: 3400 K is written and read back");
        Check(decoded!.ScheduleEnabled == settings.ScheduleEnabled &&
              decoded.OnSunSchedule == settings.OnSunSchedule &&
              decoded.SetHoursStart?.Hour == settings.SetHoursStart?.Hour &&
              decoded.SetHoursStart?.Minute == settings.SetHoursStart?.Minute &&
              decoded.SetHoursEnd?.Hour == settings.SetHoursEnd?.Hour &&
              decoded.SetHoursEnd?.Minute == settings.SetHoursEnd?.Minute &&
              decoded.Sunset?.Hour == settings.Sunset?.Hour &&
              decoded.Sunrise?.Hour == settings.Sunrise?.Hour,
              "settings: changing the temperature keeps the schedule");
    }

    private static void SettingsUnknownFields()
    {
        NightLightSettings settings = DecodeSettings(SettingsWithUnknownFields);
        Check(Same(settings.Encode(), SettingsWithUnknownFields), "settings unknown fields: unchanged round-trip");

        NightLightSettings changed = settings.WithColorTemperature(3400);
        Check(Same(changed.Encode(), SettingsWithUnknownFields3400),
            "settings unknown fields: kept when the temperature changes");
    }

    private static void StrengthMapping()
    {
        Check(NightLightStrength.KelvinFromPercent(0) == 6500, "strength 0 % = 6500 K");
        Check(NightLightStrength.KelvinFromPercent(100) == 1200, "strength 100 % = 1200 K");
        Check(NightLightStrength.KelvinFromPercent(55) == 3585, "strength 55 % = 3585 K");
        Check(NightLightStrength.PercentFromKelvin(6500) == 0, "6500 K = 0 %");
        Check(NightLightStrength.PercentFromKelvin(1200) == 100, "1200 K = 100 %");
        Check(NightLightStrength.PercentFromKelvin(3585) == 55, "3585 K = 55 %");
    }

    private static void SettingsRestorePolicyTests()
    {
        NightLightSettings current = new() { ModifiedUnixSeconds = 100 };
        Check(!NightLightPolicy.ShouldSkipSettingsRestore(current, 100, out _),
            "settings policy: our own write can be restored");
        Check(!NightLightPolicy.ShouldSkipSettingsRestore(current, 120, out _),
            "settings policy: an older value can be restored");

        current.ModifiedUnixSeconds = 121;
        Check(NightLightPolicy.ShouldSkipSettingsRestore(current, 120, out string message),
            "settings policy: a newer value wins");
        Check(message.Contains("settings", StringComparison.OrdinalIgnoreCase),
            "settings policy: message explains why");
    }

    private static NightLightSettings DecodeSettings(byte[] data)
    {
        if (!NightLightSettingsFormat.TryDecode(data, out NightLightSettings? settings, out string error))
            throw new InvalidOperationException(error);
        return settings!;
    }

    private static NightLightState State(bool enabled, NightLightTransitionCause cause, ulong modified) =>
        new()
        {
            Status = enabled ? 0 : null,
            TransitionCauseValue = cause == NightLightTransitionCause.Manual ? 1 : 0,
            ModifiedUnixSeconds = modified
        };

    private static NightLightState Decode(byte[] data)
    {
        if (!NightLightFormat.TryDecode(data, out NightLightState? state, out string error))
            throw new InvalidOperationException(error);
        return state!;
    }

    private static void Check(bool ok, string name)
    {
        Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name);
        if (ok) _passed++; else _failed++;
    }

    private static byte[] Hex(string text) =>
        Convert.FromHexString(string.Concat(text.Where(c => !char.IsWhiteSpace(c))));

    private static bool Same(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

    private static bool Contains(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;

    private static byte[] Append(byte[] data, byte value)
    {
        var copy = new byte[data.Length + 1];
        Array.Copy(data, copy, data.Length);
        copy[^1] = value;
        return copy;
    }

    private static byte[] Replace(byte[] data, byte[] find, byte[] replace)
    {
        if (find.Length != replace.Length) throw new ArgumentException("same-length replacement expected");
        var copy = (byte[])data.Clone();
        int index = copy.AsSpan().IndexOf(find);
        if (index < 0) throw new InvalidOperationException("test fixture does not contain the expected bytes");
        Array.Copy(replace, 0, copy, index, replace.Length);
        return copy;
    }
}
