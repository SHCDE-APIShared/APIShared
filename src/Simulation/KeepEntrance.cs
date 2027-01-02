using System;
using System.IO;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using static System.Buffers.Binary.BinaryPrimitives;

namespace APIShared.Simulation
{
    // The keep door reference is the campfire. Its cardinal neighbour occupied
    // by STRUCT_KEEPDOOR is the threshold, in any rotation. Native load marks
    // this tile as roof even when it was ground in the running simulation.
    internal static unsafe class KeepEntrance
    {
        private const int Row = 12;
        internal const int Size = 4 + GamePlayerManagerAPI.MAX_PLAYERS * Row;

        private static bool Find(int player, out int id, out uint serial, out int x, out int y)
        {
            id = x = y = 0;
            serial = 0;
            if (!GamePlayerManagerAPI.Instance.TryGetPlayerResourcesById(player, out var r) ||
                r == null || r->r_KeepId == 0 || r->r_KeepDoorId == 0) return false;
            var tiles = GameTileManagerAPI.Instance;
            int cx = (int)r->r_KeepDoorTilePositionX, cy = (int)r->r_KeepDoorTilePositionY;
            if (!tiles.IsTileInsideMapBounds(cx, cy) || tiles.GetTileId(cx, cy) != r->r_KeepDoorTileId) return false;
            for (int d = 0; d < 4; d++)
            {
                x = cx + (d == 0 ? -1 : d == 1 ? 1 : 0);
                y = cy + (d == 2 ? -1 : d == 3 ? 1 : 0);
                if (!tiles.IsTileInsideMapBounds(x, y)) continue;
                id = tiles.GetTileId(x, y);
                if (!tiles.IsValidTileId(id) || id == 0 ||
                    !BuildingAccess.TryGetById(tiles.GetTileBuildingId(id), out var part, out _) ||
                    part == null || part->r_BuildingType != eStructs.STRUCT_KEEPDOOR ||
                    part->r_PlayerIdOwner != player || part->r_GlobalId == 0) continue;
                serial = part->r_GlobalId;
                return true;
            }
            return false;
        }

        internal static byte[] Capture(int tick)
        {
            var result = new byte[Size];
            WriteInt32LittleEndian(result, tick);
            for (int p = 1; p <= GamePlayerManagerAPI.MAX_PLAYERS; p++)
            {
                if (!Find(p, out int id, out uint serial, out _, out _)) continue;
                var flags = GameTileManagerAPI.Instance.GetTilePropertyFlag(id);
                if ((flags & ~WorldTileInfo.TerrainLandMarker) != 0) continue;
                var row = result.AsSpan(4 + (p - 1) * Row);
                WriteInt32LittleEndian(row, id);
                WriteUInt32LittleEndian(row.Slice(4), serial);
                WriteUInt32LittleEndian(row.Slice(8), (uint)flags);
            }
            return result;
        }

        internal static void Validate(ReadOnlySpan<byte> data, int tick)
        {
            if (data.Length != Size || ReadInt32LittleEndian(data) != tick)
                throw new InvalidDataException("Invalid keep entrance snapshot.");
            for (int i = 4; i < Size; i += Row)
            {
                uint id = ReadUInt32LittleEndian(data.Slice(i)), serial = ReadUInt32LittleEndian(data.Slice(i + 4));
                uint flags = ReadUInt32LittleEndian(data.Slice(i + 8));
                if (id >= GameTileManagerView.NativePackedTileCapacity || (id == 0) != (serial == 0) ||
                    (flags != 0 && (id == 0 || flags != (uint)WorldTileInfo.TerrainLandMarker)))
                    throw new InvalidDataException("Invalid keep entrance identity or flags.");
            }
        }

        internal static bool Matches(ReadOnlySpan<byte> row, int id, uint serial, TilePropertyFlag flags) =>
            id > 0 && serial != 0 && id == ReadInt32LittleEndian(row) && serial == ReadUInt32LittleEndian(row.Slice(4)) &&
            (uint)flags == (ReadUInt32LittleEndian(row.Slice(8)) | (uint)TilePropertyFlag.IsElevated);

        internal static int Restore(ReadOnlySpan<byte> data, int tick)
        {
            Validate(data, tick);
            int count = 0;
            var tiles = GameTileManagerAPI.Instance;
            var paths = GamePathingManagerAPI.Instance;
            for (int p = 1; p <= GamePlayerManagerAPI.MAX_PLAYERS; p++)
            {
                var row = data.Slice(4 + (p - 1) * Row, Row);
                if (ReadInt32LittleEndian(row) == 0 || !Find(p, out int id, out uint serial, out int x, out int y)) continue;
                var flags = tiles.GetTilePropertyFlag(id);
                if (!Matches(row, id, serial, flags)) continue;
                tiles.SetTilePropertyFlag(id, flags & ~TilePropertyFlag.IsElevated);
                if (!paths.RecalculateTileAndNeighbours(x, y))
                {
                    tiles.SetTilePropertyFlag(id, flags);
                    throw new InvalidDataException("Keep entrance path refresh unavailable.");
                }
                count++;
            }
            return count;
        }
    }
}
