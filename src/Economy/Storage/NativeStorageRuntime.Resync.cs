using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using APIShared.Multiplayer;
using APIShared.Savegames;
using APIShared.ScriptExtenderFixes;
using SHCDESE.API.Components.Archive;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        private const int StorageRepairCatalogOffset = 1 + sizeof(int);
        private const int StorageRepairHeaderBytes = StorageRepairCatalogOffset + NativeStorageState.ActiveCatalogDigestBytes;
        private const int MaximumStorageRepairBytes = StorageRepairHeaderBytes + 2 * NativeStorageState.MaximumSnapshotBytes;
        private const byte PassiveStorageRepair = 0;
        private const byte ActiveStorageRepair = 1;
        private const byte BlockedStorageRepair = 2;
        private const byte WorkshopStorageRepair = 3;
        private const byte RequestWorkshopStorageRepair = byte.MaxValue;
        private bool storageRepairRegistered;

        internal bool SupportsMultiplayerWorkshop => storageRepairRegistered && MultiplayerResyncData.IsAvailable &&
            WorkerProductionCriticalSaveRuntime.IsAvailable && SynchronizedSaveRuntime.IsReady && CapacityReady && !criticalEnrollmentRequested &&
            criticalPreparedSource == null && !retirementOnlyStartup && privateArmoryCapacityOwner == null;

        internal static bool IsMultiplayerWorkshopState(NativeStorageState candidate) =>
            candidate != null && !candidate.HasPreparedPublication && !candidate.HasCargoHistory;

        private sealed class StorageRepairCandidate
        {
            internal readonly NativeStorageState State;
            internal readonly object World;
            internal readonly bool CapacityDemand;
            internal readonly Action PublishWorkshop;
            internal readonly StockpileMarkerWrite[] Markers;

            internal StorageRepairCandidate(NativeStorageState state, object world, Action publishWorkshop, StockpileMarkerWrite[] markers)
            {
                State = state;
                World = world;
                CapacityDemand = state.HasRows;
                PublishWorkshop = publishWorkshop;
                Markers = markers;
            }
        }

        internal void RegisterResync()
        {
            if (!MultiplayerResync.TryRegister(APISharedPlugin.PluginGuid,
                NativeStorageProductionSave.RecordIdentifier, 1, MaximumStorageRepairBytes,
                CaptureStorageRepairForTransfer, PrepareStorageRepair, CommitStorageRepair, out string reason))
                throw new InvalidOperationException("Native storage resync data unavailable: " + reason);
            storageRepairRegistered = true;
        }

        private byte[] CaptureStorageRepairForTransfer() =>
            // The client compares before Vanilla repairs worker and building identities.
            // Force transfer of the joint host record without inspecting stale native custody.
            (WeaponProductionRuntime.HasStoredOutputDemand || StockpileRegistered) && !MultiplayerResyncNativeRuntime.IsNativeHost
                ? new[] { RequestWorkshopStorageRepair } : CaptureStorageRepair();

        internal static string InspectMultiplayerWorkshopArchive(MapArchive archive)
        {
            byte[] record = archive.TryReadBinaryFile("_SE_ModData_" + NativeStorageProductionSave.RecordIdentifier + ".msgpack", true);
            if (record == null) return string.Empty;
            var decoded = VersionedSaveRecordCodec.Decode(record, NativeStorageState.StockpileRecordVersion);
            if (decoded.Status != VersionedSaveRecordCodec.DecodeStatus.Valid ||
                !NativeStoragePreparedLoad.IsWorkshopEnvelope(decoded.RecordVersion, decoded.MinimumReaderVersion) ||
                !decoded.Entries.TryGet("ledger", out byte[] ledger) || !decoded.Entries.TryGet("stores", out byte[] stores))
                throw new InvalidDataException("This archive does not contain an ordinary workshop storage checkpoint.");
            return Sha256Hex.Format(NativeStorageCheckpointFingerprint.Compute(ledger, stores));
        }

        internal void RestoreMultiplayerWorkshop(long session, byte[] rows, string selectedFingerprint)
        {
            var clock = MissionLifecycleService.NativeClock;
            if (!SupportsMultiplayerWorkshop || engine == null || !Monitor.IsEntered(engine) ||
                clock?.Context.Mode.IsRealMultiplayer != true || clock.World.Mission != session ||
                stagedSession != session || blocked || HasPendingImports || productionSave != null ||
                !IsMultiplayerWorkshopState(staged) || !staged.MatchesRepairWorld(readProbe))
                throw new InvalidDataException("The prepared workshop storage does not match the loaded multiplayer world.");
            if (!StringComparer.Ordinal.Equals(preparedLoad.WorkshopFingerprint, selectedFingerprint) ||
                (rows != null && preparedLoad.Absent))
                throw new InvalidDataException("The loaded workshop and storage differ from the selected peer checkpoint.");

            var candidate = new StorageRepairCandidate(staged, clock.World,
                WeaponProductionRuntime.PrepareWorkshopLoad(rows, staged), PrepareSectorRepair(staged));
            CommitStorageRepair(candidate);
            preparedLoad.ReleaseState();
        }

        private byte GetStorageRepairMode()
        {
            if (criticalEnrollmentRequested || criticalPreparedSource != null || retirementOnlyStartup || !ready)
                return PassiveStorageRepair;
            if (!Monitor.IsEntered(engine))
                throw new InvalidOperationException("Native storage repair requires the engine monitor.");
            if (blocked) return BlockedStorageRepair;
            if (!CapacityReady || productionSave != null || HasPendingImports)
                throw new InvalidOperationException("Native storage repair cannot use the current storage owner.");
            return WeaponProductionRuntime.HasStoredOutputDemand ? WorkshopStorageRepair : ActiveStorageRepair;
        }

        private NativeStorageState GetStorageRepairState()
        {
            var world = MissionLifecycleService.NativeWorld;
            if (world == null || MissionLifecycleService.NativeClock?.Context.Mode.IsRealMultiplayer != true)
                throw new InvalidOperationException("Native storage repair requires a live multiplayer world.");
            var current = ReferenceEquals(world, boundWorld) ? state :
                stagedSession == world.Mission ? staged : null;
            if (current == null || current.HasPreparedPublication || current.HasCargoHistory)
                throw new InvalidOperationException("Native storage repair has no supported state for this world.");
            return current;
        }

        private byte[] CaptureStorageRepair()
        {
            byte mode = GetStorageRepairMode();
            if (mode != ActiveStorageRepair && mode != WorkshopStorageRepair) return new[] { mode };

            var current = GetStorageRepairState();
            // Reconcile on a detached owner. Native playback has already changed the world
            // against which physical allocations are retained, but capture publishes nothing.
            if (!current.Reconcile(readProbe, out NativeStorageState snapshot, out string reason))
                throw new InvalidDataException(reason);
            if (snapshot.HasStockpileClaims &&
                !snapshot.ReconcileStockpile(ReadStockpileProbe, out snapshot, out _, out reason))
                throw new InvalidDataException(reason);
            snapshot.Capture(out byte[] ledger, out byte[] stores);
            byte[] workshop = mode == WorkshopStorageRepair ? WeaponProductionRuntime.CaptureWorkshopRepair(snapshot) : null;
            int header = StorageRepairHeaderBytes + (workshop != null ? sizeof(int) : 0);
            int length = header + ledger.Length + stores.Length + (workshop?.Length ?? 0);
            if (length > MaximumStorageRepairBytes)
                throw new InvalidDataException("The joint workshop and storage record exceeds the storage repair bound.");
            var bytes = new byte[length];
            bytes[0] = mode;
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), ledger.Length);
            snapshot.CaptureActiveCatalogDigest().CopyTo(bytes, StorageRepairCatalogOffset);
            if (workshop != null)
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(StorageRepairHeaderBytes), workshop.Length);
            ledger.CopyTo(bytes, header);
            stores.CopyTo(bytes, header + ledger.Length);
            workshop?.CopyTo(bytes, header + ledger.Length + stores.Length);
            return bytes;
        }

        private StorageRepairCandidate PrepareStorageRepair(ReadOnlyMemory<byte> record)
        {
            ReadOnlySpan<byte> bytes = record.Span;
            byte mode = GetStorageRepairMode();
            if (bytes.IsEmpty || bytes[0] != mode)
                throw new InvalidDataException("Peers disagree on the native storage repair mode.");
            if (mode != ActiveStorageRepair && mode != WorkshopStorageRepair)
            {
                if (bytes.Length != 1) throw new InvalidDataException("Invalid passive storage repair record.");
                return null;
            }

            var current = GetStorageRepairState();
            bool joint = mode == WorkshopStorageRepair;
            int header = StorageRepairHeaderBytes + (joint ? sizeof(int) : 0);
            if (bytes.Length < header)
                throw new InvalidDataException("Truncated native storage repair header.");
            int ledgerLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(1));
            int workshopLength = joint ? BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(StorageRepairHeaderBytes)) : 0;
            int remaining = bytes.Length - header;
            if ((joint && workshopLength <= 0) || workshopLength > WeaponProductionRuntime.MaximumWorkshopRepairBytes ||
                workshopLength >= remaining || ledgerLength <= 0 || ledgerLength >= remaining - workshopLength ||
                ledgerLength > NativeStorageState.MaximumSnapshotBytes ||
                remaining - workshopLength - ledgerLength > NativeStorageState.MaximumSnapshotBytes)
                throw new InvalidDataException("Invalid native storage repair length.");
            if (!NativeStorageState.TryRestore(definitions, bytes.Slice(header, ledgerLength).ToArray(),
                bytes.Slice(header + ledgerLength, remaining - workshopLength - ledgerLength).ToArray(), out var candidate, out string reason))
                throw new InvalidDataException(reason);
            var hostCatalog = bytes.Slice(StorageRepairCatalogOffset, NativeStorageState.ActiveCatalogDigestBytes);
            if (!hostCatalog.SequenceEqual(current.CaptureActiveCatalogDigest()) ||
                !hostCatalog.SequenceEqual(candidate.CaptureActiveCatalogDigest()))
                throw new InvalidDataException("Peers disagree on active native storage registrations.");
            if (candidate.HasCargoHistory || !candidate.MatchesRepairWorld(readProbe))
                throw new InvalidDataException("Native storage repair does not match the repaired world.");
            Action publishWorkshop = joint
                ? WeaponProductionRuntime.PrepareWorkshopRepair(bytes.Slice(bytes.Length - workshopLength), candidate) : null;
            return new StorageRepairCandidate(candidate, MissionLifecycleService.NativeWorld, publishWorkshop, PrepareSectorRepair(candidate));
        }

        // Both peers prepare after native playback. Never silently drop a host claim,
        // overwrite native goods or publish a marker during provider validation.
        internal StockpileMarkerWrite[] PrepareSectorRepair(NativeStorageState candidate)
        {
            if (!StockpileRegistered && !candidate.HasStockpileData) return Array.Empty<StockpileMarkerWrite>();
            if (!StockpileReady(out string why) || !NativeStorageState.TryPlanStockpileActivation(
                StockpileLoadKind.Restored, candidate, ReadStockpileProbe, out var plan, out why))
                throw new InvalidDataException(why);
            if (plan.Lost != 0 || !ReferenceEquals(plan.Candidate, candidate))
                throw new InvalidDataException("A host stockpile claim conflicts with the repaired world.");
            if (plan.Writes.Length != 0 && !StockpileAccess.TryValidate(plan.Writes, out why))
                throw new InvalidDataException(why);
            return plan.Writes;
        }

        private void CommitStorageRepair(StorageRepairCandidate candidate)
        {
            if (candidate == null) return;
            if (candidate.Markers.Length != 0)
            {
                if (!ReferenceEquals(candidate.World, MissionLifecycleService.NativeWorld) || !Monitor.IsEntered(engine))
                    throw new InvalidDataException("Stockpile repair lost its locked world.");
                if (!StockpileAccess.TryValidate(candidate.Markers, out string why)) throw new InvalidDataException(why);
                StockpileAccess.Store(candidate.Markers);
            }
            candidate.PublishWorkshop?.Invoke();
            state = candidate.State;
            Volatile.Write(ref boundWorld, candidate.World);
            staged = null;
            publishNativeCapacityDemand(candidate.CapacityDemand);
            if (candidate.Markers.Length != 0) StockpileAccess.Refresh(candidate.Markers);
        }
    }
}
