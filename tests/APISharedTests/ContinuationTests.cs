using APIShared;
using APIShared.Savegames;
using System.Collections.Generic;
using System.Linq;
using System;
using System.IO;
using APIShared.Simulation;
using APIShared.Wildlife;
using SHCDESE.Interop.Enums;
using SHCDESE.Interop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static System.Buffers.Binary.BinaryPrimitives;

namespace APISharedTests
{
    [TestClass]
    public sealed class ContinuationTests
    {
        [TestMethod]
        public void LobbyAcceptsOnlyKnownChickenColourDifferences()
        {
            var units = new GameUnit[1];
            units[0].r_GlobalId = 42;
            units[0].r_UnitChimp = eChimps.CHIMP_TYPE_CHICKEN;
            units[0].r_AliveState = AliveState.IsAlive;
            units[0].r_GameMaterialIndex = GM.GM_BODY_CHICKEN;
            var grid = new byte[AnimalMovement.GridSize];
            byte[] World() => new byte[8].Concat(AnimalMovement.Capture(units, grid, 0)).ToArray();
            byte[] Pack(byte[] world, int version = 4, byte extra = 0) =>
                VersionedSaveRecordCodec.Encode(version, 1, new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
                    { ["herds"] = world, ["extra"] = new[] { extra } });
            var key = new KeyValuePair<string, string>(APISharedPlugin.PluginGuid, ContinuationRuntime.Name);
            SavegameRecordDigest Digest(byte[] bytes) => SavegameRecordDigest.Capture(
                new[] { key }, _ => bytes, VersionedSaveDataRuntime.ComparableRecord).Single();

            var white = World();
            units[0].r_GameMaterialIndex = GM.GM_BODY_CHICKEN_BROWN;
            var brown = World();
            for (int version = 2; version <= 4; version++)
            {
                var bytes = Pack(white, version);
                var a = Digest(bytes);
                CollectionAssert.AreEqual(Pack(white, version), bytes);
                var b = Digest(Pack(brown, version));
                var peer = new SavegameRecordDigest(b.Owner, b.Identifier, b.State, b.Hash);
                Assert.IsFalse(a.SameStoredData(peer));
                Assert.IsTrue(a.SameStoredData(SavegameRecordDigest.WithComparisonHint(new[] { peer },
                    SavegameRecordDigest.ComparisonHint(new[] { b })).Single()));
            }
            var reference = Digest(Pack(white));
            Assert.IsFalse(reference.SameStoredData(Digest(Pack(brown, extra: 1))));
            units[0].r_CurrentSpeed = 7;
            Assert.IsFalse(reference.SameStoredData(Digest(Pack(World()))));
            Assert.IsNull(Digest(Pack(brown, 5)).ComparableHash);
            Assert.IsNull(Digest(Pack(brown, 1)).ComparableHash);
            var damaged = Pack(brown);
            damaged[damaged.Length - 1] ^= 1;
            Assert.IsNull(Digest(damaged).ComparableHash);
            foreach (byte value in new byte[] { 0, 3 })
            {
                brown[26] = value;
                Assert.IsNull(Digest(Pack(brown)).ComparableHash);
            }
            brown[26] = 1;
            WriteUInt16LittleEndian(brown.AsSpan(18), (ushort)eChimps.CHIMP_TYPE_RABBIT);
            Assert.IsNull(Digest(Pack(brown)).ComparableHash);
        }

        [TestMethod]
        public void DangerFieldHasIndependentHistoryAndLegacySavesLeaveItAlone()
        {
            var grid = new byte[AnimalMovement.GridSize];
            var units = Array.Empty<GameUnit>();
            int next = HerdNativeAssembly.SectorStride;
            const int tick = 359;
            var empty = AnimalMovement.Capture(units, grid, tick);
            grid[0x34] = 3;
            grid[next + 0x30] = 1;
            grid[next + 0x0C] = 2;
            var snapshot = AnimalMovement.Capture(units, grid, tick);
            AnimalMovement.Restore(units, grid, empty, tick);
            Assert.AreEqual(0, (int)grid[0x34]);
            Assert.AreEqual(0, (int)grid[next + 0x30]);
            Assert.AreEqual(0, (int)grid[next + 0x0C]);
            AnimalMovement.Restore(units, grid, snapshot, tick);
            Assert.AreEqual(3, (int)grid[0x34]);
            Assert.AreEqual(1, (int)grid[next + 0x30]);
            Assert.AreEqual(2, (int)grid[next + 0x0C]);
            byte[] legacy = new byte[16];
            WriteInt32LittleEndian(legacy, tick);
            legacy[6] = 1;
            legacy[10] = 4;
            AnimalMovement.Restore(units, grid, legacy, tick);
            Assert.AreEqual(4, (int)grid[0x28]);
            Assert.AreEqual(3, (int)grid[0x34]);
            Assert.AreEqual(1, (int)grid[next + 0x30]);
            snapshot[snapshot.Length - 2] = 4;
            Assert.ThrowsExactly<InvalidDataException>(() => AnimalMovement.Restore(units, grid, snapshot, tick));
            Assert.AreEqual(4, (int)grid[0x28]);
        }

        [TestMethod]
        public void DoorsRequireTheSameTileAndSerialAndOnlyTheAddedRoofBit()
        {
            byte[] data = new byte[KeepEntrance.Size];
            WriteInt32LittleEndian(data, 37);
            var row = data.AsSpan(4, 12);
            WriteInt32LittleEndian(row, 18770);
            WriteUInt32LittleEndian(row.Slice(4), 9769);
            WriteUInt32LittleEndian(row.Slice(8), (uint)APIShared.WorldTileInfo.TerrainLandMarker);
            KeepEntrance.Validate(data, 37);
            var roof = TilePropertyFlag.IsElevated | APIShared.WorldTileInfo.TerrainLandMarker;
            Assert.IsTrue(KeepEntrance.Matches(row, 18770, 9769, roof));
            Assert.IsFalse(KeepEntrance.Matches(row, 18771, 9769, roof));
            Assert.IsFalse(KeepEntrance.Matches(row, 18770, 9770, roof));
            Assert.IsFalse(KeepEntrance.Matches(row, 18770, 9769, roof | TilePropertyFlag.IsBuilding));
            Assert.IsFalse(KeepEntrance.Matches(row, 18770, 9769, TilePropertyFlag.IsElevated));
            Assert.IsFalse(KeepEntrance.Matches(row, 18770, 9769, APIShared.WorldTileInfo.TerrainLandMarker));
            Assert.ThrowsExactly<InvalidDataException>(() => KeepEntrance.Validate(data, 38));
            Assert.ThrowsExactly<InvalidDataException>(() => KeepEntrance.Validate(new byte[4], 0));
            WriteUInt32LittleEndian(row.Slice(8), (uint)roof);
            Assert.ThrowsExactly<InvalidDataException>(() => KeepEntrance.Validate(data, 37));
        }

        [TestMethod]
        public void OnlyHighWallTilesWithStaleEdgesRequireRefresh()
        {
            var low = TilePropertyFlag.IsWall | TilePropertyFlag.CrenelatedLow;
            var high = low | TilePropertyFlag.CrenelatedHigh;
            Assert.IsTrue(CastleDirections.NeedsRefresh(high, 8));
            Assert.IsFalse(CastleDirections.NeedsRefresh(high, 0));
            Assert.IsFalse(CastleDirections.NeedsRefresh(low, 255));
            Assert.IsFalse(CastleDirections.NeedsRefresh(TilePropertyFlag.IsElevated, 255));
        }

        [TestMethod]
        public void AnimalMovementPreservesSpeciesAndSparseSectorCounts()
        {
            var kinds = new[]
            {
                eChimps.CHIMP_TYPE_QUARRY_OX, eChimps.CHIMP_TYPE_TRADER_HORSE, eChimps.CHIMP_TYPE_DEER,
                eChimps.CHIMP_TYPE_LION, eChimps.CHIMP_TYPE_RABBIT, eChimps.CHIMP_TYPE_CAMEL,
                eChimps.CHIMP_TYPE_CROW, eChimps.CHIMP_TYPE_SEAGULL, eChimps.CHIMP_TYPE_COW,
                eChimps.CHIMP_TYPE_DOG, eChimps.CHIMP_TYPE_WAR_DOG, eChimps.CHIMP_TYPE_BURNING_ANIMAL_BIG,
                eChimps.CHIMP_TYPE_BURNING_ANIMAL_SMALL, eChimps.CHIMP_TYPE_GOAT, eChimps.CHIMP_TYPE_HYENA,
                eChimps.CHIMP_TYPE_CROCODILE, eChimps.CHIMP_TYPE_CHICKEN, eChimps.CHIMP_TYPE_PEASANT
            };
            var units = new GameUnit[kinds.Length];
            for (int i = 0; i < kinds.Length; i++)
            {
                units[i].r_UnitChimp = kinds[i];
                units[i].r_GlobalId = (uint)i + 1;
                units[i].r_AliveState = AliveState.IsAlive;
                units[i].r_CurrentSpeed = 3;
            }
            int corpse = Array.IndexOf(kinds, eChimps.CHIMP_TYPE_RABBIT);
            units[corpse].r_IsKilledByProjectile = 1;
            int chicken = kinds.Length - 2;
            units[chicken].r_GameMaterialIndex = GM.GM_BODY_CHICKEN_BROWN;
            byte[] grid = new byte[AnimalMovement.GridSize];
            int last = grid.Length - HerdNativeAssembly.SectorStride;
            grid[0x28] = 3;
            grid[last + 0x48] = 23;
            grid[last + 0x2C] = 6;
            byte[] data = AnimalMovement.Capture(units, grid, 361);
            byte[] checkpoint = AnimalMovement.Capture(units, grid, 361, includeAppearance: false);
            units[chicken].r_GameMaterialIndex = GM.GM_BODY_CHICKEN;
            CollectionAssert.AreEqual(checkpoint, AnimalMovement.Capture(units, grid, 361, includeAppearance: false));
            CollectionAssert.AreNotEqual(data, AnimalMovement.Capture(units, grid, 361));
            units[chicken].r_CurrentSpeed++;
            CollectionAssert.AreNotEqual(checkpoint, AnimalMovement.Capture(units, grid, 361, includeAppearance: false));
            units[chicken].r_CurrentSpeed--;
            grid[0x34] = 1;
            CollectionAssert.AreNotEqual(checkpoint, AnimalMovement.Capture(units, grid, 361, includeAppearance: false));
            Array.Clear(grid, 0, grid.Length);
            grid[0x48] = 9;
            grid[0x38] = 41;
            for (int i = 0; i < kinds.Length; i++) units[i].r_CurrentSpeed = 1;
            units[chicken].r_GameMaterialIndex = GM.GM_BODY_CHICKEN;
            byte[] bad = (byte[])data.Clone();
            bad[bad.Length - 1] = 255;
            Assert.ThrowsExactly<InvalidDataException>(() => AnimalMovement.Restore(units, grid, bad, 361));
            Assert.AreEqual(1, (int)units[0].r_CurrentSpeed);
            AnimalMovement.Restore(units, grid, data, 361);
            for (int i = 0; i < kinds.Length; i++)
                Assert.AreEqual(i <= chicken ? 3 : 1, (int)units[i].r_CurrentSpeed);
            Assert.AreEqual(1, (int)units[corpse].r_IsKilledByProjectile);
            Assert.AreEqual(GM.GM_BODY_CHICKEN_BROWN, units[chicken].r_GameMaterialIndex);
            Assert.AreEqual(3, (int)grid[0x28]);
            Assert.AreEqual(0, (int)grid[0x48]);
            Assert.AreEqual(41, (int)grid[0x38]);
            Assert.AreEqual(23, (int)grid[last + 0x48]);
            Assert.AreEqual(6, (int)grid[last + 0x2C]);
            units[0].r_GlobalId++;
            units[0].r_CurrentSpeed = 1;
            AnimalMovement.Restore(units, grid, data, 361);
            Assert.AreEqual(1, (int)units[0].r_CurrentSpeed);
        }

        [TestMethod]
        public void AnimalClocksFollowLivingGrowthHerdsOnly()
        {
            const int size = AnimalContinuation.Stride;
            byte[] records = new byte[size * AnimalContinuation.Capacity];
            int i = 0;
            foreach (var kind in new[] { HerdKind.Deer, HerdKind.Goat, HerdKind.Rabbit, HerdKind.Lion,
                HerdKind.Hyena, HerdKind.Camel, HerdKind.Crocodile })
            {
                var h = records.AsSpan(++i * size);
                WriteInt16LittleEndian(h.Slice(0x40), (short)AliveState.IsAlive);
                WriteInt16LittleEndian(h.Slice(0x42), (short)kind);
                WriteInt32LittleEndian(h.Slice(0x34), i);
                WriteInt16LittleEndian(h.Slice(0x5FC), 8);
                WriteInt16LittleEndian(h.Slice(0x5FE), 32);
                WriteInt16LittleEndian(h.Slice(0x600), 57);
            }
            byte[] data = AnimalContinuation.Capture(records, 359);
            Assert.AreEqual(5, ReadInt32LittleEndian(data.AsSpan(4)));
            for (i = 1; i <= 7; ++i) records.AsSpan(i * size + 0x5FC, 6).Clear();
            records[size + 0x34]++;
            records[2 * size + 0x40] = 0;
            records[4 * size + 0x42] = (byte)HerdKind.Deer;
            records[3 * size + 0x5F4] = 2;
            Assert.ThrowsExactly<InvalidDataException>(() => AnimalContinuation.Restore(records, data, 360));
            Assert.ThrowsExactly<InvalidDataException>(() => AnimalContinuation.Validate(data.AsSpan(1), 359));
            byte[] bad = (byte[])data.Clone();
            bad[bad.Length - 1] = 255;
            Assert.ThrowsExactly<InvalidDataException>(() => AnimalContinuation.Restore(records, bad, 359));
            Assert.AreEqual(2, AnimalContinuation.Restore(records, data, 359));
            Assert.AreEqual(0, AnimalContinuation.Restore(records, data, 359));
            Assert.AreEqual(2, (int)records[3 * size + 0x5F4]);
            for (i = 1; i <= 7; ++i)
            {
                var h = records.AsSpan(i * size);
                bool matched = i == 3 || i == 5;
                Assert.AreEqual(matched ? 8 : 0, (int)h[0x5FC]);
                Assert.AreEqual(matched ? 32 : 0, (int)h[0x5FE]);
                Assert.AreEqual(matched ? 57 : 0, (int)h[0x600]);
            }
        }

        [TestMethod]
        public void NativeTableAndWrappedCursorAgree()
        {
            uint state = 123456;
            Assert.AreEqual((ushort)9977, ContinuationState.Next(ref state));
            Assert.AreEqual((ushort)22818, ContinuationState.Next(ref state));
            foreach (uint seed in new uint[] { 0, 123456, 1798677692, uint.MaxValue })
            {
                state = seed;
                for (int i = 1; i <= 20000; i++)
                    Assert.AreEqual(ContinuationState.Next(ref state), ContinuationState.Previous(seed, i % 20000));
            }
            Assert.AreEqual((ushort)6847, ContinuationState.Previous(1798677692, 1579));
        }

        [TestMethod]
        public unsafe void RepairRebuildsTheTableWithoutTransferringTheLocalCursor()
        {
            byte[] b = new byte[ContinuationState.Size];
            WriteUInt32LittleEndian(b.AsSpan(4), 1798677692);
            WriteInt32LittleEndian(b.AsSpan(8), 1579);
            WriteUInt16LittleEndian(b.AsSpan(12), 6847);
            b[14] = 1;
            byte[] native = new byte[ContinuationState.Cursor + 8];
            WriteUInt16LittleEndian(native, 42);
            WriteUInt32LittleEndian(native.AsSpan(4), 1798677692);
            WriteInt32LittleEndian(native.AsSpan(ContinuationState.Cursor + 4), 32);
            fixed (byte* r = native) Assert.IsTrue(ContinuationState.RestoreStream(r, b));
            Assert.AreEqual(42, (int)ReadUInt16LittleEndian(native));
            Assert.AreEqual(32, ReadInt32LittleEndian(native.AsSpan(ContinuationState.Cursor + 4)));
            Assert.AreEqual(1579, ReadInt32LittleEndian(native.AsSpan(ContinuationState.Cursor)));
            Assert.AreEqual(6847, (int)ReadUInt16LittleEndian(native.AsSpan(2)));
            for (int i = 0; i < 20000; ++i)
                Assert.AreEqual(ContinuationState.Previous(1798677692, (i + 1) % 20000),
                    ReadUInt16LittleEndian(native.AsSpan(8 + i * 2)));
        }

        [TestMethod]
        public void RejectsWrongTickInconsistentRandomAndInvalidHealth()
        {
            byte[] b = new byte[ContinuationState.Size];
            WriteInt32LittleEndian(b, 397);
            WriteUInt32LittleEndian(b.AsSpan(4), 123456);
            WriteInt32LittleEndian(b.AsSpan(8), 2);
            WriteUInt16LittleEndian(b.AsSpan(12), 22818);
            b[14] = 1;
            WriteInt32LittleEndian(b.AsSpan(16), 111);
            WriteInt32LittleEndian(b.AsSpan(20), 11383);
            WriteInt32LittleEndian(b.AsSpan(24), 135000);
            WriteInt32LittleEndian(b.AsSpan(28), 270000);
            ContinuationState.Validate(b, 397);
            Assert.ThrowsExactly<InvalidDataException>(() => ContinuationState.Validate(b, 398));
            Assert.ThrowsExactly<InvalidDataException>(() => ContinuationState.Validate(new byte[15], 397));
            foreach (int i in new[] { 8, 12, 14, 15, 20, 24, 28 })
            {
                byte[] bad = (byte[])b.Clone();
                if (i < 16) bad[i] ^= 1;
                else Array.Clear(bad, i, 4);
                Assert.ThrowsExactly<InvalidDataException>(() => ContinuationState.Validate(bad, 397));
            }
        }
    }
}
