using System;
using System.Collections.Generic;

namespace SmartHdrManager
{
    /// <summary>
    /// What last changed Windows Night Light on or off.
    /// </summary>
    internal enum NightLightTransitionCause
    {
        Scheduled,
        Manual
    }

    /// <summary>
    /// The state value Windows keeps for Night Light: whether it is on now, who changed it last and when.
    /// The value is an undocumented CloudStore record around a Bond CompactBinary payload. This type
    /// only models the state value; the separate settings value (strength, schedule, preview) is never
    /// read or written.
    ///
    /// The layout follows the reverse-engineered format documented by win-nightlight-lib
    /// (MIT, Copyright (c) 2025 Kevin Xiao, https://github.com/kvnxiao/win-nightlight-cli). Fields that
    /// are not modeled are kept and written back unchanged, so a Windows update that adds a field does
    /// not make us rewrite it.
    /// </summary>
    internal sealed class NightLightState
    {
        private const int DefaultStatus = 0;

        /// <summary>Null = Night Light is off. A value (normally 0) = on.</summary>
        internal int? Status { get; set; }

        public bool Enabled => Status.HasValue;

        /// <summary>0 = scheduled, 1 = manual. Stored as-is so an unknown cause is not lost.</summary>
        internal int TransitionCauseValue { get; set; }

        public NightLightTransitionCause TransitionCause =>
            TransitionCauseValue == 0 ? NightLightTransitionCause.Scheduled : NightLightTransitionCause.Manual;

        /// <summary>FILETIME of the last on/off change (100 ns intervals since 1601), 0 = unrecorded.</summary>
        internal ulong LastTransitionFileTime { get; set; }

        /// <summary>False when Windows says Night Light cannot be used on this device.</summary>
        internal bool Usable { get; set; } = true;

        /// <summary>CloudStore last-modified time, Unix seconds. Only used to make the next write newer.</summary>
        internal ulong ModifiedUnixSeconds { get; set; }

        internal UnknownFields OuterUnknown { get; set; } = new();
        internal UnknownFields ContainerUnknown { get; set; } = new();
        internal UnknownFields WrapperUnknown { get; set; } = new();
        internal UnknownFields StateUnknown { get; set; } = new();

        /// <summary>The exact registry bytes this state was decoded from (empty for a new state).</summary>
        internal byte[] RawBytes { get; set; } = Array.Empty<byte>();

        internal NightLightState()
        {
        }

        /// <summary>Returns a copy with the on/off state changed, keeping every other field.</summary>
        internal NightLightState WithEnabled(bool enabled)
        {
            var copy = Copy();
            copy.Status = enabled ? (copy.Status ?? DefaultStatus) : null;
            return copy;
        }

        /// <summary>Returns a copy that records a manual transition at <paramref name="fileTime"/>.</summary>
        internal NightLightState WithManualTransition(ulong fileTime)
        {
            var copy = Copy();
            copy.TransitionCauseValue = 1;
            copy.LastTransitionFileTime = fileTime;
            return copy;
        }

        /// <summary>Returns a copy with a new CloudStore timestamp, so Windows accepts the write.</summary>
        internal NightLightState WithModified(ulong modifiedUnixSeconds)
        {
            var copy = Copy();
            copy.ModifiedUnixSeconds = modifiedUnixSeconds;
            return copy;
        }

        private NightLightState Copy() => new()
        {
            Status = Status,
            TransitionCauseValue = TransitionCauseValue,
            LastTransitionFileTime = LastTransitionFileTime,
            Usable = Usable,
            ModifiedUnixSeconds = ModifiedUnixSeconds,
            OuterUnknown = OuterUnknown,
            ContainerUnknown = ContainerUnknown,
            WrapperUnknown = WrapperUnknown,
            StateUnknown = StateUnknown,
            RawBytes = RawBytes
        };

        /// <summary>Encodes this state as the registry value Windows expects.</summary>
        internal byte[] Encode()
        {
            var inner = new CompactBinaryWriter();
            inner.WriteMarshaledHeader();
            inner.WriteStruct(StateUnknown, fields =>
            {
                // Known field IDs must be written in ascending order.
                if (Status.HasValue) fields.Int32(0, Status.Value);
                if (TransitionCauseValue != 0) fields.Int32(10, TransitionCauseValue);
                if (LastTransitionFileTime != 0) fields.UInt64(20, LastTransitionFileTime);
                if (!Usable) fields.Bool(30, false);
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

    /// <summary>Decoder/encoder for the Night Light state registry value.</summary>
    internal static class NightLightFormat
    {
        public static bool TryDecode(byte[] data, out NightLightState? state, out string error)
        {
            try
            {
                state = Decode(data);
                error = string.Empty;
                return true;
            }
            catch (NightLightFormatException ex)
            {
                state = null;
                error = ex.Message;
                return false;
            }
            catch (OverflowException)
            {
                state = null;
                error = "The Night Light value is too large to decode.";
                return false;
            }
        }

        private static NightLightState Decode(byte[] data)
        {
            if (data.Length == 0) throw new NightLightFormatException("The Night Light value is empty.");

            var reader = new CompactBinaryReader(data);
            reader.ReadMarshaledHeader();

            UnknownFields outerUnknown = new();
            EnvelopeContainer? container = null;
            reader.ReadFields((r, id, type) =>
            {
                if (id == 1)
                {
                    ExpectType(id, type, BondType.Struct);
                    container = ReadContainer(r);
                }
                else
                {
                    outerUnknown.Capture(r, id, type);
                }
            });
            reader.ExpectEnd();
            if (container == null) throw new NightLightFormatException("The Night Light value has no payload container.");

            var inner = new CompactBinaryReader(container.Payload);
            inner.ReadMarshaledHeader();

            int? status = null;
            int cause = 0;
            ulong lastTransition = 0;
            bool usable = true;
            UnknownFields stateUnknown = new();
            inner.ReadFields((r, id, type) =>
            {
                switch (id)
                {
                    case 0:
                        ExpectType(id, type, BondType.Int32);
                        status = r.ReadInt32();
                        break;
                    case 10:
                        ExpectType(id, type, BondType.Int32);
                        cause = r.ReadInt32();
                        break;
                    case 20:
                        ExpectType(id, type, BondType.UInt64);
                        lastTransition = r.ReadUInt64();
                        break;
                    case 30:
                        ExpectType(id, type, BondType.Bool);
                        usable = r.ReadBool();
                        break;
                    default:
                        stateUnknown.Capture(r, id, type);
                        break;
                }
            });
            inner.ExpectEnd();

            if (status.HasValue && status.Value != 0)
                throw new NightLightFormatException("The Night Light value has an unknown status.");
            if (cause != 0 && cause != 1)
                throw new NightLightFormatException("The Night Light value has an unknown transition cause.");

            return new NightLightState
            {
                Status = status,
                TransitionCauseValue = cause,
                LastTransitionFileTime = lastTransition,
                Usable = usable,
                ModifiedUnixSeconds = container.Modified,
                OuterUnknown = outerUnknown,
                ContainerUnknown = container.ContainerUnknown,
                WrapperUnknown = container.WrapperUnknown,
                StateUnknown = stateUnknown
            };
        }

        private static EnvelopeContainer ReadContainer(CompactBinaryReader reader)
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

            if (modified == null) throw new NightLightFormatException("The Night Light value has no timestamp.");
            if (payload == null) throw new NightLightFormatException("The Night Light value has no data payload.");
            return new EnvelopeContainer(modified.Value, payload, containerUnknown, wrapperUnknown);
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
                    if (count > int.MaxValue) throw new NightLightFormatException("The Night Light payload is too large.");
                    payload = r.ReadBytes((int)count);
                }
                else
                {
                    unknown.Capture(r, id, type);
                }
            });

            if (payload == null) throw new NightLightFormatException("The Night Light value has no payload bytes.");
            return (payload, unknown);
        }

        private static void ExpectType(ushort id, BondType found, BondType expected)
        {
            if (found != expected)
                throw new NightLightFormatException($"Night Light field {id} has type {found}, expected {expected}.");
        }

        private sealed class EnvelopeContainer
        {
            public ulong Modified { get; }
            public byte[] Payload { get; }
            public UnknownFields ContainerUnknown { get; }
            public UnknownFields WrapperUnknown { get; }

            public EnvelopeContainer(ulong modified, byte[] payload, UnknownFields containerUnknown, UnknownFields wrapperUnknown)
            {
                Modified = modified;
                Payload = payload;
                ContainerUnknown = containerUnknown;
                WrapperUnknown = wrapperUnknown;
            }
        }
    }

    internal sealed class NightLightFormatException : Exception
    {
        public NightLightFormatException(string message) : base(message)
        {
        }
    }

    /// <summary>Bond CompactBinary v1 field types used by the Night Light value.</summary>
    internal enum BondType : byte
    {
        Bool = 2,
        UInt8 = 3,
        UInt16 = 4,
        UInt32 = 5,
        UInt64 = 6,
        Float = 7,
        Double = 8,
        String = 9,
        Struct = 10,
        List = 11,
        Set = 12,
        Map = 13,
        Int8 = 14,
        Int16 = 15,
        Int32 = 16,
        Int64 = 17,
        WString = 18
    }

    internal sealed class UnknownField
    {
        public ushort Id { get; }
        public BondType Type { get; }
        public byte[] Value { get; }

        public UnknownField(ushort id, BondType type, byte[] value)
        {
            Id = id;
            Type = type;
            Value = value;
        }
    }

    /// <summary>Fields the decoder does not model, kept as raw encoded values in ascending ID order.</summary>
    internal sealed class UnknownFields
    {
        private readonly List<UnknownField> _fields = new();

        public IReadOnlyList<UnknownField> Fields => _fields;

        public void Capture(CompactBinaryReader reader, ushort id, BondType type)
        {
            byte[] value = reader.ReadRawValue(type);
            var field = new UnknownField(id, type, value);
            int index = 0;
            while (index < _fields.Count && _fields[index].Id <= id) index++;
            _fields.Insert(index, field);
        }
    }

    /// <summary>
    /// Reader for the subset of Bond CompactBinary v1 used by CloudStore. It validates bounds and types;
    /// malformed values are rejected instead of being written back.
    /// </summary>
    internal sealed class CompactBinaryReader
    {
        private const int MaxNestingDepth = 64;

        private readonly byte[] _data;
        private int _position;

        public CompactBinaryReader(byte[] data)
        {
            _data = data ?? throw new ArgumentNullException(nameof(data));
        }

        public void ReadMarshaledHeader()
        {
            if (ReadByte() != 0x43 || ReadByte() != 0x42 || ReadByte() != 0x01 || ReadByte() != 0x00)
                throw new NightLightFormatException("The Night Light value has an invalid Bond header.");
        }

        public void ExpectEnd()
        {
            if (_position != _data.Length)
                throw new NightLightFormatException("The Night Light value has trailing data.");
        }

        public void ReadFields(Action<CompactBinaryReader, ushort, BondType> onField)
        {
            while (true)
            {
                FieldHeader header = ReadFieldHeader();
                if (header.Kind == FieldHeaderKind.Stop) return;
                if (header.Kind == FieldHeaderKind.StopBase)
                    throw new NightLightFormatException("The Night Light value uses an unsupported struct boundary.");
                onField(this, header.Id, header.Type);
            }
        }

        public byte[] ReadRawValue(BondType type)
        {
            int start = _position;
            SkipValue(type, 0);
            var value = new byte[_position - start];
            Array.Copy(_data, start, value, 0, value.Length);
            return value;
        }

        public bool ReadBool() => ReadByte() != 0;

        public sbyte ReadInt8() => unchecked((sbyte)ReadByte());

        public short ReadInt16()
        {
            ushort raw = checked((ushort)ReadVarint());
            int value = raw >> 1;
            return (short)((raw & 1) != 0 ? ~value : value);
        }

        public int ReadInt32()
        {
            uint raw = checked((uint)ReadVarint());
            int value = (int)(raw >> 1);
            return (raw & 1) != 0 ? ~value : value;
        }

        public ulong ReadUInt64() => ReadVarint();

        public (BondType ElementType, uint Count) ReadListHeader()
        {
            BondType elementType = ReadTypeByte();
            uint count = checked((uint)ReadVarint());
            return (elementType, count);
        }

        public byte[] ReadBytes(int length)
        {
            if (length < 0 || _position > _data.Length - length)
                throw new NightLightFormatException("The Night Light value ends unexpectedly.");
            var result = new byte[length];
            Array.Copy(_data, _position, result, 0, length);
            _position += length;
            return result;
        }

        private byte ReadByte()
        {
            if (_position >= _data.Length) throw new NightLightFormatException("The Night Light value ends unexpectedly.");
            return _data[_position++];
        }

        private ulong ReadVarint()
        {
            ulong value = 0;
            for (int index = 0; index < 10; index++)
            {
                byte current = ReadByte();
                ulong part = (ulong)(current & 0x7F);
                int shift = index * 7;
                if (shift == 63 && part > 1)
                    throw new NightLightFormatException("The Night Light value contains an invalid integer.");
                value |= part << shift;
                if ((current & 0x80) == 0) return value;
            }
            throw new NightLightFormatException("The Night Light value contains an invalid integer.");
        }

        private BondType ReadTypeByte() => ToBondType((byte)(ReadByte() & 0x1F));

        private FieldHeader ReadFieldHeader()
        {
            byte raw = ReadByte();
            byte typeId = (byte)(raw & 0x1F);
            byte idBits = (byte)(raw >> 5);

            if (typeId == 0 && idBits == 0) return new FieldHeader(FieldHeaderKind.Stop, 0, BondType.Bool);
            if (typeId == 1 && idBits == 0) return new FieldHeader(FieldHeaderKind.StopBase, 0, BondType.Bool);

            BondType type = ToBondType(typeId);
            ushort id = idBits switch
            {
                7 => (ushort)(ReadByte() | (ReadByte() << 8)),
                6 => ReadByte(),
                _ => idBits
            };
            return new FieldHeader(FieldHeaderKind.Field, id, type);
        }

        private void SkipValue(BondType type, int depth)
        {
            switch (type)
            {
                case BondType.Bool:
                case BondType.UInt8:
                case BondType.Int8:
                    ReadByte();
                    return;

                case BondType.UInt16:
                case BondType.UInt32:
                case BondType.UInt64:
                case BondType.Int16:
                case BondType.Int32:
                case BondType.Int64:
                    ReadVarint();
                    return;

                case BondType.Float:
                    ReadBytes(4);
                    return;

                case BondType.Double:
                    ReadBytes(8);
                    return;

                case BondType.String:
                    ReadBytes(checked((int)ReadVarint()));
                    return;

                case BondType.WString:
                {
                    ulong units = ReadVarint();
                    if (units > int.MaxValue / 2)
                        throw new NightLightFormatException("The Night Light value contains an invalid string.");
                    ReadBytes((int)units * 2);
                    return;
                }

                case BondType.Struct:
                    SkipStruct(Nest(depth));
                    return;

                case BondType.List:
                case BondType.Set:
                {
                    int nextDepth = Nest(depth);
                    (BondType elementType, uint count) = ReadListHeader();
                    if (count > (uint)(_data.Length - _position))
                        throw new NightLightFormatException("The Night Light value contains an invalid list.");
                    for (uint i = 0; i < count; i++) SkipValue(elementType, nextDepth);
                    return;
                }

                case BondType.Map:
                {
                    int nextDepth = Nest(depth);
                    BondType keyType = ReadTypeByte();
                    BondType valueType = ReadTypeByte();
                    uint count = checked((uint)ReadVarint());
                    if ((ulong)count * 2 > (ulong)(_data.Length - _position))
                        throw new NightLightFormatException("The Night Light value contains an invalid map.");
                    for (uint i = 0; i < count; i++)
                    {
                        SkipValue(keyType, nextDepth);
                        SkipValue(valueType, nextDepth);
                    }
                    return;
                }

                default:
                    throw new NightLightFormatException($"The Night Light value uses unsupported type {type}.");
            }
        }

        private void SkipStruct(int depth)
        {
            while (true)
            {
                FieldHeader header = ReadFieldHeader();
                if (header.Kind == FieldHeaderKind.Stop) return;
                if (header.Kind == FieldHeaderKind.StopBase) continue;
                SkipValue(header.Type, depth);
            }
        }

        private static int Nest(int depth)
        {
            if (depth >= MaxNestingDepth)
                throw new NightLightFormatException("The Night Light value is nested too deeply.");
            return depth + 1;
        }

        private static BondType ToBondType(byte value) => value switch
        {
            2 => BondType.Bool,
            3 => BondType.UInt8,
            4 => BondType.UInt16,
            5 => BondType.UInt32,
            6 => BondType.UInt64,
            7 => BondType.Float,
            8 => BondType.Double,
            9 => BondType.String,
            10 => BondType.Struct,
            11 => BondType.List,
            12 => BondType.Set,
            13 => BondType.Map,
            14 => BondType.Int8,
            15 => BondType.Int16,
            16 => BondType.Int32,
            17 => BondType.Int64,
            18 => BondType.WString,
            _ => throw new NightLightFormatException($"The Night Light value uses unknown type {value}.")
        };

        private enum FieldHeaderKind
        {
            Field,
            Stop,
            StopBase
        }

        private readonly struct FieldHeader
        {
            public FieldHeaderKind Kind { get; }
            public ushort Id { get; }
            public BondType Type { get; }

            public FieldHeader(FieldHeaderKind kind, ushort id, BondType type)
            {
                Kind = kind;
                Id = id;
                Type = type;
            }
        }
    }

    /// <summary>Writer for the subset of Bond CompactBinary v1 used by CloudStore.</summary>
    internal sealed class CompactBinaryWriter
    {
        private readonly List<byte> _buffer = new();

        public byte[] ToArray() => _buffer.ToArray();

        public void WriteMarshaledHeader()
        {
            _buffer.Add(0x43);
            _buffer.Add(0x42);
            _buffer.Add(0x01);
            _buffer.Add(0x00);
        }

        public void WriteBool(bool value) => _buffer.Add(value ? (byte)1 : (byte)0);

        public void WriteInt8(sbyte value) => _buffer.Add(unchecked((byte)value));

        public void WriteInt16(short value)
        {
            ushort encoded = unchecked((ushort)((value << 1) ^ (value >> 15)));
            WriteVarint(encoded);
        }

        public void WriteBytes(byte[] value) => _buffer.AddRange(value);

        public void WriteUInt64(ulong value) => WriteVarint(value);

        public void WriteInt32(int value)
        {
            uint encoded = (uint)((value << 1) ^ (value >> 31));
            WriteVarint(encoded);
        }

        public void WriteListHeader(BondType elementType, uint count)
        {
            _buffer.Add((byte)elementType);
            WriteVarint(count);
        }

        public void WriteStruct(UnknownFields unknown, Action<StructWriter> writeFields)
        {
            var writer = new StructWriter(this, unknown.Fields);
            writeFields(writer);
            writer.FlushBefore(null);
            _buffer.Add(0x00);
        }

        private void WriteVarint(ulong value)
        {
            while (value >= 0x80)
            {
                _buffer.Add((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }
            _buffer.Add((byte)value);
        }

        internal sealed class StructWriter
        {
            private readonly CompactBinaryWriter _writer;
            private readonly IReadOnlyList<UnknownField> _pending;
            private int _pendingIndex;

            internal StructWriter(CompactBinaryWriter writer, IReadOnlyList<UnknownField> pending)
            {
                _writer = writer;
                _pending = pending;
            }

            public void Field(ushort id, BondType type, Action<CompactBinaryWriter> writeValue)
            {
                FlushBefore(id);
                _writer.WriteFieldHeader(id, type);
                writeValue(_writer);
            }

            public void Bool(ushort id, bool value) => Field(id, BondType.Bool, w => w.WriteBool(value));

            public void Int8(ushort id, sbyte value) => Field(id, BondType.Int8, w => w.WriteInt8(value));

            public void Int16(ushort id, short value) => Field(id, BondType.Int16, w => w.WriteInt16(value));

            public void Int32(ushort id, int value) => Field(id, BondType.Int32, w => w.WriteInt32(value));

            public void UInt64(ushort id, ulong value) => Field(id, BondType.UInt64, w => w.WriteUInt64(value));

            internal void FlushBefore(ushort? id)
            {
                while (_pendingIndex < _pending.Count &&
                       (!id.HasValue || _pending[_pendingIndex].Id < id.Value))
                {
                    UnknownField field = _pending[_pendingIndex++];
                    _writer.WriteFieldHeader(field.Id, field.Type);
                    _writer.WriteBytes(field.Value);
                }
            }
        }

        private void WriteFieldHeader(ushort id, BondType type)
        {
            byte typeId = (byte)type;
            if (id <= 5)
            {
                _buffer.Add((byte)(typeId | (id << 5)));
            }
            else if (id <= 0xFF)
            {
                _buffer.Add((byte)(typeId | 0xC0));
                _buffer.Add((byte)id);
            }
            else
            {
                _buffer.Add((byte)(typeId | 0xE0));
                _buffer.Add((byte)(id & 0xFF));
                _buffer.Add((byte)(id >> 8));
            }
        }
    }
}
