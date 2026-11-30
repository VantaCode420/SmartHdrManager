using System;

namespace SmartHdrManager
{
    /// <summary>A time-of-day value in the Night Light settings value (hour + minute).</summary>
    internal sealed class NightLightTimeBlock
    {
        internal byte Hour { get; set; }
        internal byte Minute { get; set; }
        internal UnknownFields Unknown { get; set; } = new();

        internal NightLightTimeBlock Copy() => new()
        {
            Hour = Hour,
            Minute = Minute,
            Unknown = Unknown
        };

        internal void Write(CompactBinaryWriter writer)
        {
            writer.WriteStruct(Unknown, fields =>
            {
                if (Hour != 0) fields.Int8(0, unchecked((sbyte)Hour));
                if (Minute != 0) fields.Int8(1, unchecked((sbyte)Minute));
            });
        }

        internal static NightLightTimeBlock Read(CompactBinaryReader reader)
        {
            var block = new NightLightTimeBlock();
            reader.ReadFields((r, id, type) =>
            {
                switch (id)
                {
                    case 0:
                        if (type != BondType.Int8) throw InvalidType(id, type, BondType.Int8);
                        sbyte hour = r.ReadInt8();
                        if (hour < 0 || hour > 23) throw new NightLightFormatException("The Night Light schedule has an invalid hour.");
                        block.Hour = unchecked((byte)hour);
                        break;
                    case 1:
                        if (type != BondType.Int8) throw InvalidType(id, type, BondType.Int8);
                        sbyte minute = r.ReadInt8();
                        if (minute < 0 || minute > 59) throw new NightLightFormatException("The Night Light schedule has an invalid minute.");
                        block.Minute = unchecked((byte)minute);
                        break;
                    default:
                        block.Unknown.Capture(r, id, type);
                        break;
                }
            });
            return block;
        }

        private static NightLightFormatException InvalidType(ushort id, BondType found, BondType expected) =>
            new($"Night Light schedule field {id} has type {found}, expected {expected}.");
    }

    /// <summary>
    /// The Night Light settings value: schedule, color temperature and preview. Only the color
    /// temperature is changed by the slider; every other field (including unknown fields) is
    /// preserved and written back. The layout follows win-nightlight-lib (MIT, Copyright (c) 2025
    /// Kevin Xiao, https://github.com/kvnxiao/win-nightlight-cli); see THIRD-PARTY-NOTICES.md.
    /// </summary>
    internal sealed class NightLightSettings
    {
        internal bool ScheduleEnabled { get; set; }
        internal bool OnSunSchedule { get; set; } = true;
        internal NightLightTimeBlock? SetHoursStart { get; set; }
        internal NightLightTimeBlock? SetHoursEnd { get; set; }
        internal int? ColorTemperature { get; set; }
        internal NightLightTimeBlock? Sunset { get; set; }
        internal NightLightTimeBlock? Sunrise { get; set; }
        internal bool Previewing { get; set; }
        internal ulong ModifiedUnixSeconds { get; set; }

        internal UnknownFields OuterUnknown { get; set; } = new();
        internal UnknownFields ContainerUnknown { get; set; } = new();
        internal UnknownFields WrapperUnknown { get; set; } = new();
        internal UnknownFields SettingsUnknown { get; set; } = new();

        /// <summary>The exact registry bytes this value was decoded from.</summary>
        internal byte[] RawBytes { get; set; } = Array.Empty<byte>();

        internal int EffectiveColorTemperature => ColorTemperature ?? 6500;

        internal (byte Hour, byte Minute) ScheduledStart() =>
            (SetHoursStart?.Hour ?? 0, SetHoursStart?.Minute ?? 0);

        internal (byte Hour, byte Minute) ScheduledEnd() =>
            (SetHoursEnd?.Hour ?? 0, SetHoursEnd?.Minute ?? 0);

        internal NightLightSettings Copy() => new()
        {
            ScheduleEnabled = ScheduleEnabled,
            OnSunSchedule = OnSunSchedule,
            SetHoursStart = SetHoursStart,
            SetHoursEnd = SetHoursEnd,
            ColorTemperature = ColorTemperature,
            Sunset = Sunset,
            Sunrise = Sunrise,
            Previewing = Previewing,
            ModifiedUnixSeconds = ModifiedUnixSeconds,
            OuterUnknown = OuterUnknown,
            ContainerUnknown = ContainerUnknown,
            WrapperUnknown = WrapperUnknown,
            SettingsUnknown = SettingsUnknown,
            RawBytes = RawBytes
        };

        internal NightLightSettings WithColorTemperature(int kelvin)
        {
            var copy = Copy();
            copy.ColorTemperature = kelvin;
            return copy;
        }

        internal NightLightSettings WithPreviewing(bool previewing)
        {
            var copy = Copy();
            copy.Previewing = previewing;
            return copy;
        }

        internal NightLightSettings WithModified(ulong modifiedUnixSeconds)
        {
            var copy = Copy();
            copy.ModifiedUnixSeconds = modifiedUnixSeconds;
            return copy;
        }

        internal byte[] Encode()
        {
            var inner = new CompactBinaryWriter();
            inner.WriteMarshaledHeader();
            inner.WriteStruct(SettingsUnknown, fields =>
            {
                if (ScheduleEnabled) fields.Bool(0, true);
                if (!OnSunSchedule) fields.Bool(10, false);
                NightLightTimeBlock? start = SetHoursStart;
                NightLightTimeBlock? end = SetHoursEnd;
                int? temperature = ColorTemperature;
                NightLightTimeBlock? sunsetBlock = Sunset;
                NightLightTimeBlock? sunriseBlock = Sunrise;
                if (start != null)
                    fields.Field(20, BondType.Struct, w => start.Write(w));
                if (end != null)
                    fields.Field(30, BondType.Struct, w => end.Write(w));
                if (temperature.HasValue)
                    fields.Int16(40, checked((short)temperature.Value));
                if (sunsetBlock != null)
                    fields.Field(50, BondType.Struct, w => sunsetBlock.Write(w));
                if (sunriseBlock != null)
                    fields.Field(60, BondType.Struct, w => sunriseBlock.Write(w));
                if (Previewing) fields.Bool(70, true);
            });
            byte[] payload = inner.ToArray();

            var outer = new CompactBinaryWriter();
            outer.WriteMarshaledHeader();
            outer.WriteStruct(OuterUnknown, outerFields =>
            {
                outerFields.Field(1, BondType.Struct, outerValue =>
                {
                    outerValue.WriteStruct(ContainerUnknown, containerFields =>
                    {
                        containerFields.UInt64(0, ModifiedUnixSeconds);
                        containerFields.Field(1, BondType.Struct, containerValue =>
                        {
                            containerValue.WriteStruct(WrapperUnknown, wrapperFields =>
                            {
                                wrapperFields.Field(1, BondType.List, wrapperValue =>
                                {
                                    wrapperValue.WriteListHeader(BondType.Int8, checked((uint)payload.Length));
                                    wrapperValue.WriteBytes(payload);
                                });
                            });
                        });
                    });
                });
            });
            return outer.ToArray();
        }
    }

    /// <summary>Maps the Windows Night Light strength percentage to its color temperature.</summary>
    internal static class NightLightStrength
    {
        internal static int KelvinFromPercent(int percent)
        {
            percent = Math.Clamp(percent, 0, 100);
            return (int)Math.Round(6500.0 - 5300.0 * percent / 100.0, MidpointRounding.AwayFromZero);
        }

        internal static int PercentFromKelvin(int kelvin)
        {
            kelvin = Math.Clamp(kelvin, 1200, 6500);
            return (int)Math.Round((6500.0 - kelvin) * 100.0 / 5300.0, MidpointRounding.AwayFromZero);
        }
    }

    /// <summary>Decoder for the Night Light settings/strength value.</summary>
    internal static class NightLightSettingsFormat
    {
        public static bool TryDecode(byte[] data, out NightLightSettings? settings, out string error)
        {
            try
            {
                settings = Decode(data);
                error = string.Empty;
                return true;
            }
            catch (NightLightFormatException ex)
            {
                settings = null;
                error = ex.Message;
                return false;
            }
            catch (OverflowException)
            {
                settings = null;
                error = "The Night Light settings value is too large to decode.";
                return false;
            }
        }

        private static NightLightSettings Decode(byte[] data)
        {
            if (data.Length == 0) throw new NightLightFormatException("The Night Light settings value is empty.");

            var reader = new CompactBinaryReader(data);
            reader.ReadMarshaledHeader();

            UnknownFields outerUnknown = new();
            Envelope? envelope = null;
            reader.ReadFields((r, id, type) =>
            {
                if (id == 1)
                {
                    ExpectType(id, type, BondType.Struct);
                    envelope = ReadEnvelope(r);
                }
                else
                {
                    outerUnknown.Capture(r, id, type);
                }
            });
            reader.ExpectEnd();
            if (envelope == null) throw new NightLightFormatException("The Night Light settings value has no payload container.");

            var inner = new CompactBinaryReader(envelope.Payload);
            inner.ReadMarshaledHeader();

            bool scheduleEnabled = false;
            bool onSunSchedule = true;
            NightLightTimeBlock? start = null, end = null, sunset = null, sunrise = null;
            int? colorTemperature = null;
            bool previewing = false;
            UnknownFields unknown = new();
            inner.ReadFields((r, id, type) =>
            {
                switch (id)
                {
                    case 0:
                        ExpectType(id, type, BondType.Bool);
                        scheduleEnabled = r.ReadBool();
                        break;
                    case 10:
                        ExpectType(id, type, BondType.Bool);
                        onSunSchedule = r.ReadBool();
                        break;
                    case 20:
                        ExpectType(id, type, BondType.Struct);
                        start = NightLightTimeBlock.Read(r);
                        break;
                    case 30:
                        ExpectType(id, type, BondType.Struct);
                        end = NightLightTimeBlock.Read(r);
                        break;
                    case 40:
                        ExpectType(id, type, BondType.Int16);
                        colorTemperature = r.ReadInt16();
                        break;
                    case 50:
                        ExpectType(id, type, BondType.Struct);
                        sunset = NightLightTimeBlock.Read(r);
                        break;
                    case 60:
                        ExpectType(id, type, BondType.Struct);
                        sunrise = NightLightTimeBlock.Read(r);
                        break;
                    case 70:
                        ExpectType(id, type, BondType.Bool);
                        previewing = r.ReadBool();
                        break;
                    default:
                        unknown.Capture(r, id, type);
                        break;
                }
            });
            inner.ExpectEnd();

            return new NightLightSettings
            {
                ScheduleEnabled = scheduleEnabled,
                OnSunSchedule = onSunSchedule,
                SetHoursStart = start,
                SetHoursEnd = end,
                ColorTemperature = colorTemperature,
                Sunset = sunset,
                Sunrise = sunrise,
                Previewing = previewing,
                ModifiedUnixSeconds = envelope.Modified,
                OuterUnknown = outerUnknown,
                ContainerUnknown = envelope.ContainerUnknown,
                WrapperUnknown = envelope.WrapperUnknown,
                SettingsUnknown = unknown
            };
        }

        private static Envelope ReadEnvelope(CompactBinaryReader reader)
        {
            ulong? modified = null;
            byte[]? payload = null;
            UnknownFields containerUnknown = new();
            UnknownFields wrapperUnknown = new();
            reader.ReadFields((r, id, type) =>
            {
                switch (id)
                {
                    case 0:
                        ExpectType(id, type, BondType.UInt64);
                        modified = r.ReadUInt64();
                        break;
                    case 1:
                        ExpectType(id, type, BondType.Struct);
                        (payload, wrapperUnknown) = ReadWrapper(r);
                        break;
                    default:
                        containerUnknown.Capture(r, id, type);
                        break;
                }
            });

            if (modified == null) throw new NightLightFormatException("The Night Light settings value has no timestamp.");
            if (payload == null) throw new NightLightFormatException("The Night Light settings value has no data payload.");
            return new Envelope(modified.Value, payload, containerUnknown, wrapperUnknown);
        }

        private static (byte[] Payload, UnknownFields Unknown) ReadWrapper(CompactBinaryReader reader)
        {
            byte[]? payload = null;
            UnknownFields unknown = new();
            reader.ReadFields((r, id, type) =>
            {
                if (id == 1)
                {
                    ExpectType(id, type, BondType.List);
                    (BondType elementType, uint count) = r.ReadListHeader();
                    ExpectType(id, elementType, BondType.Int8);
                    if (count > int.MaxValue) throw new NightLightFormatException("The Night Light settings payload is too large.");
                    payload = r.ReadBytes((int)count);
                }
                else
                {
                    unknown.Capture(r, id, type);
                }
            });

            if (payload == null) throw new NightLightFormatException("The Night Light settings value has no payload bytes.");
            return (payload, unknown);
        }

        private static void ExpectType(ushort id, BondType found, BondType expected)
        {
            if (found != expected)
                throw new NightLightFormatException($"Night Light settings field {id} has type {found}, expected {expected}.");
        }

        private sealed class Envelope
        {
            public ulong Modified { get; }
            public byte[] Payload { get; }
            public UnknownFields ContainerUnknown { get; }
            public UnknownFields WrapperUnknown { get; }

            public Envelope(ulong modified, byte[] payload, UnknownFields containerUnknown, UnknownFields wrapperUnknown)
            {
                Modified = modified;
                Payload = payload;
                ContainerUnknown = containerUnknown;
                WrapperUnknown = wrapperUnknown;
            }
        }
    }
}
