using System;
using System.Collections.Generic;
using System.Threading;
using BepInEx.Logging;
using R3;
using SHCDESE.API;
using SHCDESE.API.Components.SaveData;
using SHCDESE.API.LowLevel;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Buildings;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Health
{
    // Process root. No MonoBehaviour, timer, per-frame observer, owner watcher or repeating world scan.
    internal static unsafe partial class HealthRuntime
    {
        internal const string ArchiveId = "APIShared.Health.v1";
        private static readonly object Sync = new object();
        private static Ledger ledger = new Ledger();
        private static readonly List<int> Completed = new List<int>();
        private static IMissionLifecycleCapability missions;
        private static IDisposable buildingCreated;
        private static ManualLogSource logger;
        private static MissionContext mission;
        private static byte[] archiveBytes;
        private static object archiveSource;
        private static int available;
        private static string unavailable = "APIShared health initialization has not completed.";
        private static int reportedFailures;
        internal static bool IsAvailable => Volatile.Read(ref available) != 0;
        internal static string UnavailableReason => IsAvailable ? string.Empty : Volatile.Read(ref unavailable);
        // Once a mission owns original bases, disabling policies must not leave its archive
        // stale. The native observer reads only this cached flag, never the archive itself.
        internal static bool IsObserving => IsAvailable && mission != null &&
            (Volatile.Read(ref ledger).IsTracking || HealthModifiers.HasDemand);

        internal static void Initialize(CrusaderLibraryLoadContext context,string hash,ManualLogSource log)
        {
            if (IsAvailable) return;
            logger=log;
            try
            {
                if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetMissionLifecycle(out missions,out var diagnostic))
                    throw new InvalidOperationException("HP service needs mission lifecycle: " + diagnostic);
                HealthNativeObserver.Install(context,hash,OnTypeInitialized,log);
                if (!ModSaveDataAPI.Instance.RegisterModDataHandler(ArchiveId,Save,BufferArchive,ClearArchive))
                    throw new InvalidOperationException("HP archive identity is already registered.");
                buildingCreated=BuildingR3EventHooks.OnBuildingSpawn.Observable.Subscribe(OnBuildingCreated);
                if (!missions.TryRegisterObserver("health/lifecycle",OnStart,OnEnd,OnInitialization,out diagnostic))
                    throw new InvalidOperationException("HP lifecycle unavailable: " + diagnostic);
                if (!Simulation.SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid,"health/initialize",Tick,out string reason,500))
                    throw new InvalidOperationException(reason);
                Volatile.Write(ref available,1);
                NativeApiLog.Info(log,"Shared HP service ready; initialization-only, native save-preserved simulation ticks; no ongoing HP scans.");
            }
            catch (Exception error)
            {
                Volatile.Write(ref unavailable,error.Message); Report("startup",error);
                // Published native code and any already registered observers remain rooted and dormant.
            }
        }

        private static void OnStart(MissionLifecycleNotification notification)
        {
            if (notification.IsReplay) return;
            lock (Sync)
            {
                Reset(); mission=notification.Context;
                Volatile.Write(ref ledger.Tracking,mission.IsSave && archiveBytes != null &&
                    ReferenceEquals(archiveSource,GameMapArchiveManagerAPI.Instance.GetMapArchive()));
            }
        }
        private static void OnEnd(MissionLifecycleNotification notification) { lock (Sync) Reset(); }
        private static void OnInitialization(MissionLifecycleNotification notification)
        {
            if (notification.Phase == MissionInitializationPhase.BeforeLoad) lock (Sync) Reset();
        }
        private static void Reset()
        {
            SetFireScale(false);
            mission=null; ledger = new Ledger(); Completed.Clear();
        }
        private static void BufferArchive(byte[] bytes,LoadContext context)
        { lock (Sync) { archiveBytes=bytes; archiveSource=GameMapArchiveManagerAPI.Instance.GetMapArchive(); } }
        private static void ClearArchive() { lock (Sync) { archiveBytes=null; archiveSource=null; } }

        private static void Prepare(Ledger state)
        {
            if (state.Prepared || mission == null) return;
            state.Prepared=true; state.FullBasis=!mission.IsSave;
            Volatile.Write(ref state.Tracking,true);
            if (!mission.IsSave) { archiveBytes=null; archiveSource=null; return; }
            byte[] bytes=ReferenceEquals(archiveSource,GameMapArchiveManagerAPI.Instance.GetMapArchive()) ? archiveBytes : null;
            archiveBytes=null; archiveSource=null;
            if (bytes != null)
            {
                try
                {
                    HealthSaveState saved=HealthSaveState.Decode(bytes);
                    state.FullBasis=saved.FullBasis; state.LegacyLords=saved.LegacyLords;
                    foreach (var record in saved.Records)
                    { state.Records.Add(record.Key,record); state.Generation=Math.Max(state.Generation,record.Generation); }
                }
                catch (Exception error)
                { state.Malformed=true; state.FullBasis=false; state.LegacyLords=false; state.Records.Clear(); Report("archive",error); }
                return;
            }
            // Only explicit original maxima are accepted from older consumer archives.
            foreach (var provider in HealthModifiers.LegacyProviders)
            {
                HealthLegacyBasis[] values;
                try { values=provider.Read(); }
                catch (Exception error) { Report("migration " + provider.Owner + "/" + provider.Id,error); continue; }
                if (values == null) continue;
                state.LegacyLords=true;
                foreach (var value in values)
                {
                    if (value.Maximum == 0 || !UnitAccess.TryGetById(value.UnitId,out GameUnit* unit,out _) ||
                        unit->r_GlobalId != value.GlobalId || value.GlobalId == 0 || unit->r_UnitChimp != eChimps.CHIMP_TYPE_LORD) continue;
                    var record=NewRecord(state,HealthObjectKind.Unit,value.UnitId,value.GlobalId,(int)unit->r_UnitChimp,value.Maximum);
                    state.Records[record.Key]=record;
                }
            }
            if (!state.LegacyLords) NativeApiLog.Info(logger,"Shared HP inactive for this legacy save: no original HP archive; new categories require a new game.");
        }

        private static void ScanOnce(Ledger state)
        {
            if (state.Scanned) return; state.Scanned=true;
            var units=GameUnitManagerAPI.Instance.GetUnitsAsSpan();
            for (int spanIndex=0;spanIndex<units.Length;spanIndex++)
            {
                ref GameUnit unit=ref units[spanIndex];
                if ((unit.r_AliveState == AliveState.IsAlive || unit.r_AliveState == AliveState.NeedsInit) && unit.r_GlobalId != 0)
                    Queue(state.Units,spanIndex+1,unit.r_GlobalId,(int)unit.r_UnitChimp,HealthInitializationReason.MissionStart,0);
            }
            var buildings=GameBuildingManagerAPI.Instance.GetBuildingsAsSpan();
            for (int spanIndex=0;spanIndex<buildings.Length;spanIndex++)
            {
                ref GameBuilding building=ref buildings[spanIndex];
                if ((building.r_AliveState == AliveState.IsAlive || building.r_AliveState == AliveState.NeedsInit) && building.r_GlobalId != 0)
                    Queue(state.Buildings,spanIndex+1,building.r_GlobalId,(int)building.r_BuildingType,HealthInitializationReason.MissionStart,0);
            }
        }
        private static void OnTypeInitialized(int id)
        {
            lock (Sync)
            {
                if (!IsObserving || !UnitAccess.TryGetById(id,out GameUnit* unit,out _) || unit->r_GlobalId == 0) return;
                // Import saved generations before assigning a fresh one. Otherwise an early
                // same-type initialization could collide with a still-buffered saved record.
                Ledger state = Volatile.Read(ref ledger);
                Prepare(state); if (state.Malformed) return;
                long key=HealthRecord.KeyFor(HealthObjectKind.Unit,id);
                state.Records.Remove(key); state.Applied.Remove(key);
                Queue(state.Units,id,unit->r_GlobalId,(int)unit->r_UnitChimp,HealthInitializationReason.TypeInitialized,NextGeneration(state));
            }
        }
        private static void OnBuildingCreated(BuildingSpawnEventArgs args)
        {
            if (args.Phase != EventHookPhase.Post || args.ReturnValue <= 0 || args.ReturnValue > int.MaxValue || !IsObserving) return;
            lock (Sync)
            {
                int id=(int)args.ReturnValue;
                if (!TryBuilding(id,out GameBuilding* building) || building->r_GlobalId == 0) return;
                Ledger state = Volatile.Read(ref ledger);
                Prepare(state); if (state.Malformed) return;
                long key=HealthRecord.KeyFor(HealthObjectKind.Building,id); state.Records.Remove(key); state.Applied.Remove(key);
                Queue(state.Buildings,id,building->r_GlobalId,(int)building->r_BuildingType,HealthInitializationReason.Created,NextGeneration(state));
            }
        }
        private static void Queue(Dictionary<int,Pending> queue,int id,uint global,int type,HealthInitializationReason reason,uint serial)
        {
            // A more precise native-initialization trigger must survive the once-only initial scan.
            if (serial == 0 && queue.ContainsKey(id)) return;
            queue[id]=new Pending { Id=id,Global=global,Type=type,Reason=reason,Generation=serial };
        }
        private static uint NextGeneration(Ledger state)
        {
            if (state.Generation == uint.MaxValue) throw new InvalidOperationException("HP initialization generation exhausted.");
            return ++state.Generation;
        }
        private static HealthRecord NewRecord(Ledger state,HealthObjectKind kind,int id,uint global,int type,uint basis) =>
            new HealthRecord { Kind=kind,Id=id,GlobalId=global,Type=type,Basis=basis,AppliedMaximum=basis,Generation=NextGeneration(state) };

        static partial void DemandEffects(ref bool demand);
        static partial void EffectsReady();
        static partial void SetFireScale(bool enabled);
        static partial void TrackInitialized(HealthRecord record);
        private static void Tick(int tick)
        {
            if (!IsAvailable || mission == null) return;
            bool applyPolicies=HealthModifiers.HasDemand;
            bool demand = false;
            DemandEffects(ref demand);
            if (!Volatile.Read(ref ledger).IsTracking && !applyPolicies && !demand) return;
            lock (Sync)
            {
                if (mission == null) return;
                Ledger state = Volatile.Read(ref ledger);
                Prepare(state); if (state.Malformed) return; ScanOnce(state);
                SetFireScale(true);
                // One demand sample selects both paths. Provenance-only processing cannot
                // turn into an HP write if a handle changes while work is being completed.
                Process(state.Units,state,ProcessUnit,applyPolicies);
                Process(state.Buildings,state,ProcessBuilding,applyPolicies);
            }
            EffectsReady();
        }
        private static void Process(Dictionary<int,Pending> queue,Ledger state,Func<Ledger,Pending,bool,bool> apply,bool applyPolicies)
        {
            Completed.Clear();
            foreach (var item in queue)
            {
                try
                {
                    if (!apply(state,item.Value,applyPolicies)) continue;
                    Completed.Add(item.Key);
                    var kind = ReferenceEquals(queue,state.Units) ? HealthObjectKind.Unit : HealthObjectKind.Building;
                    long key = HealthRecord.KeyFor(kind,item.Key);
                    if (state.IsApplied(key,item.Value.Global) && state.Records.TryGetValue(key,out var record))
                        TrackInitialized(record);
                }
                catch (Exception error) { Completed.Add(item.Key); Report("object initialization",error); }
            }
            foreach (int id in Completed) queue.Remove(id);
        }

        private static HealthRecord Capture(Ledger state,HealthObjectKind kind,Pending pending,uint actualMaximum)
        {
            long key=HealthRecord.KeyFor(kind,pending.Id);
            if (state.Records.TryGetValue(key,out var record) && record.GlobalId == pending.Global && record.Type == pending.Type &&
                (pending.Generation == 0 || record.Generation == pending.Generation))
                return record;
            // A valid legacy archive does not prove a basis for every existing Lord.
            // Only a positively observed new initialization may supply a fresh missing basis.
            if (!state.FullBasis && !(state.LegacyLords && pending.Generation != 0 && kind == HealthObjectKind.Unit &&
                (eChimps)pending.Type == eChimps.CHIMP_TYPE_LORD)) return null;
            if (actualMaximum == 0) return null;
            record=NewRecord(state,kind,pending.Id,pending.Global,pending.Type,actualMaximum);
            if (pending.Generation != 0) record.Generation=pending.Generation;
            if (kind == HealthObjectKind.Unit && (eChimps)pending.Type == eChimps.CHIMP_TYPE_SIEGE_TOWER)
            {
                // Capture even when saving before the first tick: a later type-table change
                // must not replace the second original basis after loading this generation.
                int proxy=GameBuildingManagerAPI.Instance.GetDefaultHealth(eStructs.STRUCT_SIEGE_TOWER);
                if (proxy <= 0 || proxy > short.MaxValue) throw new InvalidOperationException("Unsafe prospective siege-tower building basis.");
                record.ProxyBasis=(uint)proxy;
            }
            state.Records[key]=record; return record;
        }
        private static HealthModifierContext Context(HealthRecord record,int player,HealthInitializationReason reason) =>
            new HealthModifierContext(record.Kind,record.Id,record.GlobalId,player,
                player >= 1 && player <= GamePlayerManagerAPI.MAX_PLAYERS && GamePlayerManagerAPI.Instance.IsAIPlayer(player),
                record.Kind == HealthObjectKind.Unit ? (eChimps)record.Type : default(eChimps),
                record.Kind == HealthObjectKind.Building ? (eStructs)record.Type : default(eStructs),record.Basis,
                mission.IsSave && reason == HealthInitializationReason.MissionStart ? HealthInitializationReason.SaveLoaded : reason);
        private static bool ProcessUnit(Ledger state,Pending pending,bool applyPolicies)
        {
            long key=HealthRecord.KeyFor(HealthObjectKind.Unit,pending.Id);
            if (!UnitAccess.TryGetById(pending.Id,out GameUnit* unit,out _) || unit->r_GlobalId != pending.Global || (int)unit->r_UnitChimp != pending.Type) return true;
            if (unit->r_AliveState == AliveState.NeedsInit) return false;
            if (!UnitAccess.IsReallyAlive(unit) || unit->r_CurrentHealth == 0 || unit->r_MaxHealth == 0 || state.IsApplied(key,pending.Global)) return true;
            HealthRecord record=Capture(state,HealthObjectKind.Unit,pending,unit->r_MaxHealth); if (record == null) return true;
            if (!applyPolicies)
            {
                record.AppliedMaximum=unit->r_MaxHealth; record.ProxyMaximum=0;
                state.Applied[key]=pending.Global; return true;
            }
            uint maximum=HealthModifiers.Evaluate(Context(record,unit->r_ControllableForPlayerId,pending.Reason),HealthArithmetic.UnitMaximum,out bool contributed);
            if (!contributed)
            {
                // A neutral/excluded subject is captured for save-load compatibility, never rewritten.
                // A saved proxy target belongs to a previously applied policy. None must
                // not let that target rewrite a later deployed proxy independently.
                record.AppliedMaximum=unit->r_MaxHealth; record.ProxyMaximum=0;
                state.Applied[key]=pending.Global; return true;
            }
            if (unit->r_UnitChimp == eChimps.CHIMP_TYPE_SIEGE_TOWER)
            {
                if (record.ProxyBasis == 0)
                {
                    int basis=GameBuildingManagerAPI.Instance.GetDefaultHealth(eStructs.STRUCT_SIEGE_TOWER);
                    if (basis <= 0 || basis > short.MaxValue) throw new InvalidOperationException("Unsafe prospective siege-tower building basis.");
                    record.ProxyBasis=(uint)basis;
                }
                maximum=HealthArithmetic.SiegeTowerMaximum(maximum,record.Basis,record.ProxyBasis,
                    BuildingLimit(eStructs.STRUCT_SIEGE_TOWER),out uint proxy);
                record.ProxyMaximum=proxy;
            }
            uint current=HealthArithmetic.ScaleCurrent(unit->r_CurrentHealth,unit->r_MaxHealth,maximum);
            ushort percent=HealthArithmetic.Percentage(current,maximum);
            unit->r_MaxHealth=maximum; unit->r_CurrentHealth=current;
            unit->r_CurrentHealthPercentage=percent; unit->r_HealthBarBlocks=(uint)(percent/10);
            record.PolicyApplied=true; record.AppliedMaximum=maximum; state.Applied[key]=pending.Global; return true;
        }
        // 15FB21 writes only the forward slot. 15FB40/15FB49 set both reverse fields.
        // Some producers also supply the building global ID. Reject a conflicting one.
        private static bool TowerLinksMatch(GameUnit* unit, int unitId, GameBuilding* proxy, int buildingId) =>
            unitId > 0 && buildingId > 0 && unit->r_GlobalId != 0 && proxy->r_GlobalId != 0 &&
            unit->r_UnitChimp == eChimps.CHIMP_TYPE_SIEGE_TOWER && proxy->r_BuildingType == eStructs.STRUCT_SIEGE_TOWER &&
            proxy->N00001757 == unitId && proxy->N000017CB == unit->r_GlobalId &&
            unit->r_LinkedProductionBuildingId == buildingId &&
            (unit->r_LinkedProductionBuildingGlobalId == 0 || unit->r_LinkedProductionBuildingGlobalId == proxy->r_GlobalId);

        private static bool ProcessBuilding(Ledger state,Pending pending,bool applyPolicies)
        {
            long key=HealthRecord.KeyFor(HealthObjectKind.Building,pending.Id);
            if (!TryBuilding(pending.Id,out GameBuilding* building) || building->r_GlobalId != pending.Global || (int)building->r_BuildingType != pending.Type) return true;
            if (building->r_AliveState == AliveState.NeedsInit) return false;
            if (building->r_AliveState != AliveState.IsAlive || building->r_CurrentHealth <= 0 || building->r_MaxHealth == 0 || state.IsApplied(key,pending.Global)) return true;
            if (building->r_BuildingType == eStructs.STRUCT_SIEGE_TOWER)
            {
                // The building can be observed before the deployer sets its reverse link.
                int unitId=building->N00001757;
                if (unitId == 0) return false;
                if (!UnitAccess.TryGetById(unitId,out GameUnit* tower,out _) || tower->r_GlobalId != building->N000017CB ||
                    tower->r_UnitChimp != eChimps.CHIMP_TYPE_SIEGE_TOWER) return true;
                if (!TowerLinksMatch(tower,unitId,building,pending.Id)) return false;
                long unitKey=HealthRecord.KeyFor(HealthObjectKind.Unit,unitId);
                if (!state.Records.TryGetValue(unitKey,out var paired) || paired.GlobalId != tower->r_GlobalId || !state.IsApplied(unitKey,tower->r_GlobalId))
                    return state.Units.ContainsKey(unitId) ? false : true;
                // Keep waiting for the unit's completed generation above, even when dormant.
                // Otherwise activation before NeedsInit finishes could strand this proxy.
                TrackInitialized(paired);
                if (!applyPolicies) { state.Applied[key]=pending.Global; return true; }
                if (paired.ProxyMaximum == 0) return true;
                uint value=HealthArithmetic.ScaleCurrent((uint)building->r_CurrentHealth,building->r_MaxHealth,paired.ProxyMaximum);
                building->r_MaxHealth=(ushort)paired.ProxyMaximum; building->r_CurrentHealth=(short)value; state.Applied[key]=pending.Global; return true;
            }
            HealthRecord record=Capture(state,HealthObjectKind.Building,pending,building->r_MaxHealth); if (record == null) return true;
            if (!applyPolicies)
            { record.AppliedMaximum=building->r_MaxHealth; state.Applied[key]=pending.Global; return true; }
            uint maximum=HealthModifiers.Evaluate(Context(record,building->r_PlayerIdOwner,pending.Reason),BuildingLimit(building->r_BuildingType),out bool contributed);
            if (!contributed) { record.AppliedMaximum=building->r_MaxHealth; state.Applied[key]=pending.Global; return true; }
            uint current=HealthArithmetic.ScaleCurrent((uint)building->r_CurrentHealth,building->r_MaxHealth,maximum);
            building->r_MaxHealth=(ushort)maximum; building->r_CurrentHealth=(short)current;
            record.PolicyApplied=true; record.AppliedMaximum=maximum; state.Applied[key]=pending.Global; return true;
        }
        private static uint BuildingLimit(eStructs type)
        {
            if (!global::APIShared.Buildings.ConstructionCosts.TryGetCurrent(global::APIShared.Buildings.ConstructionCostTarget.FromStructure(type), out var cost, out string reason))
                throw new InvalidOperationException("Building HP cost safety unavailable: " + reason);
            return HealthArithmetic.BuildingLimit(cost.Wood, cost.Stone);
        }
        private static bool TryBuilding(int id,out GameBuilding* building)
        {
            building=null; var manager=GameBuildingManagerAPI.Instance;
            return id > 0 && id <= manager.GetBuildingsAsSpan().Length && BuildingAccess.TryGetById(manager, id,out building, out _) && building != null;
        }

        static partial void DeliverPairedHealth(ref bool paired, ref byte[] data);
        private static byte[] Save(SaveContext context)
        {
            if (!IsAvailable || !context.IsSaveFile || context.IsMapEditorSave) return null;
            bool paired = false;
            byte[] data = null;
            DeliverPairedHealth(ref paired, ref data);
            return paired ? data : CaptureHealth();
        }

        private static byte[] CaptureHealth()
        {
            lock (Sync)
            {
                if (!IsObserving) return null;
                Ledger state = Volatile.Read(ref ledger);
                Prepare(state); if (state.Malformed) return null; ScanOnce(state);
                // An early dormant resave must commit completed fresh generations too.
                // Never use the applying wrappers from the save callback.
                if (!HealthModifiers.HasDemand)
                { Process(state.Units,state,ProcessUnit,false); Process(state.Buildings,state,ProcessBuilding,false); }
                // Saving captures pending completed bases but NEVER mutates native HP.
                foreach (var item in state.Units)
                    if (UnitAccess.TryGetById(item.Key,out GameUnit* unit,out _) && unit->r_GlobalId == item.Value.Global &&
                        (int)unit->r_UnitChimp == item.Value.Type && unit->r_CurrentHealth > 0 &&
                        (UnitAccess.IsReallyAlive(unit) || unit->r_AliveState == AliveState.NeedsInit))
                        Capture(state,HealthObjectKind.Unit,item.Value,unit->r_MaxHealth);
                foreach (var item in state.Buildings)
                    if (TryBuilding(item.Key,out GameBuilding* building) && building->r_GlobalId == item.Value.Global &&
                        (int)building->r_BuildingType == item.Value.Type && building->r_CurrentHealth > 0 && building->r_BuildingType != eStructs.STRUCT_SIEGE_TOWER)
                        Capture(state,HealthObjectKind.Building,item.Value,building->r_MaxHealth);
                var result=new HealthSaveState { FullBasis=state.FullBasis,LegacyLords=state.LegacyLords };
                foreach (var record in state.Records.Values)
                {
                    bool valid=record.Kind == HealthObjectKind.Unit ?
                        UnitAccess.TryGetById(record.Id,out GameUnit* unit,out _) && unit->r_GlobalId == record.GlobalId && (int)unit->r_UnitChimp == record.Type && unit->r_CurrentHealth > 0 :
                        TryBuilding(record.Id,out GameBuilding* building) && building->r_GlobalId == record.GlobalId && (int)building->r_BuildingType == record.Type && building->r_CurrentHealth > 0;
                    if (valid) result.Records.Add(record);
                }
                result.Records.Sort((a,b) => a.Key.CompareTo(b.Key)); return result.Encode();
            }
        }
        internal static void Report(string where,Exception error)
        {
            // Failure-only logarithmic throttle, shared across rare service errors.
            int count=Interlocked.Increment(ref reportedFailures);
            if ((count & (count-1)) == 0) NativeApiLog.Error(logger,"Shared HP " + where + ": " + error);
        }
        private struct Pending
        {
            internal int Id,Type;
            internal uint Global,Generation;
            internal HealthInitializationReason Reason;
        }

        private sealed class Ledger
        {
            internal readonly Dictionary<long,HealthRecord> Records = new Dictionary<long,HealthRecord>();
            internal readonly Dictionary<int,Pending> Units = new Dictionary<int,Pending>();
            internal readonly Dictionary<int,Pending> Buildings = new Dictionary<int,Pending>();
            internal readonly Dictionary<long,uint> Applied = new Dictionary<long,uint>();
            internal bool Prepared, Scanned, FullBasis, LegacyLords, Malformed, Tracking;
            internal uint Generation;
            internal bool IsTracking => Volatile.Read(ref Tracking);
            internal bool IsApplied(long key,uint globalId) => Applied.TryGetValue(key,out uint applied) && applied == globalId;
        }
    }
}
