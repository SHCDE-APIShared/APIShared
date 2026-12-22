using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using APIShared;
using APIShared.GameModes;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.Core.Memory;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APISharedTests
{
    // The same prepared-load controller used by Runtime.Prepare is bound to the actual
    // versioned registry. The transport is managed; no native world or archive is executed.
    [TestClass, DoNotParallelize]
    public sealed partial class NativeStorageCargoLoadTests
    {
        [TestMethod]
        public void WorkshopArchiveFingerprintFollowsReceiptsEvenWhenPhysicalStockIsEmpty()
        {
            var state = State(false, out var good, StoragePool.Armory);
            var prepared = new NativeStoragePreparedLoad();
            void Load(int version)
            {
                state.Capture(out byte[] ledger, out byte[] stores);
                var entries = new Dictionary<string, byte[]> { ["ledger"] = ledger, ["stores"] = stores };
                prepared.Prepare(state.GetRegistrations(), new VersionedSaveLoad(VersionedSaveLoadStatus.Restored,
                    VersionedSaveLoadSource.MultiplayerSave, "workshop.msv", version, version, entries, 0, ""));
            }

            Load(1);
            string original = prepared.WorkshopFingerprint;
            Assert.AreEqual(64, original.Length);
            var destination = new NativeStorageProbe(true, 20, 300, 1, StoragePool.Armory, 0, 50);
            Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareExchange(good, 1, destination, 1, 0,
                out var credit, out string reason), reason);
            using (credit) credit.Publish();
            Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareExchange(good, 2, destination, -1, 0,
                out var debit, out reason), reason);
            using (debit) debit.Publish();
            Assert.IsFalse(state.HasRows);

            Load(1);
            Assert.AreNotEqual(original, prepared.WorkshopFingerprint);
            Assert.AreEqual(2L, prepared.State.GetLastSequence(good.OwnerGuid));
            Load(3);
            Assert.IsNull(prepared.WorkshopFingerprint, "A protected envelope cannot supply the ordinary co-op checkpoint.");

            Assert.IsTrue(state.TryRegisterStockpile(new CustomGoodId("owner", "wax"), 48, out reason), reason);
            Assert.AreEqual(NativeStorageState.StockpileRecordVersion, state.RecordVersion);
            Load(state.RecordVersion);
            Assert.IsNotNull(prepared.WorkshopFingerprint);
            Assert.IsTrue(NativeStorageRuntime.IsMultiplayerWorkshopState(prepared.State));
        }

        [TestMethod]
        public unsafe void JointStorageRepairPublishesNeitherOwnerUntilWorkshopCustodyPassesAndCommits()
        {
            const BindingFlags storageFields = BindingFlags.Instance | BindingFlags.NonPublic;
            var demand = new List<bool>();
            using (var actors = new WorkshopRepairActors())
            using (var fixture = new RuntimeBinding(false, cargo: false, demandSink: demand.Add, goodPool: StoragePool.Armory))
            lock (fixture.Gate)
            {
                fixture.RefreshMode(multiplayer: true);
                var definition = new WeaponProductionOptionDefinition(eStructs.STRUCT_FLETCHERS_WORKSHOP,
                    eGoods.STORED_BOWS, eGoods.STORED_SWORDS, "Test repair", 1, 60).WithStoredOutput(fixture.StoredGood);
                var option = new WeaponProductionOption(new WeaponProductionOptionId("fixture", "repair"), definition, false);
                var catalog = WeaponProductionCatalog.Compile(new[] { new WeaponProductionRegistration(option) }, _ => true);
                Assert.IsTrue(catalog.HasStoredOutputs);
                var capture = typeof(NativeStorageRuntime).GetMethod("CaptureStorageRepair", storageFields);
                var prepare = typeof(NativeStorageRuntime).GetMethod("PrepareStorageRepair", storageFields);
                var commit = typeof(NativeStorageRuntime).GetMethod("CommitStorageRepair", storageFields);
                var world = fixture.BoundWorld;
                int baselinePublications = demand.Count;
                try
                {
                    WeaponProductionRuntime.BeginWorld(catalog);
                    Assert.IsTrue(WeaponProductionRuntime.Activate(true, out string reason), reason);
                    actors.PublishRows(catalog.IndexOf(option.Id));
                    var hostStorage = fixture.CurrentState;
                    Assert.AreEqual(GoodsTransactionStatus.Applied, hostStorage.PrepareExchange(fixture.Good, 1,
                        actors.Destination, 1, 0, out var credit, out reason), reason);
                    using (credit) credit.Publish();
                    Assert.AreEqual(GoodsTransactionStatus.Applied, hostStorage.PrepareExchange(fixture.Good, 2,
                        actors.Destination, -1, 0, out var debit, out reason), reason);
                    using (debit) debit.Publish();
                    Assert.IsFalse(hostStorage.HasRows);
                    byte[] host = (byte[])capture.Invoke(fixture.Runtime, null);
                    // This fixture has no native host role. The pre-repair client snapshot
                    // must force transfer and must never prepare as a host checkpoint.
                    var comparison = typeof(NativeStorageRuntime).GetMethod("CaptureStorageRepairForTransfer", storageFields);
                    actors.Cargo = 2;
                    byte[] localComparison = (byte[])comparison.Invoke(fixture.Runtime, null);
                    Assert.AreNotEqual(host[0], localComparison[0]);
                    Assert.IsInstanceOfType<InvalidDataException>(Assert.ThrowsExactly<TargetInvocationException>(() =>
                        prepare.Invoke(fixture.Runtime, new object[] { new ReadOnlyMemory<byte>(localComparison) })).InnerException);

                    // This is the client's managed drift. The native cargo bytes must
                    // still independently match what the payload witnesses.
                    var localStorage = State(false, out var localGood, StoragePool.Armory);
                    Assert.AreEqual(fixture.Good, localGood);
                    typeof(NativeStorageRuntime).GetField("state", storageFields).SetValue(fixture.Runtime, localStorage);
                    WeaponProductionRuntime.ReadWorkerWire(2, new byte[WeaponProductionRuntime.WorkerWireBytes]);
                    Assert.IsFalse(WeaponProductionRuntime.TryGetWorkerBatch(2, 202, out _, out _, out _, out _));
                    actors.Cargo = 2;

                    var refusal = Assert.ThrowsExactly<TargetInvocationException>(() =>
                        prepare.Invoke(fixture.Runtime, new object[] { new ReadOnlyMemory<byte>(host) }));
                    Assert.IsInstanceOfType<InvalidDataException>(refusal.InnerException);
                    StringAssert.Contains(refusal.InnerException.Message, "custody");
                    Assert.AreSame(localStorage, fixture.CurrentState);
                    Assert.AreEqual(0L, fixture.CurrentState.GetLastSequence(fixture.Good.OwnerGuid));
                    Assert.AreSame(world, fixture.BoundWorld);
                    Assert.AreEqual(baselinePublications, demand.Count);
                    Assert.IsFalse(WeaponProductionRuntime.TryGetWorkerBatch(2, 202, out _, out _, out _, out _));
                    Assert.AreEqual((short)2, actors.Cargo);

                    actors.Cargo = 1;
                    object prepared = prepare.Invoke(fixture.Runtime, new object[] { new ReadOnlyMemory<byte>(host) });
                    Assert.AreSame(localStorage, fixture.CurrentState);
                    Assert.AreEqual(baselinePublications, demand.Count);
                    Assert.IsFalse(WeaponProductionRuntime.TryGetWorkerBatch(2, 202, out _, out _, out _, out _));
                    commit.Invoke(fixture.Runtime, new[] { prepared });
                    Assert.AreNotSame(localStorage, fixture.CurrentState);
                    Assert.AreSame(world, fixture.BoundWorld);
                    Assert.AreEqual(baselinePublications + 1, demand.Count);
                    Assert.IsTrue(WeaponProductionRuntime.TryGetWorkerBatch(2, 202, out var output, out int home,
                        out uint homeGlobalId, out bool issued));
                    Assert.AreSame(option, output);
                    Assert.AreEqual(1, home);
                    Assert.AreEqual(100u, homeGlobalId);
                    Assert.IsTrue(issued);
                    Assert.AreEqual((short)1, actors.Cargo, "Repair must not consume or reissue the native item.");
                    Assert.IsTrue(WeaponProductionRuntime.TryGetWorkerBatch(3, 203, out _, out _, out _, out bool oldWorkerIssued));
                    Assert.IsFalse(oldWorkerIssued, "A former worker's paid progress remains attached to that worker.");

                    var storage = fixture.CurrentState;
                    Assert.AreEqual(2L, storage.GetLastSequence(fixture.Good.OwnerGuid));
                    var delivery = new NativeStorageDeliveryEngine(new ReceiptWallet(fixture.Gate, world));
                    Assert.IsTrue(delivery.TryDeliver(storage, fixture.Good, world, actors.Destination, actors.Carrier,
                        out _, out reason), reason);
                    Assert.IsFalse(delivery.TryDeliver(storage, fixture.Good, world, actors.Destination, actors.Carrier,
                        out _, out _));
                    Assert.AreEqual((short)0, actors.Cargo);
                    Assert.AreEqual(1, storage.GetQuantity(fixture.Good, actors.Destination));
                    Assert.AreEqual(3L, storage.GetLastSequence(fixture.Good.OwnerGuid));
                }
                finally { WeaponProductionRuntime.EndWorld(); }
            }
        }

        private sealed unsafe class WorkshopRepairActors : IDisposable
        {
            private readonly IntPtr memory = Marshal.AllocHGlobal(sizeof(GameBuilding) + 3 * sizeof(GameUnit));
            private readonly FieldInfo buildings = typeof(GameBuildingManagerAPI).GetField("_lazy", BindingFlags.Static | BindingFlags.NonPublic);
            private readonly FieldInfo units = typeof(GameUnitManagerAPI).GetField("_lazy", BindingFlags.Static | BindingFlags.NonPublic);
            private readonly object originalBuildings, originalUnits;
            private GameUnit* Workers => (GameUnit*)(memory + sizeof(GameBuilding));
            internal NativeStorageProbe Destination => new NativeStorageProbe(true, 20, 300, 1, StoragePool.Armory, 0, 50);
            internal NativeStorageDeliveryActor Carrier => new NativeStorageDeliveryActor(
                Workers + 1, 2, 202, (GameBuilding*)memory, 1, 100);
            internal short Cargo
            {
                get => *(short*)((byte*)(Workers + 1) + NativeStorageDeliveryEngine.CargoOffset);
                set => *(short*)((byte*)(Workers + 1) + NativeStorageDeliveryEngine.CargoOffset) = value;
            }

            internal WorkshopRepairActors()
            {
                originalBuildings = buildings.GetValue(null);
                originalUnits = units.GetValue(null);
                try
                {
                    using (var prototype = new NativeStorageDeliveryTests.ActorBuffer())
                    {
                        *(GameBuilding*)memory = *prototype.Home;
                        for (int i = 0; i < 3; i++)
                        {
                            Workers[i] = *prototype.Worker;
                            Workers[i].r_GlobalId = (uint)(201 + i);
                            Workers[i].r_LinkedProductionBuildingId = 1;
                        }
                    }
                    Cargo = 1;
                    var buildingManager = (GameBuildingManagerAPI)FormatterServices.GetUninitializedObject(typeof(GameBuildingManagerAPI));
                    var unitManager = (GameUnitManagerAPI)FormatterServices.GetUninitializedObject(typeof(GameUnitManagerAPI));
                    typeof(GameBuildingManagerAPI).GetField("_buildingArray", BindingFlags.Instance | BindingFlags.NonPublic)
                        .SetValue(buildingManager, new SimpleNativeArray<GameBuilding>((byte*)memory, 1));
                    typeof(GameUnitManagerAPI).GetField("_unitArray", BindingFlags.Instance | BindingFlags.NonPublic)
                        .SetValue(unitManager, new SimpleNativeArray<GameUnit>((byte*)Workers, 3));
                    buildings.SetValue(null, new Lazy<GameBuildingManagerAPI>(() => buildingManager));
                    units.SetValue(null, new Lazy<GameUnitManagerAPI>(() => unitManager));
                }
                catch { Dispose(); throw; }
            }

            internal void PublishRows(int recipe)
            {
                for (ushort id = 1; id <= 3; id++)
                {
                    var worker = new byte[WeaponProductionRuntime.WorkerWireBytes];
                    BinaryPrimitives.WriteUInt16LittleEndian(worker, id);
                    BinaryPrimitives.WriteUInt32LittleEndian(worker.AsSpan(2), (uint)(200 + id));
                    BinaryPrimitives.WriteUInt16LittleEndian(worker.AsSpan(6), 1);
                    BinaryPrimitives.WriteUInt32LittleEndian(worker.AsSpan(8), 100);
                    worker[12] = (byte)recipe;
                    BinaryPrimitives.WriteUInt16LittleEndian(worker.AsSpan(13), 1);
                    BinaryPrimitives.WriteInt32LittleEndian(worker.AsSpan(15), 160);
                    worker[19] = id == 2 ? (byte)5 : (byte)1; // HasTick and, for worker 2, Cargo.
                    WeaponProductionRuntime.ReadWorkerWire(id, worker);
                }
                var building = new byte[WeaponProductionRuntime.BuildingWireBytes];
                BinaryPrimitives.WriteUInt16LittleEndian(building, 1);
                BinaryPrimitives.WriteUInt32LittleEndian(building.AsSpan(2), 100);
                BinaryPrimitives.WriteUInt16LittleEndian(building.AsSpan(6), (ushort)eStructs.STRUCT_FLETCHERS_WORKSHOP);
                building[8] = building[9] = (byte)recipe;
                BinaryPrimitives.WriteUInt16LittleEndian(building.AsSpan(10), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(building.AsSpan(12), 201);
                WeaponProductionRuntime.ReadBuildingWire(1, building);
            }

            public void Dispose()
            {
                buildings.SetValue(null, originalBuildings);
                units.SetValue(null, originalUnits);
                Marshal.FreeHGlobal(memory);
            }
        }

        [TestMethod]
        public void LostSharedWrapperImmediatelyClosesWorldAndRefusesNewExchanges()
        {
            bool capacityAvailable = true;
            using (var fixture = new RuntimeBinding(false, cargo: false, capacityAvailable: () => capacityAvailable))
            lock (fixture.Gate)
            {
                Assert.IsTrue(fixture.Runtime.IsCurrentWorldReady);
                Assert.IsFalse(fixture.Runtime.HasUnreadyArchiveSaveDemand);
                var existing = fixture.CurrentState;
                capacityAvailable = false;

                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
                Assert.IsTrue(fixture.Runtime.HasUnreadyArchiveSaveDemand, "An empty ledger still requires protection after hook loss.");
                Assert.IsFalse(fixture.Runtime.TryExchange(fixture.StoredGood, default, 1, 1, 0, out _, out string reason));
                StringAssert.Contains(reason, "stockpile adapter");
                Assert.AreSame(existing, fixture.CurrentState);
            }
        }

        private sealed unsafe class ReceiptWallet : IGoodsWalletBackend
        {
            public ReceiptWallet(object gate, object world) { EngineMonitor = gate; World = world; }
            public bool IsReady => true;
            public object EngineMonitor { get; }
            public object World { get; }
            public bool HasAuthorityContext => true;
            internal int Reads;
            public bool TryGetGoldCell(int player, out int* cell) { Reads++; cell = null; return false; }
        }

        private sealed class Binding
        {
            internal readonly NativeStoragePreparedLoad Prepared = new NativeStoragePreparedLoad();
            internal readonly VersionedSaveDataRegistry Registry;
            internal readonly VersionedSaveDataHandle Handle;
            internal Func<VersionedSaveContext, byte[]> Save;
            internal Action<byte[]> Load;
            internal int Captures;
            internal Binding(IReadOnlyList<NativeStorageGoodRegistration> definitions, int currentVersion = 2)
            {
                Registry = new VersionedSaveDataRegistry((id, save, load) => { Save = save; Load = load; return true; }, _ => { }, _ => { });
                var registration = new VersionedSaveDataRegistration("cargo.test", "cargo-envelope", currentVersion, 1, new[] { "ledger", "stores" },
                    writer => { Captures++; writer.Write("ledger", new byte[] { 99 }); writer.Write("stores", new byte[] { 99 }); return true; }, _ => { })
                { Scope = VersionedSaveScope.SaveGamesAndMaps, Prepared = load => Prepared.Prepare(definitions, load) };
                Assert.IsTrue(Registry.TryRegister(registration, out Handle, out string reason), reason);
            }
            internal void Read(byte[] record)
            {
                Registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "cargo.sav");
                if (record != null) Load(record);
                Registry.PrepareLoad(); Registry.EndLoad();
            }
            internal byte[] SaveCurrent() => Save(new VersionedSaveContext(true, false, "cargo.sav"));
        }
        private static NativeStorageState State(bool cargo, out CustomGoodId good, StoragePool pool = StoragePool.Granary)
        {
            var state = new NativeStorageState(); good = new CustomGoodId("fish.owner", "fish");
            Assert.IsTrue(state.TryRegister(good, pool, out _));
            if (cargo)
            {
                Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareCreateCargo(good, 1, 1, 8, out var plan, out _, out _));
                using (plan) plan.Publish();
            }
            return state;
        }
        private static SortedDictionary<string, byte[]> Entries(NativeStorageState state)
        {
            state.Capture(out byte[] ledger, out byte[] stores);
            return new SortedDictionary<string, byte[]>(StringComparer.Ordinal) { ["ledger"] = ledger, ["stores"] = stores };
        }
        [TestMethod]
        [DataRow(1, 1)]
        [DataRow(2, 1)]
        public void ActualPreparedBindingRejectsUnderdeclaredCargoEnvelopeWithoutStagingAndPreservesOriginalBytes(int recordVersion, int minimumReader)
        {
            var state = State(true, out _); byte[] original = VersionedSaveRecordCodec.Encode(recordVersion, minimumReader, Entries(state));
            var before = (byte[])original.Clone(); var binding = new Binding(state.GetRegistrations()); binding.Read(original);
            Assert.IsTrue(binding.Prepared.Blocked); Assert.IsTrue(binding.Prepared.MayContainCargo); Assert.IsNull(binding.Prepared.State);
            StringAssert.Contains(binding.Prepared.Reason, "minimum reader 2");
            Assert.IsTrue(binding.Handle.KeepsLoadedRecord);
            CollectionAssert.AreEqual(before, binding.SaveCurrent()); CollectionAssert.AreEqual(before, original);
            Assert.AreEqual(0, binding.Captures, "Rejected cargo must never be rewritten from an empty/new candidate.");
            Assert.IsTrue(NativeStorageRuntime.CargoSaveCheckpointRequired(true,
                binding.Prepared.Blocked && binding.Prepared.MayContainCargo, null, binding.Prepared.State));
        }
        [TestMethod]
        [DataRow(1, 1)]
        [DataRow(2, 1)]
        [DataRow(5, 1)]
        public void LegacyPayloadAndFutureCompatibleEnvelopeRetainTheirExistingLoadBehavior(int recordVersion, int minimumReader)
        {
            var state = State(false, out _); var binding = new Binding(state.GetRegistrations());
            binding.Read(VersionedSaveRecordCodec.Encode(recordVersion, minimumReader, Entries(state)));
            Assert.IsFalse(binding.Prepared.Blocked); Assert.IsFalse(binding.Prepared.MayContainCargo);
            Assert.IsNotNull(binding.Prepared.State); Assert.IsFalse(binding.Prepared.State.HasCargoHistory);
            Assert.IsFalse(binding.Handle.KeepsLoadedRecord);
            Assert.IsFalse(NativeStorageRuntime.CargoSaveCheckpointRequired(true, false, binding.Prepared.State, null));
        }
        [TestMethod]
        [DataRow(2, 2)]
        [DataRow(5, 2)]
        public void CargoPayloadWithQualifiedReaderMetadataStagesOnlyTheValidatedOwner(int recordVersion, int minimumReader)
        {
            var state = State(true, out var good); var binding = new Binding(state.GetRegistrations());
            binding.Read(VersionedSaveRecordCodec.Encode(recordVersion, minimumReader, Entries(state)));
            Assert.IsFalse(binding.Prepared.Blocked); Assert.IsNotNull(binding.Prepared.State); Assert.IsTrue(binding.Prepared.State.HasCargoHistory);
            Assert.IsTrue(binding.Prepared.State.TryGetCargo(good.OwnerGuid, 1, out var lot)); Assert.AreEqual(8, lot.Remaining);
            Assert.IsFalse(binding.Handle.KeepsLoadedRecord);
        }
        [TestMethod]
        public void MalformedProvablyLegacyStoresKeepOriginalSourceWithoutActivatingNewCargoSavePolicy()
        {
            var state = State(false, out _); var entries = Entries(state);
            // Keep the valid stores magic/schema-1 header, but truncate the old physical body.
            // This pair is invalid, yet it provably contains no schema-2 cargo tail.
            byte[] corrupt = new byte[entries["stores"].Length - 1]; Array.Copy(entries["stores"], corrupt, corrupt.Length); entries["stores"] = corrupt;
            byte[] original = VersionedSaveRecordCodec.Encode(1, 1, entries); var binding = new Binding(state.GetRegistrations()); binding.Read(original);
            Assert.IsTrue(binding.Prepared.Blocked); Assert.IsFalse(binding.Prepared.MayContainCargo); Assert.IsNull(binding.Prepared.State);
            Assert.IsTrue(binding.Handle.KeepsLoadedRecord); CollectionAssert.AreEqual(original, binding.SaveCurrent());
            Assert.IsFalse(NativeStorageRuntime.CargoSaveCheckpointRequired(true,
                binding.Prepared.Blocked && binding.Prepared.MayContainCargo, null, null));
        }
        [TestMethod]
        [DataRow("too-new")]
        [DataRow("unrecognized")]
        [DataRow("missing-stores")]
        public void PassiveRecordsThatCannotProveLegacySemanticsRemainConservativelyCargoUnknown(string kind)
        {
            var state = State(true, out _); var entries = Entries(state);
            byte[] original;
            if (kind == "unrecognized") original = new byte[] { 1, 2, 3 };
            else
            {
                if (kind == "missing-stores") entries.Remove("stores");
                original = VersionedSaveRecordCodec.Encode(kind == "too-new" ? 3 : 1, kind == "too-new" ? 3 : 1, entries);
            }
            var binding = new Binding(state.GetRegistrations()); binding.Read(original);
            Assert.IsTrue(binding.Prepared.Blocked); Assert.IsTrue(binding.Prepared.MayContainCargo); Assert.IsNull(binding.Prepared.State);
            Assert.IsTrue(binding.Handle.KeepsLoadedRecord); CollectionAssert.AreEqual(original, binding.SaveCurrent());
            Assert.IsTrue(NativeStorageRuntime.CargoSaveCheckpointRequired(true,
                binding.Prepared.Blocked && binding.Prepared.MayContainCargo, null, null));
        }
        // Compatibility boundary of the cargo save refusal: a save without the
        // APIShared.NativeStorage.v1 record (every save made without this service) and a
        // process in which no consumer registered a storage good never require it.
        [TestMethod]
        public void SavesWithoutAStorageRecordNeverRequireTheCargoCheckpoint()
        {
            var state = State(false, out _); var binding = new Binding(state.GetRegistrations());
            binding.Read(null);
            Assert.IsFalse(binding.Prepared.Blocked); Assert.IsFalse(binding.Prepared.MayContainCargo);
            Assert.IsNotNull(binding.Prepared.State); Assert.IsFalse(binding.Prepared.State.HasCargoHistory);
            Assert.IsFalse(binding.Handle.KeepsLoadedRecord);
            Assert.IsFalse(NativeStorageRuntime.CargoSaveCheckpointRequired(true,
                binding.Prepared.Blocked && binding.Prepared.MayContainCargo, binding.Prepared.State, null));
            var history = State(true, out _);
            Assert.IsFalse(NativeStorageRuntime.CargoSaveCheckpointRequired(false, true, history, history),
                "Without a registered storage good the service never initializes and adds no save demand.");
        }
        [TestMethod]
        public void ANewNoRecordWorldClearsThePreviousPassiveClassification()
        {
            var state = State(true, out _); var binding = new Binding(state.GetRegistrations());
            binding.Read(new byte[] { 1, 2, 3 }); Assert.IsTrue(binding.Prepared.Blocked); Assert.IsTrue(binding.Prepared.MayContainCargo);
            binding.Read(null); Assert.IsFalse(binding.Prepared.Blocked); Assert.IsFalse(binding.Prepared.MayContainCargo);
            Assert.IsNotNull(binding.Prepared.State); Assert.IsFalse(binding.Prepared.State.HasCargoHistory);
        }

        // This binds the actual Runtime.Prepare/Capture/Loaded methods to the actual registry.
        // Only mission metadata is published: no native cohort, game objects, hooks, gold or
        // building probes are initialized. Cargo-only fixture states have no physical rows.
        private sealed class RuntimeBinding : IDisposable
        {
            private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            private static readonly FieldInfo Published = typeof(MissionLifecycleService).GetField("published", BindingFlags.Static | BindingFlags.NonPublic);
            private readonly object previousPublished;
            private readonly MissionLifecycleService service;
            private readonly MissionLifecycleState lifecycle;
            private readonly MissionExecutionSession execution;
            private readonly FieldInfo executing;
            private MissionExecutionSession.Scope previousExecution;
            private bool inExecution;
            private MissionContext seed;
            internal readonly object Gate = new object();
            internal readonly NativeStorageRuntime Runtime;
            internal readonly VersionedSaveDataRegistry Registry;
            internal readonly VersionedSaveDataHandle Handle;
            internal readonly CustomGoodId Good;
            internal readonly StoragePool GoodPool;
            internal readonly NativeStoredGood StoredGood;
            internal NativeStorageRetirement Retirement;
            internal long Session;
            internal Func<VersionedSaveContext, byte[]> Save;
            private Action<byte[]> load;
            internal readonly Dictionary<string, Func<VersionedSaveContext, byte[]>> Saves =
                new Dictionary<string, Func<VersionedSaveContext, byte[]>>(StringComparer.Ordinal);
            internal readonly Dictionary<string, Action<byte[]>> Loads = new Dictionary<string, Action<byte[]>>(StringComparer.Ordinal);
            internal Action BeforePrepare;
            internal int Captures;
            internal NativeStorageState CurrentState => (NativeStorageState)typeof(NativeStorageRuntime).GetField("state", Fields).GetValue(Runtime);
            internal object BoundWorld => typeof(NativeStorageRuntime).GetField("boundWorld", Fields).GetValue(Runtime);
            internal object PreparedArchive => typeof(NativeStorageRuntime).GetField("preparedLoad", Fields).GetValue(Runtime);
            internal string StartupFailure => (string)typeof(NativeStorageRuntime).GetField("failure", Fields).GetValue(Runtime);

            internal RuntimeBinding(bool editorCreated, bool cargo = true, bool protectedStorage = false,
                Action<RuntimeBinding> configure = null, bool activate = true, Action<bool> demandSink = null, bool retirementOnly = false, Action<NativeStorageState, CustomGoodId> seedStock = null, bool checkpointAvailable = false,
                ArmoryStartupEffects armoryStartup = null, StoragePool goodPool = StoragePool.Granary,
                bool markManagedReady = true, Func<bool> capacityAvailable = null)
            {
                // Demand updates would write native fixture memory if a process-wide cohort
                // existed. Preserve it; do not clear/replace it to make this fixture run.
                Assert.IsNull(typeof(NativeStorageNativeRuntime).GetField("candidate", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null));
                Assert.IsFalse(GoodsWalletNative.Instance.IsReady);
                previousPublished = Published.GetValue(null);
                try
                {
                    service = (MissionLifecycleService)Activator.CreateInstance(typeof(MissionLifecycleService),
                        BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { null }, null);
                    lifecycle = (MissionLifecycleState)typeof(MissionLifecycleService).GetField("state", Fields).GetValue(service);
                    execution = (MissionExecutionSession)typeof(MissionLifecycleService).GetField("executionSession", Fields).GetValue(service);
                    executing = typeof(MissionLifecycleService).GetField("executing", Fields);
                    Published.SetValue(null, service);
                    Runtime = armoryStartup != null
                        ? armoryStartup.Create(() => checkpointAvailable)
                        : new NativeStorageRuntime(demandSink ?? (_ => { }), () => checkpointAvailable, capacityAvailable);
                    typeof(NativeStorageRuntime).GetField("engine", Fields).SetValue(Runtime, Gate);
                    typeof(NativeStorageRuntime).GetField("ready", Fields).SetValue(Runtime, true);
                    GoodPool = goodPool;
                    var stock = State(cargo, out Good, GoodPool);
                    seedStock?.Invoke(stock, Good);
                    if (!retirementOnly) Assert.IsFalse(stock.HasRows, "Ordinary fixture activation must never enter native building-probe reconciliation.");
                    else Assert.IsFalse(activate, "Retirement fixtures select staged state; they must not run ordinary native activation.");
                    var definitions = (List<NativeStorageGoodRegistration>)typeof(NativeStorageRuntime).GetField("definitions", Fields).GetValue(Runtime);
                    if (!retirementOnly) definitions.AddRange(stock.GetRegistrations());
                    StoredGood = new NativeStoredGood(Good, GoodPool);
                    if (!retirementOnly) typeof(NativeStorageRuntime).GetField("registeredHandles", Fields).SetValue(Runtime, new[] { StoredGood });
                    var capture = (VersionedSaveCapture)Delegate.CreateDelegate(typeof(VersionedSaveCapture), Runtime,
                        typeof(NativeStorageRuntime).GetMethod("Capture", Fields));
                    var prepared = (Action<VersionedSaveLoad>)Delegate.CreateDelegate(typeof(Action<VersionedSaveLoad>), Runtime,
                        typeof(NativeStorageRuntime).GetMethod("Prepare", Fields));
                    var loaded = (Action<VersionedSaveLoad>)Delegate.CreateDelegate(typeof(Action<VersionedSaveLoad>), Runtime,
                        typeof(NativeStorageRuntime).GetMethod("Loaded", Fields));
                    Registry = new VersionedSaveDataRegistry((id, save, read) =>
                    {
                        Saves.Add(id, save); Loads.Add(id, read);
                        if (id == "causal-storage") { Save = save; load = read; }
                        return true;
                    }, _ => { }, _ => { });
                    var registration = new VersionedSaveDataRegistration("causal.storage", "causal-storage", protectedStorage ? 5 : 4, 1,
                        protectedStorage ? new[] { "ledger", "stores", NativeStorageProductionSave.CriticalMarkerEntry } : new[] { "ledger", "stores" },
                        writer => { Captures++; return capture(writer); }, loaded)
                        { Scope = VersionedSaveScope.SaveGamesAndMaps, SimulationRelevant = protectedStorage || retirementOnly, Prepared = prepared,
                          PassiveVersions = new[] { protectedStorage ? 4 : 3 } };   // as the actual descriptor (#196)
                    Assert.IsTrue(Registry.TryRegister(registration, out Handle, out string reason), reason);
                    typeof(NativeStorageRuntime).GetField("saveHandle", Fields).SetValue(Runtime, Handle);
                    if (protectedStorage)
                    {
                        Assert.IsTrue(Registry.TryTrackPreparedSource(registration.OwnerGuid, Handle, out var source, out reason), reason);
                        Assert.IsTrue(Registry.TryEnrollCriticalSource(source, NativeStorageProductionSave.CriticalMarkerEntry, 3,
                            out var enrollment, out reason), reason);
                        Assert.IsTrue(Registry.TryJoinNativeStorageCriticalSource(enrollment, out reason), reason);
                        typeof(NativeStorageRuntime).GetField("criticalPreparedSource", Fields).SetValue(Runtime, source);
                        Assert.IsTrue(Registry.TryObserveGeneration(Runtime.ImportGenerationChanged, out reason), reason);
                    }
                    if (retirementOnly)
                    {
                        // Bind the genuine persistence callbacks/registry to controlled mission
                        // metadata. Native startup/layout/hook installation is deliberately absent.
                        // Field injection is the existing fixture's backend seam, not a public
                        // startup qualification or a substitute for native building proof.
                        VersionedSavePreparedSource source;
                        if (protectedStorage) source = (VersionedSavePreparedSource)typeof(NativeStorageRuntime).GetField("criticalPreparedSource", Fields).GetValue(Runtime);
                        else
                        {
                            Assert.IsTrue(Registry.TryTrackPreparedSource(registration.OwnerGuid, Handle, out source, out reason), reason);
                            typeof(NativeStorageRuntime).GetField("retirementPreparedSource", Fields).SetValue(Runtime, source);
                            Assert.IsTrue(Registry.TryObserveGeneration(Runtime.ImportGenerationChanged, out reason), reason);
                        }
                        Assert.IsTrue(Registry.TryTrackStorageRetirementCaptures(source, out reason), reason);
                        typeof(NativeStorageRuntime).GetField("ready", Fields).SetValue(Runtime, false);
                        typeof(NativeStorageRuntime).GetField("persistenceReady", Fields).SetValue(Runtime, true);
                        typeof(NativeStorageRuntime).GetField("retirementOnlyStartup", Fields).SetValue(Runtime, true);
                        typeof(NativeStorageRuntime).GetField("retirementTracking", Fields).SetValue(Runtime, true);
                        typeof(NativeStorageRuntime).GetField("retirementCriticalJoined", Fields).SetValue(Runtime, protectedStorage);
                        typeof(NativeStorageRuntime).GetField("criticalEnrollmentRequested", Fields).SetValue(Runtime, protectedStorage);
                        Retirement = new NativeStorageRetirement(Runtime, Good);
                        var declared = (Dictionary<CustomGoodId, NativeStorageRetirement>)typeof(NativeStorageRuntime).GetField("retirements", Fields).GetValue(Runtime);
                        declared.Add(Good, Retirement);
                    }
                    configure?.Invoke(this);
                    Begin(editorCreated ? MissionStartKind.EditorCreated : MissionStartKind.LoadedSave);
                    lock (Gate)
                    {
                        if (editorCreated && activate)
                        {
                            // A real blank editor world has no archive callback. Exercise that
                            // actual fallback before seeding fixture-owned cargo on its state.
                            Assert.IsTrue(Runtime.TryGetStock(Good, 1, out _, out reason), reason);
                            if (cargo)
                            {
                                Assert.AreEqual(GoodsTransactionStatus.Applied,
                                    CurrentState.PrepareCreateCargo(Good, 1, 1, 8, out var plan, out _, out reason), reason);
                                using (plan) plan.Publish();
                            }
                        }
                        else if (!editorCreated)
                        {
                            int version = Math.Max(2, stock.RecordVersion);   // the stockpile section needs 4/4
                            Read(VersionedSaveRecordCodec.Encode(version, version, Entries(stock)), Session);
                        }
                        if (activate) Assert.IsTrue(Runtime.TryGetStock(Good, 1, out _, out reason), reason);
                    }
                    if (markManagedReady) Ready();
                }
                catch
                {
                    if (inExecution) execution.Restore(previousExecution);
                    Published.SetValue(null, previousPublished);
                    throw;
                }
            }

            internal void Begin(MissionStartKind kind)
            {
                Assert.IsFalse(inExecution);
                bool editor = kind == MissionStartKind.EditorCreated || kind == MissionStartKind.EditorLoaded;
                var mode = FixtureMode(editor, false);
                seed = new MissionContext(0, kind, mode, editor ? "editor.map" : "mission.sav", "fixture", false, 160, 1, 1);
                previousExecution = execution.Enter(lifecycle); inExecution = true;
                object operation = Activator.CreateInstance(typeof(MissionLifecycleService).GetNestedType("Operation", BindingFlags.NonPublic), true);
                executing.SetValue(service, operation);
                Session = lifecycle.Begin(seed);
                operation.GetType().GetField("Id", Fields).SetValue(operation, Session);
                lifecycle.CompleteNativeLoad(Session, true);
                Assert.AreEqual(Session, MissionLifecycleService.ExecutingSessionId);
            }

            internal void Ready()
            {
                lifecycle.Ready(Session, seed);
                execution.Restore(previousExecution); inExecution = false;
                executing.SetValue(service, null);
                Assert.AreEqual(0L, MissionLifecycleService.ExecutingSessionId);
            }

            internal void Unload()
            {
                lifecycle.End(MissionEndReason.Unloaded);
                Registry.Unload();
            }

            private static GameModeSnapshot FixtureMode(bool editor, bool multiplayer) =>
                new GameModeSnapshot(multiplayer, false, false, false, editor, false, true, false, false,
                    false, false, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                    editor ? GameModeKind.MapEditor : GameModeKind.CustomGame, GameModeLaunchVariant.Standard,
                    0, 0, 0, 0, 0, false);

            internal void RefreshMode(bool multiplayer)
            {
                object prior = MissionLifecycleService.NativeWorld;
                var context = lifecycle.Context.With(Session, FixtureMode(false, multiplayer));
                typeof(MissionLifecycleState).GetMethod("RefreshNativeClock", Fields).Invoke(lifecycle, new object[] { context });
                Assert.AreSame(prior, MissionLifecycleService.NativeWorld);
            }

            internal void RefreshMetadata()
            {
                object prior = MissionLifecycleService.NativeWorld;
                typeof(MissionLifecycleState).GetMethod("RefreshNativeClock", Fields).Invoke(lifecycle, new object[] { lifecycle.Context });
                Assert.AreSame(prior, MissionLifecycleService.NativeWorld);
            }

            internal void FailInitialization(string reason)
            {
                lock (Gate)
                {
                    typeof(NativeStorageRuntime).GetField("ready", Fields).SetValue(Runtime, false);
                    typeof(NativeStorageRuntime).GetField("failure", Fields).SetValue(Runtime, reason);
                }
            }

            internal void Read(byte[] record, long session, VersionedSaveLoadSource source = VersionedSaveLoadSource.SaveGame)
            {
                Registry.BeginLoad(source, "causal.sav", session);
                if (record != null) load(record);
                BeforePrepare?.Invoke();
                Registry.PrepareLoad(); Registry.EndLoad();
            }
            internal byte[] SaveCurrent() => Save(new VersionedSaveContext(true, false, "causal.sav"));
            public void Dispose()
            {
                try { if (inExecution) execution.Restore(previousExecution); }
                finally { Published.SetValue(null, previousPublished); }
            }
        }

        [TestMethod]
        [DataRow(false, false, false)]
        [DataRow(false, false, true)]
        [DataRow(false, true, false)]
        [DataRow(false, true, true)]
        [DataRow(true, false, false)]
        [DataRow(true, false, true)]
        [DataRow(true, true, false)]
        [DataRow(true, true, true)]
        public void UnassociatedArchiveCannotBorrowReadyWorldOrEraseItsStock(bool wrongPositive, bool noRecord, bool editorCreated)
        {
            using (var fixture = new RuntimeBinding(editorCreated))
            lock (fixture.Gate)
            {
                NativeStorageState prior = fixture.CurrentState;
                prior.Capture(out byte[] ledger, out byte[] stores);
                byte[] incoming = noRecord ? null : VersionedSaveRecordCodec.Encode(1, 1, Entries(State(false, out _)));
                fixture.Read(incoming, wrongPositive ? fixture.Session + 1 : 0);
                fixture.RefreshMetadata();
                Assert.IsFalse(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out _),
                    "An unassociated archive must not borrow ReadyB's global ID, including its blank-editor fallback.");
                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
                Assert.IsFalse(fixture.Runtime.TryGetSequence(fixture.Good.OwnerGuid, out _, out _));
                Assert.IsFalse(fixture.Runtime.TryExchange(fixture.StoredGood,
                    new NativeStorageSnapshot(MissionLifecycleService.NativeWorld, default, 0), 1, 1, 0, out _, out _));
                Assert.ThrowsExactly<InvalidDataException>(() => fixture.Runtime.FreezeProductionSave());
                Assert.IsTrue(fixture.Runtime.HasExternalCargoSaveDemand,
                    "Unknown association, even NoRecord, must retain the protected-save requirement.");
                Assert.AreSame(prior, fixture.CurrentState);
                prior.Capture(out byte[] afterLedger, out byte[] afterStores);
                CollectionAssert.AreEqual(ledger, afterLedger); CollectionAssert.AreEqual(stores, afterStores);
                if (noRecord)
                {
                    // Failed preparation retains passive-save policy even when the original record is absent.
                    Assert.IsTrue(fixture.Handle.KeepsLoadedRecord);
                    Assert.IsNull(fixture.SaveCurrent());
                    Assert.AreEqual(VersionedSaveWriteStatus.NotWritten, fixture.Handle.LastWriteStatus);
                }
                else
                {
                    Assert.IsTrue(fixture.Handle.KeepsLoadedRecord);
                    CollectionAssert.AreEqual(incoming, fixture.SaveCurrent());
                }
            }
        }

        [TestMethod]
        public void UnassociatedNoRecordRetainsProtectedSaveDemandEvenWithoutPriorCargo()
        {
            using (var fixture = new RuntimeBinding(true, false))
            lock (fixture.Gate)
            {
                Assert.IsFalse(fixture.Runtime.HasExternalCargoSaveDemand);
                NativeStorageState prior = fixture.CurrentState;
                fixture.Read(null, 0);
                Assert.IsTrue(fixture.Runtime.HasExternalCargoSaveDemand);
                Assert.IsFalse(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out _));
                Assert.AreSame(prior, fixture.CurrentState);
                Assert.IsNull(fixture.SaveCurrent());
                Assert.ThrowsExactly<InvalidDataException>(() => fixture.Runtime.FreezeProductionSave());
            }
        }

        [TestMethod]
        [DataRow(false, false, false)]
        [DataRow(false, true, false)]
        [DataRow(true, false, false)]
        [DataRow(true, true, false)]
        [DataRow(false, false, true)]
        [DataRow(false, true, true)]
        public void MatchingExecutingArchiveRetainsNormalSaveAndNewMapNoRecordBehavior(bool newMap, bool noRecord, bool editorMap)
        {
            using (var fixture = new RuntimeBinding(false))
            lock (fixture.Gate)
            {
                fixture.Begin(editorMap ? MissionStartKind.EditorLoaded :
                    newMap ? MissionStartKind.NewGame : MissionStartKind.LoadedSave);
                byte[] incoming = noRecord ? null : VersionedSaveRecordCodec.Encode(2, 2, Entries(State(true, out _)));
                fixture.Read(incoming, fixture.Session, editorMap ? VersionedSaveLoadSource.EditorMap :
                    newMap ? VersionedSaveLoadSource.MapToPlay : VersionedSaveLoadSource.SaveGame);
                Assert.IsTrue(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out string reason), reason);
                Assert.IsTrue(fixture.Runtime.IsCurrentWorldReady);
                Assert.AreEqual(!noRecord, fixture.CurrentState.HasCargoHistory);
                Assert.IsFalse(fixture.Handle.KeepsLoadedRecord);
                fixture.Ready();
                Assert.IsNotNull(fixture.SaveCurrent());
                Assert.AreEqual(VersionedSaveWriteStatus.Written, fixture.Handle.LastWriteStatus);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ANewExplicitBlankEditorWorldCanRecoverAfterAnUnassociatedArchive(bool noRecord)
        {
            using (var fixture = new RuntimeBinding(true))
            lock (fixture.Gate)
            {
                byte[] incoming = noRecord ? null : VersionedSaveRecordCodec.Encode(1, 1, Entries(State(false, out _)));
                fixture.Read(incoming, 0);
                Assert.IsFalse(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out _));
                object blocked = MissionLifecycleService.NativeWorld;
                fixture.Registry.Unload(); // Actual unload outside the closed archive drops its passive bytes.
                fixture.Begin(MissionStartKind.EditorCreated);
                Assert.AreNotSame(blocked, MissionLifecycleService.NativeWorld);
                Assert.IsTrue(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out string reason), reason);
                Assert.IsTrue(fixture.Runtime.IsCurrentWorldReady);
                Assert.IsFalse(fixture.CurrentState.HasCargoHistory);
                fixture.Ready();
                Assert.IsFalse(fixture.Handle.KeepsLoadedRecord);
                Assert.IsNotNull(fixture.SaveCurrent());
            }
        }

        [TestMethod]
        [DataRow("restored")]
        [DataRow("corrupt")]
        [DataRow("unassociated-absence")]
        public void FailedInitializationRetainsOriginalArchiveAndStateUntilExactlyAssociatedAbsence(string kind)
        {
            const string failure = "controlled storage initialization failure";
            using (var fixture = new RuntimeBinding(false))
            lock (fixture.Gate)
            {
                NativeStorageState prior = fixture.CurrentState;
                prior.Capture(out byte[] ledger, out byte[] stores);
                object boundWorld = fixture.BoundWorld, preparedArchive = fixture.PreparedArchive;
                fixture.FailInitialization(failure);
                fixture.Begin(MissionStartKind.LoadedSave);
                byte[] incoming = null;
                if (kind != "unassociated-absence")
                {
                    // Readable legacy data is still a record, not proof of an empty world.
                    incoming = VersionedSaveRecordCodec.Encode(1, 1, Entries(State(false, out _)));
                    if (kind == "corrupt") Array.Resize(ref incoming, incoming.Length - 1);
                }
                fixture.Read(incoming, kind == "unassociated-absence" ? 0 : fixture.Session);
                Assert.IsTrue(fixture.Runtime.HasUnreadyArchiveSaveDemand);
                Assert.IsTrue(fixture.Handle.KeepsLoadedRecord);
                Assert.AreEqual(failure, fixture.StartupFailure);
                Assert.AreSame(prior, fixture.CurrentState); Assert.AreSame(boundWorld, fixture.BoundWorld);
                Assert.AreSame(preparedArchive, fixture.PreparedArchive);
                prior.Capture(out byte[] afterLedger, out byte[] afterStores);
                CollectionAssert.AreEqual(ledger, afterLedger); CollectionAssert.AreEqual(stores, afterStores);
                Assert.IsFalse(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out _));
                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
                Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Runtime.FreezeProductionSave());
                if (incoming == null)
                {
                    Assert.IsNull(fixture.SaveCurrent());
                    Assert.AreEqual(VersionedSaveWriteStatus.NotWritten, fixture.Handle.LastWriteStatus);
                }
                else
                {
                    CollectionAssert.AreEqual(incoming, fixture.SaveCurrent());
                    Assert.AreEqual(VersionedSaveWriteStatus.KeptLoadedRecord, fixture.Handle.LastWriteStatus);
                }
                Assert.AreEqual(0, fixture.Captures);

                fixture.Ready();
                fixture.Begin(MissionStartKind.LoadedSave);
                fixture.Read(null, fixture.Session);
                Assert.IsFalse(fixture.Runtime.HasUnreadyArchiveSaveDemand,
                    "Only new absence associated with the actual executing attempt clears protection demand.");
                Assert.AreEqual(failure, fixture.StartupFailure);
                Assert.AreSame(prior, fixture.CurrentState); Assert.AreSame(boundWorld, fixture.BoundWorld);
                Assert.AreSame(preparedArchive, fixture.PreparedArchive);
                Assert.IsTrue(fixture.Handle.KeepsLoadedRecord);
                Assert.IsNull(fixture.SaveCurrent());
                Assert.AreEqual(VersionedSaveWriteStatus.NotWritten, fixture.Handle.LastWriteStatus);
                Assert.AreEqual(0, fixture.Captures);
                Assert.IsFalse(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out _));
                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
                fixture.Ready();
            }
        }

        [TestMethod]
        public void FailedInitializationAbsenceWithoutExecutingScopeRemainsProtectedOutsideTheEngineMonitor()
        {
            const string failure = "controlled unready storage owner";
            using (var fixture = new RuntimeBinding(true, false))
            {
                NativeStorageState prior = fixture.CurrentState;
                fixture.FailInitialization(failure);
                Assert.AreEqual(0L, MissionLifecycleService.ExecutingSessionId);
                Assert.IsFalse(System.Threading.Monitor.IsEntered(fixture.Gate));
                fixture.Read(null, fixture.Session);
                Assert.IsFalse(System.Threading.Monitor.IsEntered(fixture.Gate));
                Assert.IsTrue(fixture.Runtime.HasUnreadyArchiveSaveDemand,
                    "A ready-world ID cannot replace missing execution provenance in the failed owner.");
                Assert.IsTrue(fixture.Handle.KeepsLoadedRecord);
                Assert.AreSame(prior, fixture.CurrentState); Assert.AreEqual(failure, fixture.StartupFailure);
                Assert.IsNull(fixture.SaveCurrent());
                Assert.AreEqual(VersionedSaveWriteStatus.NotWritten, fixture.Handle.LastWriteStatus);
                Assert.AreEqual(0, fixture.Captures);
                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void FailedInitializationClassificationRequiresExactExecutionAndRecordAbsence(bool associated)
        {
            const long session = 77;
            foreach (var status in new[] { VersionedSaveLoadStatus.NoRecord, VersionedSaveLoadStatus.OutOfScope,
                VersionedSaveLoadStatus.Restored, VersionedSaveLoadStatus.Corrupt, VersionedSaveLoadStatus.TooNew,
                VersionedSaveLoadStatus.Unrecognized, VersionedSaveLoadStatus.MigrationFailed })
            {
                var load = new VersionedSaveLoad(status, VersionedSaveLoadSource.SaveGame, "classification.sav",
                    0, 0, null, 0, string.Empty, null, session);
                bool expected = !associated || (status != VersionedSaveLoadStatus.NoRecord && status != VersionedSaveLoadStatus.OutOfScope);
                Assert.AreEqual(expected, NativeStorageRuntime.FailedInitializationRequiresProtection(load, associated ? session : 0), status.ToString());
                Assert.IsTrue(NativeStorageRuntime.FailedInitializationRequiresProtection(load, session + 1));
            }
            Assert.IsTrue(NativeStorageRuntime.FailedInitializationRequiresProtection(null, session));
            var unknown = new VersionedSaveLoad(VersionedSaveLoadStatus.NoRecord, VersionedSaveLoadSource.SaveGame,
                "classification.sav", 0, 0, null, 0, string.Empty);
            Assert.IsTrue(NativeStorageRuntime.FailedInitializationRequiresProtection(unknown, session));
        }

        [TestMethod]
        public void SingleStorageRetryDoesNotEvictItsOwnRetainedReceipt()
        {
            using (var fixture = new RuntimeBinding(false, cargo: false))
            lock (fixture.Gate)
            {
                const StoragePool pool = StoragePool.Granary;
                int capacity = NativeStorageState.PoolCapacity(pool);
                var first = new NativeStorageProbe(true, 10, 100, 1, pool, 0, capacity);
                var other = new NativeStorageProbe(true, 11, 101, 1, pool, 0, capacity);
                var original = new NativeStorageSnapshot(fixture.BoundWorld, first, 0);
                var replacement = new NativeStorageSnapshot(fixture.BoundWorld, other, 0);
                var wallet = new ReceiptWallet(fixture.Gate, fixture.BoundWorld);
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(NativeStorageRuntime).GetField("exchanges", fields)
                    .SetValue(fixture.Runtime, new NativeStorageExchangeEngine(wallet));
                int probes = 0;
                typeof(NativeStorageRuntime).GetField("readProbe", fields)
                    .SetValue(fixture.Runtime, (Func<int, NativeStorageProbe>)(slot =>
                    { probes++; return slot == other.Slot ? other : default; }));

                var state = fixture.CurrentState;
                // Fill the real bounded journal. Reconciling the lost first store consumes
                // the next sequence and evicts the first operation despite the exact retry.
                Assert.AreEqual(GoodsTransactionStatus.Applied,
                    state.PrepareExchange(fixture.Good, 1, first, 1, -5, out var initial, out string reason), reason);
                using (initial) initial.Publish();
                for (int sequence = 2; sequence <= 1024; sequence++)
                {
                    int delta = sequence % 2 == 0 ? 1 : -1;
                    Assert.AreEqual(GoodsTransactionStatus.Applied,
                        state.PrepareExchange(fixture.Good, sequence, other, delta, 0, out var fill, out reason), reason);
                    using (fill) fill.Publish();
                }
                state.Capture(out byte[] beforeLedger, out byte[] beforeStores);

                Assert.IsTrue(fixture.Runtime.TryExchange(fixture.StoredGood, original, 1, 1, -5, out var status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsFalse(fixture.Runtime.TryExchange(fixture.StoredGood, original, 1, 1, -6, out status, out reason));
                Assert.AreEqual(GoodsTransactionStatus.Conflict, status);
                Assert.IsFalse(fixture.Runtime.TryExchange(fixture.StoredGood, original, 1, 2, -5, out status, out reason));
                Assert.AreEqual(GoodsTransactionStatus.Conflict, status);
                Assert.IsFalse(fixture.Runtime.TryExchange(fixture.StoredGood, replacement, 1, 1, -5, out status, out reason));
                Assert.AreEqual(GoodsTransactionStatus.Conflict, status);
                Assert.AreEqual(0, probes);
                Assert.AreEqual(0, wallet.Reads);
                Assert.AreSame(state, fixture.CurrentState);
                state.Capture(out byte[] afterLedger, out byte[] afterStores);
                CollectionAssert.AreEqual(beforeLedger, afterLedger);
                CollectionAssert.AreEqual(beforeStores, afterStores);

                Assert.IsTrue(fixture.Runtime.TryGetSequence(fixture.Good.OwnerGuid, out long currentSequence, out reason), reason);
                Assert.AreEqual(1025L, currentSequence);
                Assert.IsTrue(probes > 0);
                int reconciledProbes = probes;
                Assert.IsFalse(fixture.Runtime.TryExchange(fixture.StoredGood, original, 1, 1, -5, out status, out reason));
                Assert.AreEqual(GoodsTransactionStatus.ExpiredOperation, status);
                Assert.AreEqual(reconciledProbes, probes);
                Assert.AreEqual(0, wallet.Reads);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ActualRegistrationDeclaresReaderFourAndRequiresExplicitProtectedMetadata(bool critical)
        {
            using (var fixture = new RuntimeBinding(false))
            lock (fixture.Gate)
            {
                var registration = fixture.Runtime.CreateSaveRegistration(critical);
                Assert.AreEqual(APISharedPlugin.PluginGuid, registration.OwnerGuid);
                Assert.AreEqual(NativeStorageProductionSave.RecordIdentifier, registration.SaveDataIdentifier);
                // #196: the stockpile section is record 4/4, with protection 5/5.
                Assert.AreEqual(critical ? 5 : 4, registration.CurrentVersion);
                Assert.AreEqual(1, registration.MinimumReaderVersion);
                CollectionAssert.AreEquivalent(critical ? new[] { "ledger", "stores", NativeStorageProductionSave.CriticalMarkerEntry } :
                    new[] { "ledger", "stores" }, new List<string>(registration.KnownEntries));
                Assert.AreEqual(VersionedSaveScope.SaveGamesAndMaps, registration.Scope);
                Assert.IsTrue(registration.SimulationRelevant);
                Assert.IsNotNull(registration.Prepared); Assert.IsNotNull(registration.Capture); Assert.IsNotNull(registration.Loaded);
                if (!critical)
                {
                    Func<VersionedSaveContext, byte[]> save = null;
                    Action<byte[]> deliver = null;
                    var registry = new VersionedSaveDataRegistry((id, capture, load) =>
                    {
                        save = capture; deliver = load; return true;
                    }, ignored => { }, ignored => { });
                    Assert.IsTrue(registry.TryRegister(registration, out var handle, out string reason), reason);
                    var context = new VersionedSaveContext(true, false, "ordinary.sav");
                    byte[] before = VersionedSaveRecordCodec.Encode(2, 2, Entries(fixture.CurrentState));
                    byte[] written = save(context);
                    CollectionAssert.AreEqual(before, written);
                    Assert.AreEqual(VersionedSaveWriteStatus.Written, handle.LastWriteStatus);
                    Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, VersionedSaveRecordCodec.Decode(written, 2).Status);
                    Assert.IsFalse(registry.HasCriticalWriterDemand);

                    fixture.Begin(MissionStartKind.LoadedSave);
                    registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "ordinary.sav", fixture.Session);
                    deliver(written); registry.PrepareLoad(); registry.EndLoad();
                    Assert.IsTrue(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out reason), reason);
                    Assert.IsTrue(fixture.Runtime.IsCurrentWorldReady);
                    Assert.IsFalse(handle.KeepsLoadedRecord);
                    fixture.Ready();
                    CollectionAssert.AreEqual(before, save(context));
                    Assert.AreEqual(VersionedSaveWriteStatus.Written, handle.LastWriteStatus);
                }
                // The opt-in row checks the actual descriptor, not enrollment,
                // multiplayer repair, a protected native freeze or native saving.
            }
        }

        // The protection rule in the single-schema format: the actual unenrolled descriptor
        // (reader 4, protected 3 passive) reports a protected-3 record TooNew, even when its
        // stores carry the stockpile section. No activation; the original bytes are written back unchanged.
        [TestMethod]
        public void UnenrolledReaderTwoKeepsAProtectedThreeRecordPassive()
        {
            using (var fixture = new RuntimeBinding(false))
            lock (fixture.Gate)
            {
                Func<VersionedSaveContext, byte[]> save = null;
                Action<byte[]> deliver = null;
                var registry = new VersionedSaveDataRegistry((id, capture, load) =>
                {
                    save = capture; deliver = load; return true;
                }, ignored => { }, ignored => { });
                Assert.IsTrue(registry.TryRegister(fixture.Runtime.CreateSaveRegistration(false), out var handle, out string reason), reason);
                var withStockpile = State(true, out _);
                Assert.IsTrue(withStockpile.TryRegisterStockpile(new CustomGoodId("stockpile.owner", "wax"), 48, out reason), reason);
                var entries = Entries(withStockpile);
                entries[NativeStorageProductionSave.CriticalMarkerEntry] = new byte[] { 0x43, 0x43, 0x48, 0x31 };
                byte[] protectedRecord = VersionedSaveRecordCodec.Encode(3, 3, entries);
                fixture.Begin(MissionStartKind.LoadedSave);
                registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "protected.sav", fixture.Session);
                deliver(protectedRecord); registry.PrepareLoad(); registry.EndLoad();
                Assert.IsTrue(handle.KeepsLoadedRecord, "The protected record must keep its original bytes.");
                Assert.IsFalse(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out reason), "The protected record must not activate.");
                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
                fixture.Ready();
                CollectionAssert.AreEqual(protectedRecord, save(new VersionedSaveContext(true, false, "protected.sav")));
            }
        }
    }
}
