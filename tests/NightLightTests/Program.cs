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
