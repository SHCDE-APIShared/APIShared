using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using APIShared;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using APIShared.WorldMutations;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.Core.Memory;
using RedBird.Core.Memory.Managed;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APISharedTests
{
    public sealed partial class NativeStorageCargoLoadTests
    {
        [TestMethod]
        public unsafe void DetachedArmorerDeliveryRetainsTheExactRemainderAcrossWorldReplacement()
        {
            const int unitId = 1, workshopId = 1;
            const uint unitGid = 200, workshopGid = 100;
            const WorldMutationSource removal = WorldMutationSource.BuildingRemoval;
            using (var fixture = new RuntimeBinding(false, cargo: false, activate: false, goodPool: StoragePool.Armory))
            using (var actors = new NativeStorageDeliveryTests.ActorBuffer())
            lock (fixture.Gate)
            using (var owner = new ManufacturingOwnerScope())
            using (new DetachedRemovalScope(fixture.Gate, actors.Worker, actors.Home))
            {
                var definition = new WeaponProductionOptionDefinition(eStructs.STRUCT_ARMOURERS_WORKSHOP,
                    eGoods.STORED_METAL_ARMOUR, eGoods.STORED_METAL_ARMOUR, "Detached test armour", baseAmount: 2)
                    .WithStoredOutput(fixture.StoredGood).WithDeliveryAfterWorkshopRemoval();
                var option = new WeaponProductionOption(new WeaponProductionOptionId(fixture.Good.OwnerGuid,
                    "detached-armour"), definition, false);
                var registration = new WeaponProductionRegistration(option);
                var catalog = WeaponProductionCatalog.Compile(new[] { registration }, _ => true);

                // Start from a real manufacturing row. The fixture supplies the amount that the native
                // output site would write, but only MarkCargo may issue its managed provenance.
                owner.Activate(fixture.Gate, registration);
                WeaponProductionRuntime.BeginWorld(catalog, fixture.Session);
                Assert.IsTrue(WeaponProductionRuntime.Activate(true, out string reason), reason);
                var firstWorld = MissionLifecycleService.NativeWorld;
                WeaponProductionRuntime.BindWorkerObservationWorld(fixture.Session, firstWorld);
                Assert.IsTrue(WorldMutationEvents.TryGetCurrentWorld(out long observedSession, out _));
                Assert.AreEqual(fixture.Session, observedSession);
                actors.Cargo = 0;
                actors.Worker->r_UnitChimp = eChimps.CHIMP_TYPE_ARMOURER;
                actors.Worker->r_LinkedProductionBuildingId = workshopId;
                actors.Home->r_BuildingType = eStructs.STRUCT_ARMOURERS_WORKSHOP;
                var manufacturing = new byte[WeaponProductionRuntime.WorkerWireBytes];
                BinaryPrimitives.WriteUInt16LittleEndian(manufacturing, unitId);
                BinaryPrimitives.WriteUInt32LittleEndian(manufacturing.AsSpan(2), unitGid);
                BinaryPrimitives.WriteUInt16LittleEndian(manufacturing.AsSpan(6), workshopId);
                BinaryPrimitives.WriteUInt32LittleEndian(manufacturing.AsSpan(8), workshopGid);
                manufacturing[12] = checked((byte)catalog.IndexOf(option.Id));
                WeaponProductionRuntime.ReadWorkerWire(unitId, manufacturing);
                WeaponProductionRuntime.MarkCargo(workshopId, workshopGid, unitId, unitGid, 1);
                actors.Cargo = checked((short)option.BaseAmount.Value);
                Assert.IsTrue(WeaponProductionRuntime.TryPinCargoOwner(unitId, unitGid, workshopId, workshopGid,
                    option, out var issued));
                Assert.AreEqual(1, issued.PlayerId);
                Assert.IsFalse(issued.HomeRemoved);
                Assert.AreEqual((short)2, actors.Cargo);

                // Use the actual final-original wrapper and process-wide broker. Only the native
                // original is a controlled leaf: release blanks this exact SDK workshop row.
                NativePointer<GameBuildingManager> manager = (GameBuildingManager*)actors.Home;
                var original = new Func<NativePointer<GameBuildingManager>, int, long>((pointer, id) =>
                {
                    Assert.AreEqual((ulong)manager.Pointer, (ulong)pointer.Pointer);
                    Assert.AreEqual(workshopId, id);
                    Assert.AreEqual((short)2, actors.Cargo);
                    *actors.Home = default;
                    actors.Worker->r_LinkedProductionBuildingId = 0;
                    actors.Worker->r_LinkedProductionBuildingGlobalId = 0;
                    return 17;
                });
                var invoke = (Func<NativePointer<GameBuildingManager>, int, long>)WorldMutationRuntime.WrapOriginal(
                    original, original.GetType(), removal);
                long outer = WorldMutationRuntime.Enter(removal);
                Assert.IsTrue(outer > 0);
                bool returned = false;
                try
                {
                    Assert.AreEqual(17L, invoke(manager, workshopId));
                    Assert.IsTrue(WeaponProductionRuntime.TryPinCargoOwner(unitId, unitGid, workshopId, workshopGid,
                        option, out var pending));
                    Assert.IsFalse(pending.HomeRemoved, "A child Original is insufficient until the outer batch succeeds.");
                    try { Assert.ThrowsExactly<InvalidDataException>(WeaponProductionRuntime.FreezeSave); }
                    finally { WeaponProductionRuntime.EndSaveCapture(); }
                    returned = true;
                }
                finally { WorldMutationRuntime.Leave(outer, returned); }
                Assert.IsTrue(WeaponProductionRuntime.TryPinCargoOwner(unitId, unitGid, workshopId, workshopGid,
                    option, out var removed));
                Assert.IsTrue(removed.HomeRemoved);

                var state = new NativeStorageState();
                Assert.IsTrue(state.TryRegister(fixture.Good, StoragePool.Armory, out reason), reason);
                var capacity = new StockpileCapacityPublication();
                capacity.Open();
                var delivery = new NativeStorageDeliveryEngine(new ReceiptWallet(fixture.Gate, firstWorld));
                var actor = new NativeStorageDeliveryActor(actors.Worker, unitId, unitGid, null, workshopId,
                    workshopGid, option, removed);
                Assert.IsTrue(delivery.TryDeliver(state, fixture.Good, firstWorld, actors.Destination, actor,
                    out var status, out reason, reserveCapacity: capacity.TryReserve), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.AreEqual((short)1, actors.Cargo);
                WeaponProductionRuntime.FinishDetachedArrival(unitId, unitGid, workshopId, workshopGid,
                    actors.Worker, option, removed);
                Assert.IsTrue(WeaponProductionRuntime.TryPinCargoOwner(unitId, unitGid, workshopId, workshopGid,
                    option, out _), "The first arrival cannot retire a positive remainder.");
                Assert.AreEqual(1, state.GetQuantity(fixture.Good, actors.Destination));
                Assert.AreEqual(1L, state.GetLastSequence(fixture.Good.OwnerGuid));

                var workshopRecord = CaptureDetachedWorkshop();
                var nativeCarrier = *actors.Worker; // Simulated engine-side save snapshot, separate from the mod records.
                var nativeStock = new NativeStorageProductionSave(state, firstWorld);
                var storesWriter = DetachedWriter("ledger", "stores");
                nativeStock.Write(storesWriter);
                byte[] storageRecord = EncodeDetached(storesWriter);

                fixture.Unload();
                *actors.Worker = default;
                fixture.Begin(MissionStartKind.LoadedSave);
                WeaponProductionRuntime.BeginWorld(catalog, fixture.Session);
                WorkerProductionWorldSafety.Admit(fixture.Session, true);
                var reopenedWorld = MissionLifecycleService.NativeWorld;
                Assert.AreNotSame(firstWorld, reopenedWorld);
                *actors.Worker = nativeCarrier;
                Assert.AreEqual((short)1, actors.Cargo);
                RestoreDetachedWorkshop(workshopRecord);
                Assert.IsTrue(WeaponProductionRuntime.Activate(true, out reason), reason);
                WorkerProductionWorldSafety.ConfirmPrepared(false);
                WeaponProductionRuntime.BindWorkerObservationWorld(fixture.Session, reopenedWorld);
                fixture.Ready();
                Assert.IsTrue(WeaponProductionRuntime.TryPinCargoOwner(unitId, unitGid, workshopId, workshopGid,
                    option, out var restored));
                Assert.AreEqual(removed.Encoded, restored.Encoded);

                var storage = VersionedSaveRecordCodec.Decode(storageRecord, 2);
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, storage.Status);
                Assert.IsTrue(storage.Entries.TryGet("ledger", out byte[] ledger));
                Assert.IsTrue(storage.Entries.TryGet("stores", out byte[] stores));
                Assert.IsTrue(NativeStorageState.TryRestore(state.GetRegistrations(), ledger, stores,
                    out var reopened, out reason), reason);
                Assert.AreEqual(1, reopened.GetQuantity(fixture.Good, actors.Destination));
                Assert.AreEqual(1L, reopened.GetLastSequence(fixture.Good.OwnerGuid));

                var resumed = new NativeStorageDeliveryEngine(new ReceiptWallet(fixture.Gate, reopenedWorld));
                var restoredActor = new NativeStorageDeliveryActor(actors.Worker, unitId, unitGid, null,
                    workshopId, workshopGid, option, restored);
                Assert.IsFalse(resumed.TryDeliver(reopened, fixture.Good, firstWorld, actors.Destination,
                    restoredActor, out _, out _, reserveCapacity: capacity.TryReserve));
                Assert.AreEqual((short)1, actors.Cargo);
                Assert.AreEqual(1L, reopened.GetLastSequence(fixture.Good.OwnerGuid));
                Assert.IsTrue(resumed.TryDeliver(reopened, fixture.Good, reopenedWorld, actors.Destination,
                    restoredActor, out status, out reason, reserveCapacity: capacity.TryReserve), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.AreEqual((short)0, actors.Cargo);
                WeaponProductionRuntime.FinishDetachedArrival(unitId, unitGid, workshopId, workshopGid,
                    actors.Worker, option, restored);
                Assert.IsFalse(WeaponProductionRuntime.TryGetWorkerBatch(unitId, unitGid, out _, out _, out _, out _));
                Assert.IsFalse(resumed.TryDeliver(reopened, fixture.Good, reopenedWorld, actors.Destination,
                    restoredActor, out _, out _, reserveCapacity: capacity.TryReserve));
                Assert.AreEqual((short)0, actors.Cargo);
                Assert.AreEqual((ushort)0xA55A, actors.Adjacent);
                Assert.AreEqual(2, reopened.GetQuantity(fixture.Good, actors.Destination));
                Assert.AreEqual(2L, reopened.GetLastSequence(fixture.Good.OwnerGuid));
            }
        }

        private static VersionedSaveWriter DetachedWriter(params string[] entryNames)
        {
            Assert.IsTrue(VersionedSaveKnownEntries.TryCreate(entryNames, out var known, out string reason), reason);
            return new VersionedSaveWriter(known, true, false, "detached-armorer.sav", 3, 1);
        }

        private static byte[] EncodeDetached(VersionedSaveWriter writer)
        {
            writer.Close();
            return VersionedSaveRecordCodec.Encode(writer.RecordVersion, writer.MinimumReaderVersion, writer.Written);
        }

        private static byte[] CaptureDetachedWorkshop()
        {
            var writer = DetachedWriter("workshops");
            var capture = (VersionedSaveCapture)DetachedRemovalScope.WeaponMethod("CaptureSave")
                .CreateDelegate(typeof(VersionedSaveCapture));
            try
            {
                WeaponProductionRuntime.FreezeSave();
                Assert.IsTrue(capture(writer));
                Assert.AreEqual(3, writer.RecordVersion);
                Assert.AreEqual(3, writer.MinimumReaderVersion);
                return EncodeDetached(writer);
            }
            finally { WeaponProductionRuntime.EndSaveCapture(); }
        }

        private static void RestoreDetachedWorkshop(byte[] record)
        {
            var decoded = VersionedSaveRecordCodec.Decode(record, 3);
            Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, decoded.Status);
            Assert.IsTrue(decoded.Entries.TryGet("workshops", out byte[] payload));
            var prepare = (Action<VersionedSaveLoad>)DetachedRemovalScope.WeaponMethod("PrepareSave")
                .CreateDelegate(typeof(Action<VersionedSaveLoad>));
            var restore = (Func<bool>)DetachedRemovalScope.WeaponMethod("RestoreSave").CreateDelegate(typeof(Func<bool>));
            prepare(new VersionedSaveLoad(VersionedSaveLoadStatus.Restored, VersionedSaveLoadSource.SaveGame,
                "detached-armorer.sav", decoded.RecordVersion, decoded.MinimumReaderVersion,
                new Dictionary<string, byte[]> { { "workshops", payload } }, 0, string.Empty));
            Assert.IsTrue(restore());
            Assert.IsTrue(WeaponProductionRuntime.RestoreVerified(payload));
        }

        // Maintain the same isolated SDK singleton pattern as BuildingRepairRejectionTests and
        // AudioBridgeBenchmarkTests. The supplied manager pointer is an opaque native identity.
        // The real building/unit lookups read exactly one SDK row from the fixture-owned arrays.
        private sealed unsafe class DetachedRemovalScope : IDisposable
        {
            private const BindingFlags StaticFields = BindingFlags.Static | BindingFlags.NonPublic;
            private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.NonPublic;
            private static readonly FieldInfo Buildings = typeof(GameBuildingManagerAPI).GetField("_lazy", StaticFields);
            private static readonly FieldInfo Units = typeof(GameUnitManagerAPI).GetField("_lazy", StaticFields);
            private static readonly FieldInfo MonitorField = typeof(WorldMutationRuntime).GetField("actorReadMonitor", StaticFields);
            private static readonly FieldInfo Registered = typeof(WeaponProductionRuntime).GetField("cargoRemovalRegistered", StaticFields);
            private static readonly FieldInfo Registrations = typeof(WorldMutationRegistry).GetField("registrations", InstanceFields);
            private static readonly WorldMutationRegistry Registry = WorldMutationRuntime.Registry;
            private readonly object oldBuildings = Buildings.GetValue(null);
            private readonly object oldUnits = Units.GetValue(null);
            private readonly object oldMonitor = MonitorField.GetValue(null);
            private readonly object oldRegistered = Registered.GetValue(null);
            private readonly object oldRegistrations = Registrations.GetValue(Registry);
            private readonly WorldMutationSource oldAvailable = Registry.AvailableSources;

            private delegate bool PrepareRemoval(out string reason);

            internal DetachedRemovalScope(object gate, GameUnit* worker, GameBuilding* workshop)
            {
                Assert.IsFalse(Registry.HasOpenBatch);
                try
                {
                    var buildings = (GameBuildingManagerAPI)FormatterServices.GetUninitializedObject(typeof(GameBuildingManagerAPI));
                    typeof(GameBuildingManagerAPI).GetField("_buildingArray", InstanceFields)
                        .SetValue(buildings, new SimpleNativeArray<GameBuilding>((byte*)workshop, 1));
                    typeof(GameBuildingManagerAPI).GetField("_buildingManager", InstanceFields)
                        .SetValue(buildings, Pointer.Box(workshop, typeof(GameBuildingManager*)));
                    var units = (GameUnitManagerAPI)FormatterServices.GetUninitializedObject(typeof(GameUnitManagerAPI));
                    typeof(GameUnitManagerAPI).GetField("_unitArray", InstanceFields)
                        .SetValue(units, new SimpleNativeArray<GameUnit>((byte*)worker, 1));
                    Buildings.SetValue(null, new Lazy<GameBuildingManagerAPI>(() => buildings));
                    Units.SetValue(null, new Lazy<GameUnitManagerAPI>(() => units));
                    Assert.AreSame(buildings, GameBuildingManagerAPI.Instance);
                    Assert.AreSame(units, GameUnitManagerAPI.Instance);
                    MonitorField.SetValue(null, gate);
                    Registry.SetAvailable(oldAvailable | WorldMutationSource.BuildingRemoval);
                    var prepare = (PrepareRemoval)WeaponMethod("TryPrepareCargoRemoval").CreateDelegate(typeof(PrepareRemoval));
                    Assert.IsTrue(prepare(out string reason), reason);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            internal static MethodInfo WeaponMethod(string name) =>
                typeof(WeaponProductionRuntime).GetMethod(name, StaticFields);

            public void Dispose()
            {
                Registry.SetAvailable(oldAvailable);
                Registrations.SetValue(Registry, oldRegistrations);
                Registered.SetValue(null, oldRegistered);
                MonitorField.SetValue(null, oldMonitor);
                Units.SetValue(null, oldUnits);
                Buildings.SetValue(null, oldBuildings);
            }
        }
    }
}
