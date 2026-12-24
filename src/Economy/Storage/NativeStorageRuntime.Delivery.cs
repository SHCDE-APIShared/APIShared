using System;
using System.Threading;
using APIShared.Goods;
using APIShared.Multiplayer;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        private static readonly StockpileCapacityPublication.Reserve reserveDeliveryCapacity =
            NativeStorageNativeRuntime.TryReserveCapacityPublication;

        // Only the stored-output arrival path can obtain this permission. It does not
        // change the simulation mutation scope seen by wallets or other storage callers.
        internal readonly struct WorkshopDeliveryAuthority
        {
            private readonly object engine, world;
            private readonly NativeStorageDeliveryActor owner;

            internal WorkshopDeliveryAuthority(object engine, object world, NativeStorageDeliveryActor owner)
            { this.engine = engine; this.world = world; this.owner = owner; }

            internal bool IsBound => engine != null;

            internal bool IsCurrent(object expectedEngine, object expectedWorld, NativeStorageDeliveryActor actor)
            {
                if (engine == null || world == null || !ReferenceEquals(engine, expectedEngine) ||
                    !ReferenceEquals(world, expectedWorld) || !Monitor.IsEntered(engine) ||
                    owner.Worker != actor.Worker || owner.Home != actor.Home || owner.WorkerId != actor.WorkerId ||
                    owner.HomeId != actor.HomeId || owner.WorkerGlobalId != actor.WorkerGlobalId ||
                    owner.HomeGlobalId != actor.HomeGlobalId) return false;
                var clock = MissionLifecycleService.NativeClock;
                return clock?.Context.Mode.IsRealMultiplayer == true && ReferenceEquals(world, clock.World) &&
                    ReferenceEquals(world, MissionLifecycleService.NativeWorld) && IsWorkshopSimulationAdmitted();
            }
        }

        private static bool IsWorkshopSimulationAdmitted() =>
            SimulationAgreement.IsResyncCohortAdmitted && WorkerProductionWorldSafety.IsAdmitted &&
            !WorkerProductionWorldSafety.IsFaulted && !MultiplayerResyncEvents.IsInProgress &&
            MultiplayerResyncNativeRuntime.IsDataAvailable && MultiplayerResyncNativeRuntime.NativeRepairState == 0;

        internal static bool IsRegistrationReady(NativeStoredGood good)
        {
            var runtime = Instance;
            if (good == null || !runtime.ready) return false;
            // Catalogue preparation can read while Unity publishes another startup good.
            // Never race Dictionary resize or acquire the engine lock under RegistrationGate.
            NativeStoredGood[] snapshot = Volatile.Read(ref runtime.registeredHandles);
            for (int i = 0; i < snapshot.Length; i++)
                if (ReferenceEquals(snapshot[i], good)) return true;
            return false;
        }

        internal static bool TryPrepareRegisteredDelivery(NativeStoredGood good, out string reason)
        {
            if (!IsRegistrationReady(good)) { reason = "The registered custom output is unavailable."; return false; }
            try
            {
                // A requested startup recipe is actual demand. Prime reflection/layout and
                // the scratch-only publication aperture here, before the first native arrival.
                NativeStorageDeliveryEngine.WarmCommitPath();
                reason = string.Empty; return true;
            }
            catch (Exception error) { reason = "Custom output delivery preparation failed: " + error.Message; return false; }
        }

        // Called only by the existing qualified weapon producer owner. There is no public cargo
        // callback or external replay token; its branch decides the accepted/refused continuation.
        internal bool TryDeliver(NativeStoredGood good, int workerId, uint workerGid, int homeId, uint homeGid,
            int destinationId, uint destinationGid, GameUnit* expectedWorker, out string reason)
        {
            if (!TryOpenWorkshopDelivery(good, workerId, workerGid, homeId, homeGid, expectedWorker,
                out object world, out NativeStorageDeliveryActor actor, out var authority, out bool multiplayer, out reason)) return false;
            if (!Reconcile(allowStockpileWrites: !multiplayer, out reason)) return false;
            if (!NativeStorageNativeRuntime.TryRead(destinationId, out NativeStorageProbe destination) ||
                !destination.IsLive || destination.GlobalId != destinationGid || destination.Kind != good.Kind)
            { reason = "The selected destination is not this exact live storage."; return false; }
            var armory = ArmoryTransaction.Capture(this, world, StoragePool.Armory);
            bool accepted = deliveries.TryDeliver(state, good.Key, world, destination, actor, out _, out reason,
                armory, reserveDeliveryCapacity, authority);
            if (accepted) PublishCapacityDemand(state.HasRows);
            return accepted;
        }

        // Authorization for the separately qualified producer's refusal/search-state writes.
        // A bad destination is precisely why a retry may be needed; it is not an authorization
        // to change an actor during blocked restoration, another world or critical saving.
        internal bool CanMutateProductionActor(NativeStoredGood good, int workerId, uint workerGid, int homeId, uint homeGid,
            GameUnit* expectedWorker, out string reason)
        {
            if (!TryOpenWorkshopDelivery(good, workerId, workerGid, homeId, homeGid, expectedWorker,
                out object world, out NativeStorageDeliveryActor actor, out var authority, out bool multiplayer, out reason)) return false;
            NativeStorageDeliveryEngine.WarmCommitPath();
            if (!HasWorkshopCargo(actor) || !ReferenceEquals(world, MissionLifecycleService.NativeWorld) ||
                (multiplayer && !authority.IsCurrent(engine, world, actor)))
            { reason = "The production actor or native world changed."; return false; }
            reason = string.Empty; return true;
        }

        private bool TryOpenWorkshopDelivery(NativeStoredGood good, int workerId, uint workerGid, int homeId, uint homeGid,
            GameUnit* expectedWorker, out object world, out NativeStorageDeliveryActor actor,
            out WorkshopDeliveryAuthority authority, out bool multiplayer, out string reason)
        {
            world = null;
            actor = default;
            authority = default;
            multiplayer = false;
            if (productionSave != null) { reason = "A production save checkpoint is frozen."; return false; }
            if (!IsRegistrationReady(good) || good.Kind != StoragePool.Armory)
            { reason = "The exact registered Armory output is unavailable."; return false; }
            if (!Context(false, out world, out reason)) return false;
            var clock = MissionLifecycleService.NativeClock;
            if (clock == null || !ReferenceEquals(world, clock.World))
            { reason = "The native delivery world changed."; return false; }
            multiplayer = clock.Context.Mode.IsRealMultiplayer;
            if (multiplayer)
            {
                var candidate = ReferenceEquals(world, boundWorld) ? state : stagedSession == clock.Context.SessionId ? staged : null;
                if (!IsWorkshopSimulationAdmitted() || !SupportsMultiplayerWorkshop || blocked || HasPendingImports ||
                    !IsMultiplayerWorkshopState(candidate))
                { reason = "Custom production needs an admitted multiplayer workshop and ordinary Armory storage."; return false; }
                if (!WeaponProductionRuntime.HasStoredOutputDemand ||
                    !WeaponProductionRuntime.TryGetWorkerBatch(workerId, workerGid, out var option,
                        out int registeredHome, out uint registeredHomeGid, out bool issuedCargo) || !issuedCargo ||
                    !ReferenceEquals(option.StoredOutput, good) || registeredHome != homeId || registeredHomeGid != homeGid)
                { reason = "The exact stored-output worker batch is unavailable."; return false; }
            }
            else if (!GoodsWalletNative.Instance.HasAuthorityContext)
            { reason = "Delivery requires an authoritative native world."; return false; }

            if (!TryResolveActor(workerId, workerGid, homeId, homeGid, expectedWorker, out actor, out reason)) return false;
            if (multiplayer && !HasWorkshopCargo(actor))
            { reason = "The live worker, workshop, owner or signed cargo does not match."; return false; }
            if (!EnsureWorld(out object storageWorld, out reason)) return false;
            if (!ReferenceEquals(world, storageWorld))
            { reason = "The native delivery world changed."; return false; }
            if (multiplayer)
            {
                authority = new WorkshopDeliveryAuthority(engine, world, actor);
                if (!authority.IsCurrent(engine, world, actor))
                { reason = "The multiplayer workshop lost its delivery authority."; return false; }
            }
            return true;
        }

        private static bool HasWorkshopCargo(NativeStorageDeliveryActor actor)
        {
            // Validate the actor for delivery or retargeting. The actual destination may
            // already be missing; only TryDeliver requires a live destination probe.
            byte* worker = (byte*)actor.Worker;
            var target = new NativeStorageProbe(true, *(ushort*)(worker + NativeStorageDeliveryEngine.DestinationSlotOffset),
                *(uint*)(worker + NativeStorageDeliveryEngine.DestinationGlobalOffset),
                actor.Worker->r_ControllableForPlayerId, StoragePool.Armory, 0, 50);
            return actor.TryRead(target, out _);
        }

        private static bool TryResolveActor(int workerId, uint workerGid, int homeId, uint homeGid, GameUnit* expectedWorker,
            out NativeStorageDeliveryActor actor, out string reason)
        {
            actor = default;
            if (expectedWorker == null || workerId < 1 || workerId > 9999 || workerGid == 0 ||
                !UnitAccess.TryGetById(workerId, out GameUnit* worker, out _) || worker != expectedWorker || worker->r_GlobalId != workerGid)
            { reason = "The native worker slot or pointer was replaced."; return false; }
            var buildings = GameBuildingManagerAPI.Instance;
            if (homeId < 1 || homeId > 3999 || homeGid == 0 ||
                !BuildingAccess.TryGetById(buildings, homeId, out GameBuilding* home, out _) || home->r_GlobalId != homeGid)
            { reason = "The native workshop was replaced."; return false; }
            actor = new NativeStorageDeliveryActor(worker, workerId, workerGid, home, homeId, homeGid);
            reason = string.Empty; return true;
        }
    }
}
