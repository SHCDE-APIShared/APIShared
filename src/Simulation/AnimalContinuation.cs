using System;
using System.IO;
using APIShared.Wildlife;
using SHCDESE.Interop.Enums;
using SHCDESE.API;
using static System.Buffers.Binary.BinaryPrimitives;

namespace APIShared.Simulation
{
    // FBCB9319. Raw tribe offsets, before the Extender's +0x2A adjustment.
    // 0x118130 advances the clock only for eligible herds, so tick % interval
    // cannot reconstruct it. Do not copy routes, membership or entity references.
    internal static class AnimalContinuation
    {
        internal const int Stride = 0x688, Capacity = HerdNativeAssembly.HerdCapacity;
        private const int Alive = 0x40, Kind = 0x42, Serial = 0x34, Limits = 0x5FC;
        private const int Header = 8, Row = 14;
        internal const int Maximum = AnimalMovement.Maximum + MaxHerdBytes;
        private const int MaxHerdBytes = Header + (Capacity - 1) * Row;
        internal const int End = HerdRuntime.ManagerRva + Capacity * Stride;

        internal static byte[] CaptureWorld(IntPtr module, int tick, bool includeAppearance)
        {
            byte[] herds = Capture(Records(module), tick);
            byte[] movement = AnimalMovement.Capture(GameUnitManagerAPI.Instance.GetUnitsAsSpan(), AnimalMovement.Grid(module), tick, includeAppearance);
            byte[] data = new byte[herds.Length + movement.Length];
            herds.CopyTo(data, 0);
            movement.CopyTo(data, herds.Length);
            return data;
        }

        internal static int ValidateWorld(ReadOnlySpan<byte> data, int tick)
        {
            if (data.Length < Header) throw new InvalidDataException("Missing animal header.");
            int count = ReadInt32LittleEndian(data.Slice(4));
            if ((uint)count >= Capacity || data.Length < Header + count * Row)
                throw new InvalidDataException("Invalid herd count.");
            int split = Header + count * Row;
            Validate(data.Slice(0, split), tick);
            AnimalMovement.Validate(data.Slice(split), tick);
            return split;
        }

        internal static int RestoreWorld(IntPtr module, ReadOnlySpan<byte> data, int tick)
        {
            int split = ValidateWorld(data, tick);
            AnimalMovement.Restore(GameUnitManagerAPI.Instance.GetUnitsAsSpan(), AnimalMovement.Grid(module), data.Slice(split), tick);
            return Restore(Records(module), data.Slice(0, split), tick);
        }

        private static bool Grows(HerdKind kind) =>
            kind == HerdKind.Deer || kind == HerdKind.Goat || kind == HerdKind.Lion ||
            kind == HerdKind.Hyena || kind == HerdKind.Rabbit;

        private static bool Eligible(ReadOnlySpan<byte> h) =>
            ReadInt16LittleEndian(h.Slice(Alive)) == (short)AliveState.IsAlive &&
            ReadUInt32LittleEndian(h.Slice(Serial)) != 0 &&
            Grows((HerdKind)ReadInt16LittleEndian(h.Slice(Kind)));

        internal static unsafe Span<byte> Records(IntPtr module) =>
            new Span<byte>((byte*)module + HerdRuntime.ManagerRva, Capacity * Stride);

        internal static byte[] Capture(ReadOnlySpan<byte> records, int tick)
        {
            int count = 0;
            for (int i = 1; i < Capacity; ++i)
                if (Eligible(records.Slice(i * Stride, Stride))) ++count;
            var data = new byte[Header + count * Row];
            Span<byte> b = data;
            WriteInt32LittleEndian(b, tick);
            WriteInt32LittleEndian(b.Slice(4), count);
            int pos = Header;
            for (int i = 1; i < Capacity; ++i)
            {
                var h = records.Slice(i * Stride, Stride);
                if (!Eligible(h)) continue;
                var row = b.Slice(pos, Row);
                WriteUInt16LittleEndian(row, (ushort)i);
                h.Slice(Kind, 2).CopyTo(row.Slice(2));
                h.Slice(Serial, 4).CopyTo(row.Slice(4));
                h.Slice(Limits, 6).CopyTo(row.Slice(8));
                pos += Row;
            }
            Validate(data, tick);
            return data;
        }

        internal static void Validate(ReadOnlySpan<byte> data, int tick)
        {
            if (data.Length < Header || data.Length > MaxHerdBytes || (data.Length - Header) % Row != 0 ||
                ReadInt32LittleEndian(data) != tick || ReadInt32LittleEndian(data.Slice(4)) != (data.Length - Header) / Row)
                throw new InvalidDataException("Invalid animal continuation or tick.");
            int last = 0;
            for (int pos = Header; pos < data.Length; pos += Row)
            {
                var row = data.Slice(pos, Row);
                int slot = ReadUInt16LittleEndian(row);
                int min = ReadInt16LittleEndian(row.Slice(8)), max = ReadInt16LittleEndian(row.Slice(10));
                if (slot <= last || slot >= Capacity || !Grows((HerdKind)ReadInt16LittleEndian(row.Slice(2))) ||
                    ReadUInt32LittleEndian(row.Slice(4)) == 0 || min < 0 || max < min || ReadInt16LittleEndian(row.Slice(12)) < 0)
                    throw new InvalidDataException("Invalid animal herd state.");
                last = slot;
            }
        }

        internal static int Restore(Span<byte> records, ReadOnlySpan<byte> data, int tick)
        {
            Validate(data, tick);
            int changes = 0;
            for (int pos = Header; pos < data.Length; pos += Row)
            {
                var row = data.Slice(pos, Row);
                var h = records.Slice(ReadUInt16LittleEndian(row) * Stride, Stride);
                if (!Eligible(h) || !row.Slice(2, 2).SequenceEqual(h.Slice(Kind, 2)) ||
                    !row.Slice(4, 4).SequenceEqual(h.Slice(Serial, 4))) continue;
                var target = h.Slice(Limits, 6);
                if (row.Slice(8).SequenceEqual(target)) continue;
                row.Slice(8).CopyTo(target);
                ++changes;
            }
            return changes;
        }
    }
}
