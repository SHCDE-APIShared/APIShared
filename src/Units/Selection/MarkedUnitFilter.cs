using SHCDESE.API;
using SHCDESE.Interop;
using System;
using System.Threading;

namespace APIShared
{
    /// <summary>Identity and group of a local mark as seen by a UI. Contains no native pointer.</summary>
    public readonly struct MarkedUnitReference
    {
        internal readonly int Id;
        internal readonly int Owner;
        internal readonly eChimps Type;
        private readonly uint globalId, created;

        /// <summary>Copy from the live unit at one-based game ID unitId while building the display.</summary>
        public MarkedUnitReference(int unitId, in GameUnit unit)
        {
            Id = unitId;
            Owner = unit.r_ControllableForPlayerId;
            Type = unit.r_UnitChimp;
            globalId = unit.r_GlobalId;
            created = unit.r_CreationTickStamp;
        }

        internal bool Matches(in GameUnit unit) =>
            unit.r_UnitHover != 0 && UnitAccess.IsReallyAlive(in unit) &&
            globalId == unit.r_GlobalId && created == unit.r_CreationTickStamp &&
            Owner == unit.r_ControllableForPlayerId && Type == unit.r_UnitChimp;
    }

    public static partial class MarkedUnitSelectionAPI
    {
        /// <summary>Remove the matching owner/type group, or its complement when keepGroup is true,
        /// from the displayed subset of a captured selection. Only local hover marks are affected.</summary>
        /// <remarks>Call on the Unity main thread in a ready mission, outside engine callbacks.
        /// Pass the last rendered snapshot and its visible members across all pages in ascending
        /// one-based ID order. The caller owns perspective and UI eligibility. No references are retained.
        /// Busy engine, stale world, changed membership or identity, invalid group and no change return
        /// false without scheduling a retry. Success publishes the remaining marks after releasing locks.
        /// This does not issue orders or alter synchronized selection.</remarks>
        public static unsafe bool TryFilterMarkedGroup(MarkedUnitSelectionSnapshot expected,
            MarkedUnitReference[] displayed, int owner, eChimps type, bool keepGroup)
        {
            if (!installed || !Internal.UnityMainThreadDispatch.IsMainThread || expected?.World == null ||
                displayed == null || displayed.Length == 0 || displayed.Length > expected.Count) return false;
            // The caller owns the array. Use the same private copy for validation and mutation.
            displayed = (MarkedUnitReference[])displayed.Clone();
            object engine = Internal.EngineMonitor.Current;
            if (engine == null || Monitor.IsEntered(engine) || !Monitor.TryEnter(engine, 8)) return false;
            MarkedUnitSelectionSnapshot publication;
            bool applied;
            try
            {
                lock (Sync)
                {
                    if (!ReferenceEquals(snapshot, expected) || pendingInput || !IsCurrent(expected)) return false;
                    var api = GameUnitManagerAPI.Instance;
                    if (api == null) return false;
                    GameUnitManager* manager = api.GetUnitManager().Pointer;
                    if (manager == null) return false;
                    Span<GameUnit> units = api.GetUnitsAsSpan();
                    // A gesture outside our input candidates can replace marks without changing the count.
                    int seen = 0;
                    for (int i = 0; i < units.Length; i++)
                    {
                        if (units[i].r_UnitHover == 0) continue;
                        if (seen >= expected.Count || expected[seen] != i + 1) { seen = -1; break; }
                        seen++;
                    }
                    if (!IsCurrent(expected)) return false;
                    applied = seen == expected.Count;
                    if (!applied) FullScan();
                    else
                    {
                        if (!FilterLocalMarks(units, displayed, owner, type, keepGroup, ref manager->r_HoveredChimpsCount))
                            return false;
                        foreach (var member in displayed)
                            if (units[member.Id - 1].r_UnitHover == 0) selected.Remove(member.Id);
                        lastNativeCount = unchecked((int)manager->r_HoveredChimpsCount);
                    }
                    selectionRevision++;
                    publication = PublishIfChanged();
                }
            }
            finally { Monitor.Exit(engine); }
            if (publication != null && ReferenceEquals(Volatile.Read(ref snapshot), publication)) Notify(publication);
            return applied;
        }

        private static bool IsCurrent(MarkedUnitSelectionSnapshot expected)
        {
            var clock = MissionLifecycleService.NativeClock;
            return clock != null && ReferenceEquals(clock.World, expected.World) &&
                ReferenceEquals(clock.Context, MissionLifecycleService.ActiveContext) &&
                clock.World.Mission == expected.SessionId;
        }

        internal static bool FilterLocalMarks(Span<GameUnit> units, MarkedUnitReference[] displayed,
            int owner, eChimps type, bool keepGroup, ref uint counter)
        {
            int previous = 0, matches = 0;
            foreach (var member in displayed)
            {
                if (member.Id <= previous || member.Id > units.Length ||
                    !member.Matches(in units[member.Id - 1])) return false;
                previous = member.Id;
                if (member.Owner == owner && member.Type == type) matches++;
            }
            if (matches == 0 || (keepGroup && matches == displayed.Length)) return false;

            // Vanilla 0x186C20: clear the local WORD and decrement the transient DWORD once.
            // Idle input may have zeroed it. Never rebuild it from the number of visible marks.
            foreach (var member in displayed)
            {
                if ((member.Owner == owner && member.Type == type) == keepGroup) continue;
                units[member.Id - 1].r_UnitHover = 0;
                counter = unchecked(counter - 1);
            }
            return true;
        }
    }
}
