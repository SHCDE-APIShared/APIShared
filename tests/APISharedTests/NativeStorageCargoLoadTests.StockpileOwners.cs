using System;
using System.Collections.Generic;
using APIShared;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    // Regression for an ordinary stockpile save made before a mod switched NativeStorage to its
    // protected registration. Synthetic goods from two mod owners: two with physical stock on
    // claimed stockpile sectors and one registered but empty. Under the protected registration
    // the ordinary 4/4 record stays passive and a save of that refused world writes the original
    // bytes back. The ordinary registration still restores both quantities and both sector claims.
    // A protected 5/5 record goes through two protected loads as the control. Sector access is the
    // recording double from NativeStorageCargoLoadTests.Stockpile.cs.
    public sealed partial class NativeStorageCargoLoadTests
    {
        private static readonly CustomGoodId OwnerAWax = new CustomGoodId("owner.a", "wax");
        private static readonly CustomGoodId OwnerBCloth = new CustomGoodId("owner.b", "cloth");
        private static readonly CustomGoodId OwnerBDye = new CustomGoodId("owner.b", "dye");

        private static RecordingSectors TwoOwnerSectors()
        {
            var sectors = new RecordingSectors();
            sectors.Sectors[5] = PadMarker(5);
            sectors.Sectors[6] = PadMarker(6);
            return sectors;
        }

        private static void ClaimSector(NativeStorageState stock, CustomGoodId good, int slot, int quantity)
        {
            Assert.AreEqual(GoodsTransactionStatus.Applied, stock.PrepareStockpileExchange(good, slot,
                StockpileProbe.FromCounters(slot, (uint)(slot * 10), 1, new int[25], 0, 0, 0, 0), quantity, 0,
                out var plan, out string reason), reason);
            using (plan) plan.Publish();
        }

        // Owner A: wax, 7 units on sector 5. Owner B: cloth, 3 units on sector 6, and dye registered without stock.
        private static Action<NativeStorageState, CustomGoodId> SeedTwoOwners(bool claim) => (stock, _) =>
        {
            foreach (var good in new[] { OwnerAWax, OwnerBCloth, OwnerBDye })
                Assert.IsTrue(stock.TryRegisterStockpile(good, 48, out string reason), reason);
            if (!claim) return;
            ClaimSector(stock, OwnerAWax, 5, 7);
            ClaimSector(stock, OwnerBCloth, 6, 3);
        };

        private static Action<RuntimeBinding> InstallTwoOwners(RecordingSectors sectors, List<NativeStockpileGood> handles) => fixture =>
        {
            foreach (var good in new[] { OwnerAWax, OwnerBCloth, OwnerBDye })
                handles.Add(new NativeStockpileGood(good, 48, StockpileMarker.PadVisualCode));
            typeof(NativeStorageRuntime).GetField("stockpileHandles", RuntimeFields).SetValue(fixture.Runtime, handles.ToArray());
            typeof(NativeStorageRuntime).GetField("stockpileCohortInstalled", RuntimeFields).SetValue(fixture.Runtime, true);
            fixture.Runtime.StockpileCohortAvailable = () => true;
            fixture.Runtime.StockpileAccess = sectors;
        };

        // The ordinary 4/4 record exactly as RuntimeBinding hands it to the registry.
        private static byte[] OrdinaryTwoOwnerRecord()
        {
            var stock = State(false, out var good);
            SeedTwoOwners(true)(stock, good);
            Assert.AreEqual(4, stock.RecordVersion);
            return VersionedSaveRecordCodec.Encode(4, 4, Entries(stock));
        }

        private static void AssertTwoOwnerStock(RuntimeBinding fixture, List<NativeStockpileGood> handles)
        {
            int[] expected = { 7, 3, 0 };
            for (int i = 0; i < handles.Count; i++)
            {
                Assert.IsTrue(fixture.Runtime.TryGetStockpileStock(handles[i], 1, out var balance, out string reason), reason);
                Assert.AreEqual(expected[i], balance.Quantity, "good " + i);
            }
            var claims = fixture.CurrentState.GetStockpileClaims();
            Assert.AreEqual(2, claims.Length, "Both sector claims survive; the empty good claims nothing.");
            Assert.IsTrue(fixture.CurrentState.TryGetStockpileClaim(5, out var wax));
            Assert.AreEqual(OwnerAWax, wax.Good); Assert.AreEqual(50u, wax.GlobalId); Assert.AreEqual(1, wax.Player); Assert.AreEqual(7, wax.Quantity);
            Assert.IsTrue(fixture.CurrentState.TryGetStockpileClaim(6, out var cloth));
            Assert.AreEqual(OwnerBCloth, cloth.Good); Assert.AreEqual(60u, cloth.GlobalId); Assert.AreEqual(1, cloth.Player); Assert.AreEqual(3, cloth.Quantity);
        }

        [TestMethod]
        public void OrdinaryTwoOwnerStockpileRecordSurvivesTheProtectedReaderAndRestoresUnderTheOrdinaryReader()
        {
            byte[] original = OrdinaryTwoOwnerRecord();
            byte[] kept;

            // 1. The protected registration refuses the ordinary 4/4 record and keeps it passive.
            var sectors = TwoOwnerSectors();
            var handles = new List<NativeStockpileGood>();
            using (var fixture = new RuntimeBinding(false, cargo: false, protectedStorage: true, activate: false,
                seedStock: SeedTwoOwners(true), configure: InstallTwoOwners(sectors, handles)))
            lock (fixture.Gate)
            {
                Assert.IsFalse(fixture.Runtime.TryGetStockpileStock(handles[0], 1, out _, out string reason));
                Assert.AreEqual("The original storage cohort record must remain passive.", reason);
                Assert.IsTrue(fixture.Handle.KeepsLoadedRecord);
                Assert.IsNull(fixture.BoundWorld);
                Assert.AreEqual(0, sectors.Calls.Count, "A refused world writes no marker.");

                // A save of the refused world writes the original record back, byte for byte.
                kept = fixture.SaveCurrent();
                CollectionAssert.AreEqual(original, kept);
                var decoded = VersionedSaveRecordCodec.Decode(kept, 4);
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, decoded.Status);
                Assert.AreEqual(4, decoded.RecordVersion); Assert.AreEqual(4, decoded.MinimumReaderVersion);
                CollectionAssert.AreEqual(new[] { "ledger", "stores" }, new List<string>(decoded.Entries.Names),
                    "The refused save gains no protection marker.");
            }

            // 2. The ordinary registration reopens the kept bytes with both quantities and both claims.
            sectors = TwoOwnerSectors();
            handles = new List<NativeStockpileGood>();
            using (var fixture = new RuntimeBinding(false, cargo: false, activate: false, markManagedReady: false,
                seedStock: SeedTwoOwners(false), configure: InstallTwoOwners(sectors, handles)))
            lock (fixture.Gate)
            {
                fixture.Ready();
                fixture.Unload();
                fixture.Begin(MissionStartKind.LoadedSave);
                fixture.Read(kept, fixture.Session);
                fixture.Ready();
                AssertTwoOwnerStock(fixture, handles);
                Assert.IsTrue(fixture.Runtime.IsCurrentWorldReady);
                Assert.IsFalse(fixture.Handle.KeepsLoadedRecord);
            }
        }

        private static byte[] CaptureProtected(RuntimeBinding fixture)
        {
            var context = new VersionedSaveContext(true, false, "causal.sav");
            using (var frame = fixture.Registry.BeginCriticalWriterFrame(context))
            using (var preparation = fixture.Registry.BeginParticipantPreparation(context))
            {
                fixture.Runtime.FreezeProductionSave(true);
                try
                {
                    // No other critical participant is joined here; the production save skips that step too.
                    Assert.IsTrue(preparation?.Prepare() ?? true);
                    frame.CompleteOwnedPreparation();
                    frame.PrepareOwnedCapture(context);
                    frame.Capture(context);
                    byte[] native = fixture.SaveCurrent();
                    Assert.IsTrue(frame.TryGetWrittenCapture(out _, out string reason), reason);
                    return native;
                }
                finally { fixture.Runtime.EndProductionSave(); }
            }
        }

        private static void AssertProtectedRecordFive(byte[] record)
        {
            Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.TooNew, VersionedSaveRecordCodec.Decode(record, 4).Status);
            var decoded = VersionedSaveRecordCodec.Decode(record, 5);
            Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, decoded.Status);
            Assert.AreEqual(5, decoded.RecordVersion); Assert.AreEqual(5, decoded.MinimumReaderVersion);
            Assert.IsTrue(decoded.Entries.TryGet(NativeStorageProductionSave.CriticalMarkerEntry, out _), "The protection marker is written.");
        }

        // Control: the same goods in a protected 5/5 record survive two protected loads.
        [TestMethod]
        public void ProtectedTwoOwnerStockpileRecordSurvivesTwoProtectedLoads()
        {
            var sectors = TwoOwnerSectors();
            var handles = new List<NativeStockpileGood>();
            using (var fixture = new RuntimeBinding(false, cargo: false, protectedStorage: true, activate: false,
                seedStock: SeedTwoOwners(false), configure: InstallTwoOwners(sectors, handles)))
            lock (fixture.Gate)
            {
                // An existing world without a storage record activates; then the two owners stock their sectors.
                fixture.Unload();
                fixture.Begin(MissionStartKind.LoadedSave);
                fixture.Read(null, fixture.Session);
                Assert.IsTrue(fixture.Runtime.TryGetStockpileStock(handles[0], 1, out _, out string reason), reason);
                fixture.Ready();
                ClaimSector(fixture.CurrentState, OwnerAWax, 5, 7);
                ClaimSector(fixture.CurrentState, OwnerBCloth, 6, 3);
                AssertTwoOwnerStock(fixture, handles);

                byte[] record = CaptureProtected(fixture);
                AssertProtectedRecordFive(record);

                for (int load = 1; load <= 2; load++)
                {
                    fixture.Unload();
                    fixture.Begin(MissionStartKind.LoadedSave);
                    fixture.Read(record, fixture.Session);
                    fixture.Ready();
                    Assert.IsFalse(fixture.Handle.KeepsLoadedRecord, "Protected load " + load + " restores its record.");
                    AssertTwoOwnerStock(fixture, handles);
                    Assert.IsTrue(fixture.Runtime.IsCurrentWorldReady);
                    record = CaptureProtected(fixture);
                    AssertProtectedRecordFive(record);
                }
            }
        }
    }
}
