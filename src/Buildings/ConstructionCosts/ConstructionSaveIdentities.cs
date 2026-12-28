using RuntimeFile = global::APIShared.Internal.RuntimeFile;
using System;
using System.Collections.Generic;
using System.IO;
using ICSharpCode.SharpZipLib.Checksum;
using SHCDESE.Interop.Enums;

namespace APIShared.Buildings
{
    // Vanilla save format 236 and the three identity tables read by construction refunds.
    // Unknown, ambiguous or damaged tables leave receipts in the comparison. Never infer
    // staleness from a missing section or from the previous world that is still in memory.
    internal sealed class ConstructionSaveIdentities : IDisposable
    {
        private const int Format = 236;
        private const int DirectoryHeader = 32;
        private readonly BinaryReader reader;
        private readonly long payload;
        private readonly Dictionary<int, Section> sections = new Dictionary<int, Section>();
        private readonly Dictionary<int, byte[]> tables = new Dictionary<int, byte[]>();

        private readonly struct Section
        {
            internal Section(int size, int stored, bool compressed, int offset)
            { Size = size; Stored = stored; Compressed = compressed; Offset = offset; }
            internal readonly int Size, Stored, Offset;
            internal readonly bool Compressed;
        }

        private ConstructionSaveIdentities(BinaryReader reader)
        {
            this.reader = reader;
            Stream file = reader.BaseStream;
            int first = reader.ReadInt32();
            if (first < 0)
            {
                if (first != -1 && first != -2) throw new InvalidDataException("Unknown save preamble.");
                int length = 0;
                for (int i = 0; i < 6; i++)
                {
                    length = reader.ReadInt32();
                    Skip(file, length);
                }
                if (length != 0)
                {
                    int restart = reader.ReadInt32();
                    if (restart < 0 || restart >= 2000000) throw new InvalidDataException("Invalid save restart block.");
                    if (restart != 0) Skip(file, restart + 4);
                }
            }
            else file.Position = 0;

            long directory = file.Position;
            int size = reader.ReadInt32();
            if (size != 2036 && size != 3036 && size != 4036) throw new InvalidDataException("Unknown save directory.");
            int capacity = (size - 36) / 20;
            int payloadLength = reader.ReadInt32(), count = reader.ReadInt32(), format = reader.ReadInt32();
            payload = directory + size;
            if (format != Format || count < 0 || count > capacity ||
                payloadLength < 0 || payload > file.Length - payloadLength)
                throw new InvalidDataException("Unsupported save format or invalid directory bounds.");

            file.Position = directory + DirectoryHeader;
            var rows = new int[5, capacity];
            for (int column = 0; column < rows.GetLength(0); column++)
                for (int row = 0; row < capacity; row++) rows[column, row] = reader.ReadInt32();
            for (int row = 0; row < count; row++)
            {
                int decoded = rows[0, row], stored = rows[1, row], tag = rows[2, row], compression = rows[3, row], offset = rows[4, row];
                if (decoded < 0 || stored < 0 || offset < 0 || offset > payloadLength - stored ||
                    (compression != 0 && compression != 1))
                    throw new InvalidDataException("Invalid native save section.");
                if (tag != 4013 && tag != 3015 && tag != 2025) continue;
                if (sections.ContainsKey(tag)) throw new InvalidDataException("Ambiguous native identity section.");
                sections.Add(tag, new Section(decoded, stored, compression == 1, offset));
            }
        }

        internal static ConstructionSaveIdentities TryOpen(string path)
        {
            BinaryReader reader = null;
            try
            {
                reader = new BinaryReader(RuntimeFile.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                return new ConstructionSaveIdentities(reader);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is InvalidDataException)
            { reader?.Dispose(); return null; }
        }

        public void Dispose() => reader.Dispose();

        // The table layouts match Vanilla's save descriptors at 0x336FB8, 0x337030 and
        // 0x337060. A reused slot is stale even if its owner still happens to match.
        internal bool IsStale(ConstructionObjectIdentity identity, int payer)
        {
            switch (identity.Kind)
            {
                case ConstructionObjectKind.Building:
                    return IsStale(identity, payer, 4013, 4000, 0x32C, 0xD0, 0xD6, 0xD8);
                case ConstructionObjectKind.Unit:
                    return IsStale(identity, payer, 3015, 10000, 0x490, 0x88, 0x92, 0x94);
                case ConstructionObjectKind.Decoration:
                    return IsStale(identity, payer, 2025, 6000, 0xE8, 0x3C, 0x40, 0x44, decoration: true);
                default: return false;
            }
        }

        private bool IsStale(ConstructionObjectIdentity identity, int payer, int tag, int count,
            int stride, int aliveOffset, int ownerOffset, int globalOffset, bool decoration = false)
        {
            byte[] data = Table(tag, stride * count);
            if (data == null) return false;
            if (identity.Slot >= count || decoration && identity.Slot < 25) return true;
            int row = identity.Slot * stride;
            int state = U16(data, row + aliveOffset);
            return (state != (int)AliveState.IsAlive && state != (int)AliveState.NeedsInit) ||
                U32(data, row + globalOffset) != identity.GlobalId ||
                U16(data, row + ownerOffset) != payer ||
                (decoration && U16(data, row + 0x3E) != (int)ProjectileType.Brazier);
        }

        private byte[] Table(int tag, int size)
        {
            if (tables.TryGetValue(tag, out byte[] cached)) return cached;
            byte[] table = null;
            if (sections.TryGetValue(tag, out Section section) && section.Size == size && section.Stored <= size + 65536)
            {
                try
                {
                    reader.BaseStream.Position = payload + section.Offset;
                    byte[] data = reader.ReadBytes(section.Stored);
                    if (data.Length == section.Stored)
                    {
                        if (!section.Compressed && data.Length == size) table = data;
                        else if (section.Compressed) table = Inflate(data, size);
                    }
                }
                catch (Exception error) when (error is IOException || error is InvalidDataException) { }
            }
            tables.Add(tag, table);
            return table;
        }

        private static void Skip(Stream file, int length)
        {
            if (length < 0 || length > file.Length - file.Position) throw new InvalidDataException("Invalid save preamble block.");
            file.Position += length;
        }

        private static int U16(byte[] data, int index) => data[index] | data[index + 1] << 8;
        private static uint U32(byte[] data, int index) => (uint)(U16(data, index) | U16(data, index + 2) << 16);

        // Vanilla saves these tables with PKWARE DCL binary literals. A compressed section
        // wraps the DCL stream in its decoded length, compressed length and CRC32. Keep input,
        // output and back-references bounded. A different encoding supplies no stale proof.
        private static byte[] Inflate(byte[] section, int size)
        {
            if (section.Length < 14 || U32(section, 0) != size || U32(section, 4) != section.Length - 12) return null;
            var bits = new Bits(section);
            if (bits.Read(8) != 0) return null;
            int dictionary = bits.Read(8);
            if (dictionary < 4 || dictionary > 6) return null;
            var output = new byte[size];
            int pos = 0;
            while (true)
            {
                if (bits.Read(1) == 0)
                {
                    if (pos == size) return null;
                    output[pos++] = (byte)bits.Read(8);
                    continue;
                }
                int symbol = bits.Decode(LengthCode);
                int length = LengthBase[symbol] + bits.Read(LengthExtra[symbol]);
                if (length == 519) break;
                int distanceBits = length == 2 ? 2 : dictionary;
                int distance = (bits.Decode(DistanceCode) << distanceBits) + bits.Read(distanceBits) + 1;
                if (distance > pos || length > size - pos) return null;
                for (int i = 0; i < length; i++, pos++) output[pos] = output[pos - distance];
            }
            if (pos != size) return null;
            var crc = new Crc32();
            crc.Update(output);
            return crc.Value == U32(section, 8) ? output : null;
        }

        private static readonly int[] LengthBase = { 3, 2, 4, 5, 6, 7, 8, 9, 10, 12, 16, 24, 40, 72, 136, 264 };
        private static readonly int[] LengthExtra = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 };
        private static readonly Code LengthCode = new Code(2, 35, 36, 53, 38, 23);
        private static readonly Code DistanceCode = new Code(2, 20, 53, 230, 247, 151, 248);

        private sealed class Code
        {
            internal readonly int[] Counts = new int[14];
            internal readonly int[] Symbols;
            internal Code(params byte[] runs)
            {
                var lengths = new List<int>();
                foreach (byte run in runs)
                    for (int i = 0; i <= run >> 4; i++) lengths.Add(run & 15);
                Symbols = new int[lengths.Count];
                int position = 0;
                for (int length = 1; length < Counts.Length; length++)
                    for (int symbol = 0; symbol < lengths.Count; symbol++)
                        if (lengths[symbol] == length) { Counts[length]++; Symbols[position++] = symbol; }
            }
        }

        private sealed class Bits
        {
            private readonly byte[] data;
            private int index = 12, available, buffer;
            internal Bits(byte[] data) { this.data = data; }

            internal int Read(int count)
            {
                while (available < count)
                {
                    if (index == data.Length) throw new InvalidDataException("Truncated DCL stream.");
                    buffer |= data[index++] << available;
                    available += 8;
                }
                int value = buffer & ((1 << count) - 1);
                buffer >>= count;
                available -= count;
                return value;
            }

            internal int Decode(Code table)
            {
                int code = 0, first = 0, offset = 0;
                for (int length = 1; length < table.Counts.Length; length++)
                {
                    code = (code << 1) | (Read(1) ^ 1);
                    int count = table.Counts[length];
                    if (code - first < count) return table.Symbols[offset + code - first];
                    offset += count;
                    first = (first + count) << 1;
                }
                throw new InvalidDataException("Invalid DCL code.");
            }
        }
    }
}
