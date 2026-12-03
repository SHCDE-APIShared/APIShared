using System.Collections.Generic;
using System.Threading;
using APIShared.WorldMutations;
using SHCDESE.Interop;

namespace APIShared.Economy
{
    internal static unsafe partial class WeaponProductionRuntime
    {
        private static readonly CargoRemovalObserver cargoRemovalObserver = new CargoRemovalObserver();
        private static bool cargoRemovalRegistered;
        private static bool CargoRemovalAvailable => cargoRemovalRegistered &&
            (WorldMutationEvents.AvailableSources & WorldMutationSource.BuildingRemoval) != 0;

        private static bool TryPrepareCargoRemoval(out string reason)
        {
            if ((WorldMutationEvents.AvailableSources & WorldMutationSource.BuildingRemoval) == 0)
            { reason = "The terminal workshop removal source is unavailable."; return false; }
            if (!cargoRemovalRegistered)
                cargoRemovalRegistered = WorldMutationEvents.TryRegister(APISharedPlugin.PluginGuid,
                    "weapon-workshop/issued-cargo-removal", cargoRemovalObserver, out reason,
                    sources: WorldMutationSource.BuildingRemoval,
                    enabled: () => Volatile.Read(ref active).HasDeliveryAfterWorkshopRemoval);
            else reason = string.Empty;
            return cargoRemovalRegistered;
        }

        // Uses the existing worker owner's first completed native world. Raw
        // restore may stage cargo provenance but cannot bind or use it.
        private static bool IsCargoWorldCurrent()
        {
            if (engine == null || !Monitor.IsEntered(engine) || !CargoRemovalAvailable ||
                !Volatile.Read(ref active).HasDeliveryAfterWorkshopRemoval) return false;
            var clock = MissionLifecycleService.NativeClock;
            return workerObservationWorld.IsCurrent(clock, WorkerProductionWorldSafety.IsAdmitted,
                WorkerProductionWorldSafety.IsFaulted) && !clock.Context.Mode.IsRealMultiplayer;
        }

        internal static bool TryPinCargoOwner(int unitId, uint unitGid, int homeId, uint homeGid,
            WeaponProductionOption option, out WeaponProductionCargoOwner owner)
        {
            owner = default;
            if (!IsCargoWorldCurrent() || option?.Definition.DeliverAfterWorkshopRemoval != true) return false;
            var batch = FindBatch(homeId, homeGid, unitId, unitGid);
            if (batch?.Phase != BatchPhase.Cargo || !ReferenceEquals(batch.Option, option)) return false;
            owner = batch.CargoOwner;
            return !owner.IsQuarantined;
        }

        // A new workshop latch must not overwrite a live issued row or its native
        // stored-output guard. Raw zero permits the normal next trip to take over.
        private static bool HasUnresolvedIssuedCargo(int unitId, uint unitGid)
        {
            if (!Volatile.Read(ref active).HasDeliveryAfterWorkshopRemoval || !workers.TryGetValue(unitId, out var batch) ||
                batch.UnitGlobalId != unitGid || batch.Phase != BatchPhase.Cargo || !batch.CargoOwner.IsKnown)
                return false;
            return !UnitAccess.TryGetById(unitId, out var worker, out _) || worker->r_GlobalId != unitGid ||
                *(short*)((byte*)worker + NativeStorageDeliveryEngine.CargoOffset) != 0;
        }

        private static bool TryReadOriginalHome(int homeId, uint homeGid, out bool originalExists)
        {
            originalExists = false;
            if (!BuildingAccess.TryGetById(homeId, out GameBuilding* home, out _)) return false;
            originalExists = home->r_GlobalId == homeGid;
            return true;
        }

        // The only caller is the post-output native Armorer footer. Yield marks
        // the managed row before the carried amount is written, so this proof is
        // deliberately unavailable to a save or tick that happens to see zero.
        internal static void RetireEmptyIssuedArmorer(int unitId, uint unitGid)
        {
            if (unitId < 1 || unitId > MaxUnitId || unitGid == 0 || !IsCargoWorldCurrent() ||
                !workers.TryGetValue(unitId, out var batch) || batch.UnitId != unitId || batch.UnitGlobalId != unitGid ||
                batch.Phase != BatchPhase.Cargo || !batch.CargoOwner.IsKnown ||
                batch.Option?.BuildingType != eStructs.STRUCT_ARMOURERS_WORKSHOP ||
                !batch.Option.Definition.DeliverAfterWorkshopRemoval ||
                !UnitAccess.TryGetById(unitId, out var worker, out _) || worker->r_GlobalId != unitGid ||
                !UnitAccess.IsReallyAlive(worker) || worker->r_UnitChimp != eChimps.CHIMP_TYPE_ARMOURER ||
                *(short*)((byte*)worker + NativeStorageDeliveryEngine.CargoOffset) != 0)
                return;
            CompleteBatch(batch.BuildingId, batch.BuildingGlobalId, unitId, unitGid);
        }

        internal static bool CanDeliverDetachedCargo(int unitId, uint unitGid, int homeId, uint homeGid,
            GameUnit* worker, WeaponProductionOption option, WeaponProductionCargoOwner expected)
        {
            return worker != null && TryPinCargoOwner(unitId, unitGid, homeId, homeGid, option, out var current) &&
                current.Encoded == expected.Encoded && worker->r_GlobalId == unitGid &&
                current.MatchesDetachedCarrier(worker->r_ControllableForPlayerId, worker->r_LinkedProductionBuildingId,
                    worker->r_LinkedProductionBuildingGlobalId, homeId, homeGid) &&
                TryReadOriginalHome(homeId, homeGid, out bool originalExists) && !originalExists;
        }

        // The native completion adapter is gated by current-home demand. Close
        // the detached row here after the last successful atomic debit and before
        // allowing the already-qualified native empty-cargo footer to run.
        internal static void FinishDetachedArrival(int unitId, uint unitGid, int homeId, uint homeGid,
            GameUnit* worker, WeaponProductionOption option, WeaponProductionCargoOwner owner)
        {
            if (*(short*)((byte*)worker + NativeStorageDeliveryEngine.CargoOffset) != 0) return;
            if (!CanDeliverDetachedCargo(unitId, unitGid, homeId, homeGid, worker, option, owner))
                throw new System.InvalidOperationException("The completed detached cargo row no longer matches the world.");
            CompleteBatch(homeId, homeGid, unitId, unitGid);
        }

        private sealed class CargoRemovalObserver : IWorldMutationObserver, IWorldMutationInvocation
        {
            // The receipt implementation has no per-invocation scratch state.
            // Terminal evidence is copied once, held until the successful outer
            // edge and applied only to the still-current batch registry.
            private readonly object pendingGate = new object();
            private readonly Dictionary<long, List<WorldMutationRemovedActor>> pending =
                new Dictionary<long, List<WorldMutationRemovedActor>>();
            private int inFlight;
            internal bool HasPending
            {
                get { lock (pendingGate) return inFlight != 0 || pending.Count != 0; }
            }
            internal void Clear() { lock (pendingGate) pending.Clear(); }

            public IWorldMutationInvocation TryBegin(WorldMutationContext context)
            {
                if (!IsCargoWorldCurrent()) return null;
                foreach (var batch in workers.Values)
                    if (batch.BuildingId == context.ObjectId && batch.Phase == BatchPhase.Cargo &&
                        batch.CargoOwner.IsKnown && !batch.CargoOwner.HomeRemoved)
                    {
                        lock (pendingGate) inFlight++;
                        return this;
                    }
                return null;
            }

            public void Complete(WorldMutationCompletion completion)
            {
                try
                {
                    if (!IsCargoWorldCurrent() || !completion.OriginalReturned ||
                        !completion.TryGetRemovedActor(out var removed) ||
                        removed.NativeType != (int)eStructs.STRUCT_ARMOURERS_WORKSHOP ||
                        !WorldMutationEvents.TryGetCurrentWorld(out long session, out long generation) ||
                        session != completion.Context.SessionId || generation != completion.Context.WorldGeneration) return;
                    lock (pendingGate)
                    {
                        long batchId = completion.Context.BatchId;
                        if (!pending.TryGetValue(batchId, out var actors))
                            pending.Add(batchId, actors = new List<WorldMutationRemovedActor>());
                        actors.Add(removed);
                    }
                }
                finally { lock (pendingGate) inFlight--; }
            }

            public void OnBatchCompleted(WorldMutationBatchCompletion completion)
            {
                List<WorldMutationRemovedActor> actors;
                lock (pendingGate)
                {
                    if (!pending.TryGetValue(completion.BatchId, out actors)) return;
                    pending.Remove(completion.BatchId);
                }
                if (!IsCargoWorldCurrent() || !completion.IsCurrentWorld ||
                    !completion.ReturnedNormally || completion.ContainsOriginalFailure ||
                    !WorldMutationEvents.TryGetCurrentWorld(out long session, out long generation) ||
                    session != completion.SessionId || generation != completion.WorldGeneration) return;
                foreach (var removed in actors)
                    foreach (var batch in workers.Values)
                        if (batch.Phase == BatchPhase.Cargo && batch.CargoOwner.IsKnown && !batch.CargoOwner.HomeRemoved)
                            batch.CargoOwner = batch.CargoOwner.ConfirmRemoval(batch.BuildingId,
                                batch.BuildingGlobalId, batch.Option.BuildingType, removed);
            }
        }
    }
}
