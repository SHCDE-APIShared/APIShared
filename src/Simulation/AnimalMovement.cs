using System;
using System.IO;
using APIShared.Wildlife;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using static System.Buffers.Binary.BinaryPrimitives;
using static APIShared.Wildlife.HerdNativeAssembly;

namespace APIShared.Simulation
{
    // Preserve the staggered sector inputs and the last completed danger pass.
    // 0x126810 refreshes two columns per scheduled step (0xD1C75/84), whereas
    // load rebuilds all 80. The old counts remain relevant until the next sweep.
    internal static class AnimalMovement
    {
        private const int Cells = SectorsPerSide * SectorsPerSide, Prey = 0x2C;
        private const int MaxUnits = 10000, Header = 8, UnitRow = 12, LegacyCellRow = 8, CellRow = 14;
        // The high bit distinguishes an empty extended grid from an old empty grid.
        // 0x1271A0 phase 150 derives +34 from +0C/+30/+28 after the staggered
        // column updates. A full rebuild on load advances this decision too early.
        private const int Extended = 0x8000, Structures = 0x0C, Occupants = 0x30, Danger = 0x34;
        internal const int Maximum = Header + MaxUnits * UnitRow + Cells * CellRow;
        internal const int GridSize = Cells * SectorStride;

        internal static unsafe Span<byte> Grid(IntPtr module) =>
            new Span<byte>((byte*)module + HerdRuntime.GridRva, GridSize);

        private static bool Animal(eChimps type)
        {
            switch (type)
            {
                case eChimps.CHIMP_TYPE_QUARRY_OX:
                case eChimps.CHIMP_TYPE_TRADER_HORSE:
                case eChimps.CHIMP_TYPE_DEER:
                case eChimps.CHIMP_TYPE_LION:
                case eChimps.CHIMP_TYPE_RABBIT:
                case eChimps.CHIMP_TYPE_CAMEL:
                case eChimps.CHIMP_TYPE_CROW:
                case eChimps.CHIMP_TYPE_SEAGULL:
                case eChimps.CHIMP_TYPE_COW:
                case eChimps.CHIMP_TYPE_DOG:
                case eChimps.CHIMP_TYPE_CHICKEN:
                case eChimps.CHIMP_TYPE_WAR_DOG:
                case eChimps.CHIMP_TYPE_BURNING_ANIMAL_BIG:
                case eChimps.CHIMP_TYPE_BURNING_ANIMAL_SMALL:
                case eChimps.CHIMP_TYPE_GOAT:
                case eChimps.CHIMP_TYPE_HYENA:
                case eChimps.CHIMP_TYPE_CROCODILE: return true;
                default: return false;
            }
        }

        // Corpses and burning animals still advance their last movement/animation
        // in occupied slots. Combat eligibility would discard their speed. Never
        // write life state, damage, corpse flags or free-list information here.
        private static bool OccupiedAnimal(in GameUnit u) =>
            u.r_AliveState == AliveState.IsAlive && u.r_GlobalId != 0 && Animal(u.r_UnitChimp);

        private static bool Empty(ReadOnlySpan<byte> cell) =>
            ReadInt32LittleEndian(cell.Slice(SectorPredatorsOffset)) == 0 &&
            ReadInt32LittleEndian(cell.Slice(Prey)) == 0 &&
            ReadInt32LittleEndian(cell.Slice(SectorUnitsOffset)) == 0 &&
            ReadInt32LittleEndian(cell.Slice(Structures)) == 0 &&
            ReadInt32LittleEndian(cell.Slice(Occupants)) == 0 &&
            ReadInt32LittleEndian(cell.Slice(Danger)) == 0;

        internal static byte[] Capture(ReadOnlySpan<GameUnit> units, ReadOnlySpan<byte> grid, int tick, bool includeAppearance = true)
        {
            int animals = 0, cells = 0;
            if (units.Length > MaxUnits) throw new InvalidDataException("Unexpected unit capacity.");
            for (int i = 0; i < units.Length; i++)
                if (OccupiedAnimal(in units[i])) ++animals;
            for (int i = 0; i < Cells; i++)
                if (!Empty(grid.Slice(i * SectorStride))) ++cells;

            byte[] data = new byte[Header + animals * UnitRow + cells * CellRow];
            Span<byte> b = data;
            WriteInt32LittleEndian(b, tick);
            WriteUInt16LittleEndian(b.Slice(4), (ushort)animals);
            WriteUInt16LittleEndian(b.Slice(6), (ushort)(Extended | cells));
            int pos = Header;
            for (int i = 0; i < units.Length; i++)
            {
                ref readonly GameUnit u = ref units[i];
                if (!OccupiedAnimal(in u)) continue;
                var row = b.Slice(pos, UnitRow);
                WriteUInt16LittleEndian(row, (ushort)i); // span index, never a game ID
                WriteUInt16LittleEndian(row.Slice(2), (ushort)u.r_UnitChimp);
                WriteUInt32LittleEndian(row.Slice(4), u.r_GlobalId);
                WriteUInt16LittleEndian(row.Slice(8), u.r_CurrentSpeed);
                // A colour mismatch alone must not trigger an automatic world repair.
                // Keep the original material flags for archives and explicit transfers.
                if (includeAppearance && u.r_UnitChimp == eChimps.CHIMP_TYPE_CHICKEN &&
                    (u.r_GameMaterialIndex == GM.GM_BODY_CHICKEN_BROWN ||
                    u.r_GameMaterialIndex == GM.GM_BODY_CHICKEN))
                    row[10] = u.r_GameMaterialIndex == GM.GM_BODY_CHICKEN_BROWN ? (byte)1 : (byte)2;
                pos += UnitRow;
            }
            for (int i = 0; i < Cells; i++)
            {
                var cell = grid.Slice(i * SectorStride);
                if (Empty(cell)) continue;
                var row = b.Slice(pos, CellRow);
                WriteUInt16LittleEndian(row, (ushort)i);
                WriteUInt16LittleEndian(row.Slice(2), checked((ushort)ReadInt32LittleEndian(cell.Slice(SectorPredatorsOffset))));
                WriteUInt16LittleEndian(row.Slice(4), checked((ushort)ReadInt32LittleEndian(cell.Slice(Prey))));
                WriteUInt16LittleEndian(row.Slice(6), checked((ushort)ReadInt32LittleEndian(cell.Slice(SectorUnitsOffset))));
                WriteUInt16LittleEndian(row.Slice(8), checked((ushort)ReadInt32LittleEndian(cell.Slice(Structures))));
                WriteUInt16LittleEndian(row.Slice(10), checked((ushort)ReadInt32LittleEndian(cell.Slice(Occupants))));
                WriteUInt16LittleEndian(row.Slice(12), checked((ushort)ReadInt32LittleEndian(cell.Slice(Danger))));
                pos += CellRow;
            }
            Validate(data, tick);
            return data;
        }

        // Only on a private copy after ValidateWorld. Zero carries no known material.
        internal static bool NormalizeChickenColours(Span<byte> movement)
        {
            int end = Header + ReadUInt16LittleEndian(movement.Slice(4)) * UnitRow;
            bool found = false;
            for (int pos = Header; pos < end; pos += UnitRow)
            {
                if (movement[pos + 10] == 0) continue;
                movement[pos + 10] = 1;
                found = true;
            }
            return found;
        }

        internal static int Validate(ReadOnlySpan<byte> b, int tick)
        {
            if (b.Length < Header || ReadInt32LittleEndian(b) != tick)
                throw new InvalidDataException("Invalid animal movement tick.");
            int animals = ReadUInt16LittleEndian(b.Slice(4)), cells = ReadUInt16LittleEndian(b.Slice(6));
            int stride = (cells & Extended) == 0 ? LegacyCellRow : CellRow;
            cells &= ~Extended;
            if (animals > MaxUnits || cells > Cells || b.Length != Header + animals * UnitRow + cells * stride)
                throw new InvalidDataException("Invalid animal movement length.");
            int last = -1, pos = Header;
            for (int i = 0; i < animals; i++, pos += UnitRow)
            {
                var row = b.Slice(pos, UnitRow);
                int slot = ReadUInt16LittleEndian(row);
                var kind = (eChimps)ReadUInt16LittleEndian(row.Slice(2));
                int flag = ReadUInt16LittleEndian(row.Slice(10));
                if (slot <= last || slot >= MaxUnits || !Animal(kind) || ReadUInt32LittleEndian(row.Slice(4)) == 0 ||
                    (flag != 0 && (flag > 2 || kind != eChimps.CHIMP_TYPE_CHICKEN)))
                    throw new InvalidDataException("Invalid animal movement record.");
                last = slot;
            }
            last = -1;
            for (; pos < b.Length; pos += stride)
            {
                var row = b.Slice(pos, stride);
                int index = ReadUInt16LittleEndian(row);
                if (index <= last || index >= Cells || ReadUInt16LittleEndian(row.Slice(2)) > MaxUnits ||
                    ReadUInt16LittleEndian(row.Slice(4)) > MaxUnits || ReadUInt16LittleEndian(row.Slice(6)) > MaxUnits ||
                    (stride == CellRow && (ReadUInt16LittleEndian(row.Slice(8)) > SectorSize * SectorSize ||
                        ReadUInt16LittleEndian(row.Slice(10)) > SectorSize * SectorSize ||
                        ReadUInt16LittleEndian(row.Slice(12)) > 3)))
                    throw new InvalidDataException("Invalid animal sector.");
                last = index;
            }
            return stride;
        }

        internal static void Restore(Span<GameUnit> units, Span<byte> grid, ReadOnlySpan<byte> b, int tick)
        {
            int stride = Validate(b, tick);
            int boundary = Header + ReadUInt16LittleEndian(b.Slice(4)) * UnitRow;
            int pos = Header;
            for (; pos < boundary; pos += UnitRow)
            {
                var row = b.Slice(pos, UnitRow);
                int slot = ReadUInt16LittleEndian(row);
                if (slot >= units.Length) continue;
                ref GameUnit u = ref units[slot];
                if (!OccupiedAnimal(in u) || (ushort)u.r_UnitChimp != ReadUInt16LittleEndian(row.Slice(2)) ||
                    u.r_GlobalId != ReadUInt32LittleEndian(row.Slice(4))) continue;
                // Keep terrain-adjusted CurrentSpeed2 and the current step untouched.
                u.r_CurrentSpeed = ReadUInt16LittleEndian(row.Slice(8));
                if (row[10] != 0 && (u.r_GameMaterialIndex == GM.GM_BODY_CHICKEN ||
                    u.r_GameMaterialIndex == GM.GM_BODY_CHICKEN_BROWN))
                    u.r_GameMaterialIndex = row[10] == 1 ? GM.GM_BODY_CHICKEN_BROWN : GM.GM_BODY_CHICKEN;
            }
            for (int i = 0; i < Cells; ++i)
            {
                var cell = grid.Slice(i * SectorStride);
                bool present = pos < b.Length && ReadUInt16LittleEndian(b.Slice(pos)) == i;
                if (!present && Empty(cell)) continue;
                WriteInt32LittleEndian(cell.Slice(SectorPredatorsOffset), present ? ReadUInt16LittleEndian(b.Slice(pos + 2)) : 0);
                WriteInt32LittleEndian(cell.Slice(Prey), present ? ReadUInt16LittleEndian(b.Slice(pos + 4)) : 0);
                WriteInt32LittleEndian(cell.Slice(SectorUnitsOffset), present ? ReadUInt16LittleEndian(b.Slice(pos + 6)) : 0);
                if (stride == CellRow)
                {
                    WriteInt32LittleEndian(cell.Slice(Structures), present ? ReadUInt16LittleEndian(b.Slice(pos + 8)) : 0);
                    WriteInt32LittleEndian(cell.Slice(Occupants), present ? ReadUInt16LittleEndian(b.Slice(pos + 10)) : 0);
                    WriteInt32LittleEndian(cell.Slice(Danger), present ? ReadUInt16LittleEndian(b.Slice(pos + 12)) : 0);
                }
                if (present) pos += stride;
            }
        }
    }
}
