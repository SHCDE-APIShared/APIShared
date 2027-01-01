using System;
using System.Collections.Generic;
using APIShared.Pathfinding;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Simulation
{
    // Vanilla can redraw a crenel as high after building its edges. A load runs
    // the full edge builder, which rejects this cell in both directions. Reconcile
    // the running world instead of carrying obsolete edges across a load.
    internal static unsafe class CastleDirections
    {
        private const int Capacity = GameTileManagerView.NativePackedTileCapacity;
        private static readonly uint[] keeps = new uint[GamePlayerManagerAPI.MAX_PLAYERS];
        private static long session;
        private static byte* edges;
        private static TilePropertyFlag* flags;
        [ThreadStatic] private static bool refreshing;
        private static bool afterStart;
        private static int* offsets;
        private static int* nativeQueueCount;
        private static readonly List<int> repairs = new List<int>();

        internal static bool NeedsRefresh(TilePropertyFlag value, byte mask) =>
            mask != 0 && (value & (TilePropertyFlag.CrenelatedHigh | TilePropertyFlag.IsWall)) ==
                (TilePropertyFlag.CrenelatedHigh | TilePropertyFlag.IsWall);

        internal static void Initialize(IntPtr module)
        {
            edges = (byte*)module + 0x51890D0;
            flags = (TilePropertyFlag*)((byte*)module + 0x48F71B0);
            offsets = (int*)((byte*)module + 0x405EDB0);
            nativeQueueCount = (int*)((byte*)module + 0x60AD660 + 0x155F34);
            if (!TileRefreshBroker.TryRegister(APISharedPlugin.PluginGuid, "castle-directions", 0,
                Observe, out var registration, out string reason)) throw new InvalidOperationException(reason);
            if (!SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid, "castle-directions", Tick, out reason, -1000))
            {
                registration.Dispose();
                throw new InvalidOperationException(reason);
            }
            registration.SetEnabled(true);
        }

        // All observers can be called outside a mission. Only collect work here,
        // never mutate a graph in the middle of a native update.
        private static readonly object sync = new object();
        private static HashSet<int> pending = new HashSet<int>(), batch = new HashSet<int>();
        private static void Observe(int y, int id)
        {
            if (refreshing || (uint)id >= Capacity) return;
            lock (sync) pending.Add(id);
        }

        private static void Tick(int tick)
        {
            var world = MissionLifecycleService.ActiveContext;
            if (world == null || !ContinuationRuntime.EnabledFor(world.Mode.IsRealMultiplayer)) return;
            bool scan = afterStart || session != world.SessionId;
            afterStart = session != world.SessionId;
            session = world.SessionId;
            // Initial castle construction can bypass the local refresh entry,
            // including when the players appear after the first map tick.
            for (int i = 0; i < keeps.Length; i++)
            {
                uint keep = GamePlayerManagerAPI.Instance.TryGetPlayerResourcesById(i + 1, out var player) &&
                    player != null ? player->r_KeepId : 0;
                if (keep != 0 && keeps[i] != keep) scan = true;
                keeps[i] = keep;
            }
            lock (sync)
            {
                if (!scan && pending.Count == 0) return;
                var next = batch;
                batch = pending;
                pending = next;
            }
            try
            {
                // Capture all invalid centres BEFORE touching any of them. One 3x3
                // refresh can clear the next centre but leave its far side stale.
                if (scan)
                {
                    for (int id = 0; id < Capacity; id++)
                        if (NeedsRefresh(flags[id], edges[id])) repairs.Add(id);
                }
                else
                {
                    var tiles = GameTileManagerAPI.Instance;
                    foreach (int centre in batch)
                    {
                        int y = tiles.MapColumnLookupTable[centre];
                        if (y >= GameTileManagerAPI.MAX_HEIGHT) continue;
                        Consider(centre);
                        for (int d = 0; d < 8; d++) Consider(centre + offsets[y * 8 + d]);
                    }
                    repairs.Sort();
                }
                refreshing = true;
                int previous = -1;
                foreach (int id in repairs)
                {
                    if (id == previous) continue;
                    previous = id;
                    Refresh(id);
                }
            }
            finally { refreshing = false; batch.Clear(); repairs.Clear(); }
        }

        private static void Consider(int id)
        {
            if ((uint)id < Capacity && NeedsRefresh(flags[id], edges[id])) repairs.Add(id);
        }

        private static void Refresh(int id)
        {
            var tiles = GameTileManagerAPI.Instance;
            int y = tiles.MapColumnLookupTable[id];
            if (y >= GameTileManagerAPI.MAX_HEIGHT) return;
            int x = tiles.GetTileXFromTileIdAndY(id, y);
            if (!tiles.IsTileInsideMapBounds(x, y) || tiles.GetTileId(x, y) != id) return;
            // Each of the nine native calls can append at most one reverse-edge entry.
            if ((uint)*nativeQueueCount > Capacity - 9 ||
                !GamePathingManagerAPI.Instance.RecalculateTileAndNeighbours(x, y))
                throw new InvalidOperationException("Castle edge refresh unavailable.");
        }
    }
}
