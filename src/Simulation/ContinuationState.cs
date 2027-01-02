using System;
using System.IO;
using System.Runtime.InteropServices;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using static System.Buffers.Binary.BinaryPrimitives;

namespace APIShared.Simulation
{
    // FBCB9319. The shared table has two consumers. Only +2/+9C48 belongs
    // to the simulation. The other cursor can differ between synchronized PCs.
    internal static unsafe class ContinuationState
    {
        internal const int Random = 0x856A6D0, Count = 20000, Cursor = 0x9C48;
        private const int Header = 16, LordSize = 16;
        internal const int Size = Header + GamePlayerManagerAPI.MAX_PLAYERS * LordSize;

        internal static ushort Next(ref uint state)
        {
            state = unchecked(state * 214013U + 2531011U);
            return (ushort)((state >> 16) & 32767);
        }

        // Compose affine steps by squaring. This keeps checkpoint capture independent
        // of cursor position and does not touch the game's thread-local CRT generator.
        internal static ushort Previous(uint seed, int cursor)
        {
            if ((uint)cursor >= Count) throw new InvalidDataException("Invalid simulation cursor.");
            int steps = cursor == 0 ? Count : cursor;
            unchecked
            {
                uint factor = 214013, add = 2531011;
                for (; steps != 0; steps >>= 1)
                {
                    if ((steps & 1) != 0) seed = seed * factor + add;
                    add *= factor + 1;
                    factor *= factor;
                }
                return (ushort)((seed >> 16) & 32767);
            }
        }

        private static GameUnit* Lord(int player, out int slot)
        {
            slot = 0;
            if (!GamePlayerManagerAPI.Instance.TryGetPlayerResourcesById(player, out GamePlayerResources* r) ||
                r == null || r->r_LordUnitId == 0 || r->r_LordUnitId > int.MaxValue) return null;
            slot = (int)r->r_LordUnitId;
            return UnitAccess.TryGetById(GameUnitManagerAPI.Instance, slot, out GameUnit* u, out _) &&
                UnitAccess.IsReallyAlive(u) && u->r_UnitChimp == eChimps.CHIMP_TYPE_LORD &&
                u->r_ControllableForPlayerId == player && u->r_GlobalId != 0 &&
                u->r_CurrentHealth > 0 && u->r_MaxHealth > 0 ? u : null;
        }

        internal static byte[] Capture(IntPtr module, int tick)
        {
            byte* r = (byte*)module + Random;
            byte[] data = new byte[Size];
            Span<byte> b = data;
            WriteInt32LittleEndian(b, tick);
            uint seed = *(uint*)(r + 4);
            int cursor = *(int*)(r + Cursor);
            ushort word = *(ushort*)(r + 2);
            // Do not infer the base table from an inconsistent or custom generator.
            if ((uint)cursor < Count && Previous(seed, cursor) == word)
            {
                WriteUInt32LittleEndian(b.Slice(4), seed);
                WriteInt32LittleEndian(b.Slice(8), cursor);
                WriteUInt16LittleEndian(b.Slice(12), word);
                b[14] = 1;
            }
            for (int p = 1; p <= GamePlayerManagerAPI.MAX_PLAYERS; ++p)
            {
                GameUnit* u = Lord(p, out int slot);
                if (u == null || u->r_CurrentHealth > u->r_MaxHealth || u->r_MaxHealth > int.MaxValue) continue;
                Span<byte> row = b.Slice(Header + (p - 1) * LordSize);
                WriteInt32LittleEndian(row, slot);
                WriteUInt32LittleEndian(row.Slice(4), u->r_GlobalId);
                WriteUInt32LittleEndian(row.Slice(8), u->r_CurrentHealth);
                WriteUInt32LittleEndian(row.Slice(12), u->r_MaxHealth);
            }
            return data;
        }

        internal static void Validate(ReadOnlySpan<byte> b, int tick)
        {
            if (b.Length != Size || ReadInt32LittleEndian(b) != tick || b[14] > 1 || b[15] != 0 ||
                (b[14] == 0 ? ReadUInt64LittleEndian(b.Slice(4)) != 0 || ReadUInt16LittleEndian(b.Slice(12)) != 0 :
                Previous(ReadUInt32LittleEndian(b.Slice(4)), ReadInt32LittleEndian(b.Slice(8))) != ReadUInt16LittleEndian(b.Slice(12))))
                throw new InvalidDataException("Invalid simulation continuation or tick.");
            for (int i = Header; i < Size; i += LordSize)
            {
                var row = b.Slice(i);
                if (ReadUInt64LittleEndian(row) == 0 && ReadUInt64LittleEndian(row.Slice(8)) == 0) continue;
                int hp = ReadInt32LittleEndian(row.Slice(8));
                if (ReadInt32LittleEndian(row) <= 0 || ReadUInt32LittleEndian(row.Slice(4)) == 0 ||
                    hp <= 0 || hp > ReadInt32LittleEndian(row.Slice(12)))
                    throw new InvalidDataException("Invalid lord health.");
            }
        }

        internal static int RestoreLords(ReadOnlySpan<byte> b)
        {
            int changes = 0;
            for (int p = 1; p <= GamePlayerManagerAPI.MAX_PLAYERS; ++p)
            {
                var row = b.Slice(Header + (p - 1) * LordSize);
                int id = ReadInt32LittleEndian(row);
                if (id == 0) continue;
                GameUnit* u = Lord(p, out int slot);
                if (u == null || slot != id || u->r_GlobalId != ReadUInt32LittleEndian(row.Slice(4))) continue;
                uint hp = ReadUInt32LittleEndian(row.Slice(8)), max = ReadUInt32LittleEndian(row.Slice(12));
                if (hp == u->r_CurrentHealth && max == u->r_MaxHealth) continue;
                u->r_CurrentHealth = hp;
                u->r_MaxHealth = max;
                u->r_CurrentHealthPercentage = (ushort)(100UL * hp / max);
                u->r_HealthBarBlocks = (uint)(u->r_CurrentHealthPercentage / 10);
                ++changes;
            }
            return changes;
        }

        internal static bool RestoreRandom(IntPtr module, ReadOnlySpan<byte> b)
        {
            return RestoreStream((byte*)module + Random, b);
        }

        // Load and repair only. Rebuild even for a matching seed because a
        // repaired client can have stale table entries with the same seed.
        internal static bool RestoreStream(byte* r, ReadOnlySpan<byte> b)
        {
            if (b[14] == 0) return false;
            uint seed = ReadUInt32LittleEndian(b.Slice(4));
            *(uint*)(r + 4) = seed;
            ushort* table = (ushort*)(r + 8);
            for (int i = 0; i < Count; ++i) table[i] = Next(ref seed);
            *(int*)(r + Cursor) = ReadInt32LittleEndian(b.Slice(8));
            *(ushort*)(r + 2) = ReadUInt16LittleEndian(b.Slice(12));
            return true;
        }
    }
}
