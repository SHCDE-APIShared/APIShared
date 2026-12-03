using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using APIShared.Savegames;
using SHCDESE.API.Components.Archive;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Economy
{
    internal static unsafe partial class WeaponProductionRuntime
    {
        private const string SaveIdentifier = "APIShared_WeaponProduction";
        private const string SaveEntry = "workshops";
        private const uint SaveMagic = 0x31575057;
        private const uint CargoSaveMagic = 0x32575057;
        private const int CargoReaderVersion = 3;
        private const int MaxBuildingId = WeaponProductionNativeDefinition.MaxBuildingId;
        private const int MaxUnitId = WorkerProductionStateStore.RowCapacity - 1;
        private const int SaveHeaderBytes = 76;
        private const int MaximumSaveBytes = SaveHeaderBytes + MaxBuildingId * BuildingWireBytes +
            MaxUnitId * WorkerWireBytes + WeaponProductionCargoCheckpoint.MaximumBytes;
        private static VersionedSaveDataHandle saveHandle;
        private static byte[] preparedSave;
        private static int keptWorkshopEntries;
        private static bool failedPreparation, restoredSave;
        [ThreadStatic] private static byte[] frozenSave;
        [ThreadStatic] private static bool capturedSave;
        [ThreadStatic] private static int frozenSaveVersion;
        [ThreadStatic] private static int frozenRecordVersion;
        [ThreadStatic] private static bool frozenCaptureRequired;

        private static void InitializeSave()
        {
            var registration = new VersionedSaveDataRegistration(APISharedPlugin.PluginGuid, SaveIdentifier, CargoReaderVersion, 1,
                new[] { SaveEntry }, CaptureSave, _ => { })
            {
                Scope = VersionedSaveScope.SaveGamesAndMaps,
                SimulationRelevant = true,
                Prepared = PrepareSave
            };
            if (!VersionedSaveData.TryRegister(registration, out saveHandle, out string reason))
                throw new InvalidOperationException("Weapon-workshop save registration failed: " + reason);
            NativeWorldRestoreParticipants.Register(RestoreSave);
        }

        internal static string SavedDigest(byte[] payload)
        {
            if (payload == null) return "";
            return Sha256Hex.Of(payload);
        }

        internal static string CombineDigest(string first, string second) =>
            SavedDigest(Encoding.UTF8.GetBytes("weapon-workshop/1\n" + first + "\n" + second));

        internal static byte[] InspectSave(string path)
        {
            if (string.IsNullOrEmpty(path) || !MapArchive.TryLoad(path, out MapArchive archive)) return null;
            using (archive)
            {
                byte[] record = archive.TryReadBinaryFile("_SE_ModData_" + SaveIdentifier + ".msgpack", true);
                if (record == null) return null;
                var decoded = VersionedSaveRecordCodec.Decode(record, CargoReaderVersion);
                if (decoded.Status != VersionedSaveRecordCodec.DecodeStatus.Valid)
                    throw new InvalidDataException("Weapon-workshop save record is invalid: " + decoded.Detail);
                if (!decoded.Entries.TryGet(SaveEntry, out byte[] bytes)) return null;
                ValidateSave(bytes, out _, out _);
                ValidateCargoEnvelope(bytes, decoded.RecordVersion, decoded.MinimumReaderVersion);
                return bytes;
            }
        }

        internal static bool MatchesSavedCatalog(byte[] payload, WeaponProductionCatalog catalog)
        {
            if (payload == null) return true;
            string digest = ReadCatalog(payload);
            return StringComparer.Ordinal.Equals(digest, catalog.Digest) ||
                !HasCargoTrailer(payload) && StringComparer.Ordinal.Equals(digest, catalog.PreRemovalDigest);
        }

        private static void PrepareSave(VersionedSaveLoad load)
        {
            preparedSave = null;
            keptWorkshopEntries = 0;
            failedPreparation = false;
            try
            {
                if (load.Status == VersionedSaveLoadStatus.NoRecord || load.Status == VersionedSaveLoadStatus.OutOfScope) return;
                if (load.Status != VersionedSaveLoadStatus.Restored)
                    throw new InvalidDataException("Weapon-workshop save cannot be prepared: " + load.Status);
                keptWorkshopEntries = load.KeptEntryCount;
                if (!load.Entries.TryGetValue(SaveEntry, out byte[] payload)) return;
                ValidateSave(payload, out _, out _);
                ValidateCargoEnvelope(payload, load.RecordVersion, load.MinimumReaderVersion);
                preparedSave = (byte[])payload.Clone();
            }
            catch { failedPreparation = true; }
        }

        private static bool RestoreSave()
        {
            if (failedPreparation)
            { WorkerProductionWorldSafety.Fault("Weapon-workshop save data cannot be prepared."); return false; }
            if (preparedSave == null) return true;
            if (!MatchesSavedCatalog(preparedSave, frozen))
            { WorkerProductionWorldSafety.Fault("The saved weapon-workshop catalogue is unavailable or differs."); return false; }

            var issuedCargo = ValidateSave(preparedSave, out int buildingCount, out int workerCount);
            int workerStart = SaveHeaderBytes + BuildingWireBytes * buildingCount;
            for (int i = 0; i < buildingCount; i++)
            {
                var row = preparedSave.AsSpan(SaveHeaderBytes + i * BuildingWireBytes, BuildingWireBytes);
                int id = BinaryPrimitives.ReadUInt16LittleEndian(row);
                uint gid = BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(2));
                if (!TryBuilding(id, gid, out var building) || !ValidateBuildingWire(id, gid, building->r_BuildingType, row))
                    throw new InvalidDataException("A saved weapon workshop does not match its native building and recipe.");
            }
            for (int i = 0; i < workerCount; i++)
            {
                var row = preparedSave.AsSpan(workerStart + i * WorkerWireBytes, WorkerWireBytes);
                int id = BinaryPrimitives.ReadUInt16LittleEndian(row);
                uint gid = BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(2));
                if (!TryUnitKind(id, gid, out var kind) || !ValidateWorkerWire(id, gid, kind, row))
                    throw new InvalidDataException("A saved workshop batch does not match its native worker and recipe.");
                if (issuedCargo != null && issuedCargo.TryGetValue(id, out var owner))
                    ValidateIssuedCargoActor(id, gid, BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(6)),
                        BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(8)), frozen.At(row[12]), owner);
            }
            for (int i = 0; i < workerCount; i++)
            {
                var row = preparedSave.AsSpan(workerStart + i * WorkerWireBytes, WorkerWireBytes);
                int id = BinaryPrimitives.ReadUInt16LittleEndian(row);
                ReadWorkerWire(id, row);
                if (issuedCargo != null && issuedCargo.TryGetValue(id, out var owner))
                    workers[id].CargoOwner = owner;
            }
            for (int i = 0; i < buildingCount; i++)
            {
                var row = preparedSave.AsSpan(SaveHeaderBytes + i * BuildingWireBytes, BuildingWireBytes);
                ReadBuildingWire(BinaryPrimitives.ReadUInt16LittleEndian(row), row);
            }
            restoredSave = true;
            return true;
        }

        internal static bool RestoreVerified(byte[] selected) => selected == null
            ? !failedPreparation && preparedSave == null
            : !failedPreparation && restoredSave && preparedSave != null && preparedSave.AsSpan().SequenceEqual(selected);

        private static void ResetSaveLoad()
        { preparedSave = null; keptWorkshopEntries = 0; failedPreparation = false; restoredSave = false; }

        internal static void FreezeSave()
        {
            frozenSave = null;
            capturedSave = false;
            frozenSaveVersion = SaveReaderVersion(frozen);
            frozenRecordVersion = RecordVersionFor(frozenSaveVersion);
            frozenCaptureRequired = saveHandle != null || HasHudDemand;
            if (!HasHudDemand) return;
            if (active.HasDeliveryAfterWorkshopRemoval && cargoRemovalObserver.HasPending)
                throw new InvalidDataException("Cannot capture workshop cargo while a removal is unresolved.");
            var savedBuildings = buildings.OrderBy(pair => pair.Key)
                .Where(pair => TryBuilding(pair.Key, pair.Value.GlobalId, out _) &&
                    (pair.Value.Next != null || HasCurrentBatch(pair.Value))).ToArray();
            var savedWorkers = workers.OrderBy(pair => pair.Key).Where(pair => IsBatchActorCurrent(pair.Value)).ToArray();
            if (savedBuildings.Length == 0 && savedWorkers.Length == 0) return;
            List<KeyValuePair<int, WeaponProductionCargoOwner>> issuedCargo = null;
            if (active.HasDeliveryAfterWorkshopRemoval)
                foreach (var pair in savedWorkers)
                {
                    var batch = pair.Value;
                    if (!batch.CargoOwner.IsKnown) continue;
                    if (batch.Phase != BatchPhase.Cargo || !IsCargoWorldCurrent())
                        throw new InvalidDataException("Issued workshop cargo is not in its admitted carrying world.");
                    var owner = CaptureIssuedCargoActor(pair.Key, batch.UnitGlobalId, batch.BuildingId,
                        batch.BuildingGlobalId, batch.Option, batch.CargoOwner);
                    if (issuedCargo == null) issuedCargo = new List<KeyValuePair<int, WeaponProductionCargoOwner>>();
                    issuedCargo.Add(new KeyValuePair<int, WeaponProductionCargoOwner>(pair.Key, owner));
                }
            if (issuedCargo != null) frozenRecordVersion = frozenSaveVersion = CargoReaderVersion;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(issuedCargo == null ? SaveMagic : CargoSaveMagic);
                writer.Write(Encoding.ASCII.GetBytes(issuedCargo == null ? active.PreRemovalDigest ?? active.Digest : active.Digest));
                writer.Write(savedBuildings.Length);
                writer.Write(savedWorkers.Length);
                var buildingRow = new byte[BuildingWireBytes];
                foreach (var pair in savedBuildings)
                {
                    WriteBuildingWire(pair.Key, buildingRow);
                    writer.Write(buildingRow);
                }
                var workerRow = new byte[WorkerWireBytes];
                foreach (var pair in savedWorkers)
                {
                    WriteWorkerWire(pair.Key, workerRow);
                    writer.Write(workerRow);
                }
                if (issuedCargo != null) WeaponProductionCargoCheckpoint.Write(writer, issuedCargo);
                frozenSave = stream.ToArray();
            }
            ValidateSave(frozenSave, out _, out _);
        }

        private static int OptionIndex(WeaponProductionOption option)
        {
            if (option == null) return 0;
            int index = frozen.IndexOf(option.Id);
            if (index <= 0) throw new InvalidDataException("A weapon-workshop option left the active catalogue.");
            return index;
        }

        private static bool CaptureSave(VersionedSaveWriter writer)
        {
            int version = frozenSaveVersion != 0 ? frozenSaveVersion : SaveReaderVersion(frozen);
            writer.UseVersion(frozenRecordVersion != 0 ? frozenRecordVersion : RecordVersionFor(version), version);
            if (frozenSave != null) writer.Write(SaveEntry, frozenSave);
            capturedSave = true;
            return true;
        }

        internal static void VerifySaveWritten(string path)
        {
            // An unrelated production modifier still saves when the optional workshop owner
            // never registered and no workshop catalogue was activated. Otherwise an empty
            // checkpoint is real state and must erase/verify any stale workshop entry.
            if (!frozenCaptureRequired) return;
            if (!capturedSave || saveHandle == null || saveHandle.LastWriteStatus != VersionedSaveWriteStatus.Written || saveHandle.KeepsLoadedRecord)
                throw new InvalidDataException("The weapon-workshop save was not written from the current snapshot.");
            if (string.IsNullOrEmpty(path) || !MapArchive.TryLoad(path, out MapArchive archive))
                throw new InvalidDataException("The completed weapon-workshop archive cannot be read.");
            using (archive)
            {
                byte[] record = archive.TryReadBinaryFile("_SE_ModData_" + SaveIdentifier + ".msgpack", true);
                int version = frozenSaveVersion != 0 ? frozenSaveVersion : SaveReaderVersion(frozen);
                int recordVersion = frozenRecordVersion != 0 ? frozenRecordVersion : RecordVersionFor(version);
                if (!MatchesFrozenWorkshopRecord(record, frozenSave, version, recordVersion))
                    throw new InvalidDataException("The weapon-workshop archive differs from the frozen snapshot.");
            }
        }

        internal static bool MatchesFrozenWorkshopRecord(byte[] record, byte[] expected, int version)
            => MatchesFrozenWorkshopRecord(record, expected, version, version);

        private static bool MatchesFrozenWorkshopRecord(byte[] record, byte[] expected, int version, int recordVersion)
        {
            if (record == null) return false;
            var decoded = VersionedSaveRecordCodec.Decode(record, CargoReaderVersion);
            if (decoded.Status != VersionedSaveRecordCodec.DecodeStatus.Valid || decoded.RecordVersion != recordVersion ||
                decoded.MinimumReaderVersion != version) return false;
            bool hasWorkshop = decoded.Entries.TryGet(SaveEntry, out byte[] payload);
            return expected == null ? !hasWorkshop : hasWorkshop && payload.AsSpan().SequenceEqual(expected);
        }

        // The registry preserves unknown entries but only at its current record
        // version. An older known payload still needs only its legacy reader.
        private static int RecordVersionFor(int minimumReader) => keptWorkshopEntries != 0 ? CargoReaderVersion : minimumReader;

        internal static void EndSaveCapture()
        { frozenSave = null; capturedSave = false; frozenRecordVersion = frozenSaveVersion = 0; frozenCaptureRequired = false; }

        private static bool TryUnitKind(int id, uint gid, out eChimps kind)
        {
            kind = default;
            if (id <= 0 || id > MaxUnitId || gid == 0 || !UnitAccess.TryGetById(id, out GameUnit* unit, out _) ||
                unit->r_GlobalId != gid) return false;
            kind = unit->r_UnitChimp;
            return true;
        }

        private static string ReadCatalog(byte[] bytes) => Encoding.ASCII.GetString(bytes, 4, 64);

        private static bool HasCargoTrailer(byte[] bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes) == CargoSaveMagic;

        private static void ValidateCargoEnvelope(byte[] bytes, int recordVersion, int minimumReader)
        {
            if (HasCargoTrailer(bytes) &&
                (recordVersion < CargoReaderVersion || minimumReader < CargoReaderVersion))
                throw new InvalidDataException("Issued workshop cargo needs the new workshop reader.");
        }

        private static Dictionary<int, WeaponProductionCargoOwner> ValidateSave(byte[] bytes, out int buildingCount, out int workerCount)
        {
            if (bytes == null || bytes.Length < SaveHeaderBytes || bytes.Length > MaximumSaveBytes)
                throw new InvalidDataException("Invalid weapon-workshop save length.");
            bool hasTrailer = HasCargoTrailer(bytes);
            if (!hasTrailer && BinaryPrimitives.ReadUInt32LittleEndian(bytes) != SaveMagic)
                throw new InvalidDataException("Unknown weapon-workshop save schema.");
            string catalog = ReadCatalog(bytes);
            if (catalog.Any(c => !(c >= '0' && c <= '9') && !(c >= 'A' && c <= 'F')))
                throw new InvalidDataException("Invalid weapon-workshop catalogue digest.");
            buildingCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(68));
            workerCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(72));
            if (buildingCount < 0 || buildingCount > MaxBuildingId || workerCount < 0 || workerCount > MaxUnitId)
                throw new InvalidDataException("Invalid weapon-workshop row counts.");
            int workerStart = SaveHeaderBytes + BuildingWireBytes * buildingCount;
            int workerLength = WorkerWireBytes * workerCount;
            int workerEnd = workerStart + workerLength;
            if (workerEnd > bytes.Length || !hasTrailer && workerEnd != bytes.Length)
                throw new InvalidDataException("Invalid weapon-workshop row lengths.");
            var workers = bytes.AsSpan(workerStart, workerLength);
            ValidateSaveRows(bytes.AsSpan(SaveHeaderBytes, workerStart - SaveHeaderBytes), BuildingWireBytes, MaxBuildingId);
            ValidateSaveRows(workers, WorkerWireBytes, MaxUnitId);
            return hasTrailer ? WeaponProductionCargoCheckpoint.Read(bytes.AsSpan(workerEnd), workers) : null;
        }

        private static void ValidateIssuedCargoActor(int unitId, uint unitGid, int homeId, uint homeGid,
            WeaponProductionOption option, WeaponProductionCargoOwner owner)
        {
            GameUnit* unit = ReadPositiveIssuedCarrier(unitId, unitGid, option);
            if (!owner.IsQuarantined && !HasIssuedCargoAuthority(unit, homeId, homeGid, option, owner))
                throw new InvalidDataException("The original workshop or issued cargo owner does not match the saved carrier.");
        }

        private static WeaponProductionCargoOwner CaptureIssuedCargoActor(int unitId, uint unitGid,
            int homeId, uint homeGid, WeaponProductionOption option, WeaponProductionCargoOwner owner)
        {
            GameUnit* unit = ReadPositiveIssuedCarrier(unitId, unitGid, option);
            return owner.IsQuarantined || HasIssuedCargoAuthority(unit, homeId, homeGid, option, owner)
                ? owner : owner.Quarantine();
        }

        private static GameUnit* ReadPositiveIssuedCarrier(int unitId, uint unitGid, WeaponProductionOption option)
        {
            if (option?.Definition.DeliverAfterWorkshopRemoval != true ||
                !UnitAccess.TryGetById(unitId, out GameUnit* unit, out _) || unit->r_GlobalId != unitGid ||
                !MatchesWorkerRole(option.BuildingType, unit->r_UnitChimp) ||
                (!UnitAccess.IsReallyAlive(unit) && !(unit->r_AliveState == AliveState.Paused && unit->r_IsKilledByProjectile == 0)) ||
                *(short*)((byte*)unit + NativeStorageDeliveryEngine.CargoOffset) <= 0)
                throw new InvalidDataException("Issued workshop cargo does not match its saved carrier.");
            return unit;
        }

        private static bool HasIssuedCargoAuthority(GameUnit* unit, int homeId, uint homeGid,
            WeaponProductionOption option, WeaponProductionCargoOwner owner)
        {
            if (unit->r_ControllableForPlayerId != owner.PlayerId ||
                !BuildingAccess.TryGetById(homeId, out GameBuilding* home, out _)) return false;
            if (owner.HomeRemoved)
                return home->r_GlobalId != homeGid && owner.MatchesDetachedCarrier(unit->r_ControllableForPlayerId,
                    unit->r_LinkedProductionBuildingId, unit->r_LinkedProductionBuildingGlobalId, homeId, homeGid);
            return home->r_GlobalId == homeGid && home->r_PlayerIdOwner == owner.PlayerId &&
                home->r_BuildingType == option.BuildingType && unit->r_LinkedProductionBuildingId == homeId &&
                unit->r_LinkedProductionBuildingGlobalId == homeGid;
        }

        private static void ValidateSaveRows(ReadOnlySpan<byte> bytes, int stride, int maxId)
        {
            int previous = 0;
            for (int offset = 0; offset < bytes.Length; offset += stride)
            {
                var row = bytes.Slice(offset, stride);
                int id = BinaryPrimitives.ReadUInt16LittleEndian(row);
                if (id <= previous || id > maxId || BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(2)) == 0)
                    throw new InvalidDataException("Invalid or unordered weapon-workshop identity.");
                previous = id;
            }
        }
    }
}
