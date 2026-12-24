using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using SHCDESE.Interop;

namespace APIShared.Economy
{
    internal static unsafe partial class WeaponProductionRuntime
    {
        private const int CustodyDigestBytes = 32;
        internal const int MaximumWorkshopRepairBytes = CustodyDigestBytes + MaximumSaveBytes;

        internal static byte[] CaptureWorkshopRepair(NativeStorageState storage)
        {
            byte[] rows = CaptureWorkshopRows(forRepair: true) ?? Array.Empty<byte>();
            var candidate = DecodeWorkshopRepair(rows);
            byte[] digest = CaptureCustodyDigest(candidate, storage);
            var result = new byte[CustodyDigestBytes + rows.Length];
            digest.CopyTo(result, 0);
            rows.CopyTo(result, CustodyDigestBytes);
            return result;
        }

        internal static Action PrepareWorkshopRepair(ReadOnlySpan<byte> payload, NativeStorageState storage)
        {
            if (payload.Length < CustodyDigestBytes || payload.Length > MaximumWorkshopRepairBytes)
                throw new InvalidDataException("Invalid workshop custody record length.");
            var candidate = DecodeWorkshopRepair(payload.Slice(CustodyDigestBytes).ToArray());
            if (!payload.Slice(0, CustodyDigestBytes).SequenceEqual(CaptureCustodyDigest(candidate, storage)))
                throw new InvalidDataException("Workshop custody does not match the repaired native world.");
            return candidate.Publish;
        }

        internal static Action PrepareWorkshopLoad(byte[] rows, NativeStorageState storage)
        {
            var candidate = DecodeWorkshopRepair(rows ?? Array.Empty<byte>());
            CaptureCustodyDigest(candidate, storage);
            return candidate.Publish;
        }

        private static WorkshopRepair DecodeWorkshopRepair(byte[] rows)
        {
            var prepared = new WorkshopRepair();
            if (rows.Length == 0) return prepared;
            ValidateSave(rows, out int buildingCount, out int workerCount);
            if (!MatchesSavedCatalog(rows, frozen))
                throw new InvalidDataException("The workshop repair requires the admitted recipe catalogue.");

            int workerStart = SaveHeaderBytes + BuildingWireBytes * buildingCount;
            for (int i = 0; i < workerCount; i++)
            {
                var row = rows.AsSpan(workerStart + i * WorkerWireBytes, WorkerWireBytes);
                int id = BinaryPrimitives.ReadUInt16LittleEndian(row);
                uint gid = BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(2));
                if (!TryUnitKind(id, gid, out var kind) || !ValidateWorkerWire(id, gid, kind, row))
                    throw new InvalidDataException("Workshop repair does not match its native worker.");
                prepared.Workers.Add(id, DecodeWorkerWire(id, gid, row));
                row.CopyTo(prepared.WorkerRows.AsSpan(id * WorkerWireBytes, WorkerWireBytes));
                prepared.Kinds[id] = (ushort)kind;
            }
            for (int i = 0; i < buildingCount; i++)
            {
                var row = rows.AsSpan(SaveHeaderBytes + i * BuildingWireBytes, BuildingWireBytes);
                int id = BinaryPrimitives.ReadUInt16LittleEndian(row);
                uint gid = BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(2));
                if (!TryBuilding(id, gid, out var building) || !ValidateBuildingWire(id, gid, building->r_BuildingType, row))
                    throw new InvalidDataException("Workshop repair does not match its native building.");
                prepared.Buildings.Add(id, DecodeBuildingWire(id, gid, building->r_BuildingType, row, prepared.Workers));
                row.CopyTo(prepared.BuildingRows.AsSpan(id * BuildingWireBytes, BuildingWireBytes));
            }
            return prepared;
        }

        private static byte[] CaptureCustodyDigest(WorkshopRepair candidate, NativeStorageState storage)
        {
            if (storage == null) throw new InvalidDataException("Workshop repair requires its prepared storage state.");
            var outputs = storage.GetRegistrations();
            void RequireOutput(WeaponProductionOption option)
            {
                var good = option?.StoredOutput;
                if (good == null) return;
                foreach (var output in outputs)
                    if (output.Good.Equals(good.Key) && output.Kind == StoragePool.Armory) return;
                throw new InvalidDataException("A workshop recipe has no active output in the prepared Armory ledger.");
            }
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            using (var sha = SHA256.Create())
            {
                foreach (var pair in candidate.Buildings)
                {
                    var state = pair.Value;
                    RequireOutput(state.Next);
                    if (state.Current?.Option.StoredOutput == null) continue;
                    RequireOutput(state.Current.Option);
                    if (!TryBuilding(pair.Key, state.GlobalId, out var building))
                        throw new InvalidDataException("Workshop custody lost its building.");
                    if (state.Current.Phase == BatchPhase.Manufacturing &&
                        (!candidate.Workers.TryGetValue(state.Current.UnitId, out var worker) ||
                         !ReferenceEquals(state.Current, worker)))
                        throw new InvalidDataException("A manufacturing workshop has no matching worker batch.");
                    writer.Write(pair.Key);
                    writer.Write(building->r_PlayerIdOwner);
                    // The native producer owns these buffered cells. A local lot and an
                    // already issued trip may belong to the same worker but remain separate.
                    writer.Write(building->r_ArmouryMetalArmorAmount);
                    writer.Write(building->r_ArmourySwordsAmount);
                    writer.Write(building->r_ArmouryMacesAmount);
                }
                writer.Write(0);
                foreach (var pair in candidate.Workers)
                {
                    var batch = pair.Value;
                    if (batch.Option.StoredOutput == null) continue;
                    RequireOutput(batch.Option);
                    if (!IsBatchActorCurrent(batch) || !UnitAccess.TryGetById(pair.Key, out GameUnit* worker, out _))
                        throw new InvalidDataException("Workshop custody lost its worker.");
                    if (batch.Phase == BatchPhase.Manufacturing)
                    {
                        if (!TryBuilding(batch.BuildingId, batch.BuildingGlobalId, out var nativeHome) ||
                            nativeHome->r_BuildingType != batch.Option.BuildingType)
                            throw new InvalidDataException("A manufacturing worker has lost its workshop generation.");
                        // A former worker can retain paid progress after another worker becomes Current.
                        // Prove the live link for the current batch and retain the other worker's own row.
                        if (candidate.Buildings.TryGetValue(batch.BuildingId, out var home) &&
                            ReferenceEquals(home.Current, batch) &&
                            !TryObserveWorkerBatch(frozen, batch.UnitId, batch.UnitGlobalId, batch.BuildingId,
                                batch.BuildingGlobalId, batch.Option, (int)batch.Phase, worker, nativeHome, out _))
                            throw new InvalidDataException("A current manufacturing worker does not match its workshop.");
                    }
                    writer.Write(pair.Key);
                    writer.Write(worker->r_ControllableForPlayerId);
                    writer.Write(worker->r_LinkedProductionBuildingId);
                    writer.Write(worker->r_LinkedProductionBuildingGlobalId);
                    if (batch.Phase != BatchPhase.Cargo) continue;
                    byte* native = (byte*)worker;
                    writer.Write(*(short*)(native + NativeStorageDeliveryEngine.CargoOffset));
                    // A missing/recycled destination is relevant to the next tick, but may
                    // legitimately be replaced by the existing native retry/search path.
                    writer.Write(*(ushort*)(native + NativeStorageDeliveryEngine.DestinationSlotOffset));
                    writer.Write(*(uint*)(native + NativeStorageDeliveryEngine.DestinationGlobalOffset));
                }
                writer.Flush();
                stream.Position = 0;
                return sha.ComputeHash(stream);
            }
        }

        private sealed class WorkshopRepair
        {
            internal readonly Dictionary<int, BuildingState> Buildings = new Dictionary<int, BuildingState>();
            internal readonly Dictionary<int, Batch> Workers = new Dictionary<int, Batch>();
            internal readonly byte[] BuildingRows = new byte[(MaxBuildingId + 1) * BuildingWireBytes];
            internal readonly byte[] WorkerRows = new byte[(MaxUnitId + 1) * WorkerWireBytes];
            internal readonly ushort[] Kinds = new ushort[MaxUnitId + 1];

            internal void Publish()
            {
                BuildingRows.AsSpan().CopyTo(new Span<byte>((void*)BuildingWireAddress, BuildingRows.Length));
                WorkerRows.AsSpan().CopyTo(new Span<byte>((void*)WorkerWireAddress, WorkerRows.Length));
                Kinds.AsSpan().CopyTo(new Span<ushort>((void*)WorkerWireKindsAddress, Kinds.Length));
                WeaponProductionNativeRuntime.ClearBuildingDemand();
                foreach (int id in Buildings.Keys) WeaponProductionNativeRuntime.SetBuildingDemand(id, true);
                buildings = Buildings;
                workers = Workers;
            }
        }
    }
}
