using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace APIShared.Economy
{
    // This trailer belongs to the saved workshop payload. The native 20-byte
    // worker row remains the sole source of worker, home, option and phase.
    internal static class WeaponProductionCargoCheckpoint
    {
        private const int HeaderBytes = 2, RowBytes = 3;
        private const int WorkerPhaseOffset = 19;
        internal const int MaximumBytes = HeaderBytes + RowBytes * WeaponProductionNativeDefinition.MaxUnitId;

        internal static void Write(BinaryWriter writer, IReadOnlyList<KeyValuePair<int, WeaponProductionCargoOwner>> owners)
        {
            if (owners.Count == 0 || owners.Count > WeaponProductionNativeDefinition.MaxUnitId)
                throw new InvalidDataException("Invalid issued workshop cargo count.");
            writer.Write((ushort)owners.Count);
            int previous = 0;
            for (int i = 0; i < owners.Count; i++)
            {
                var row = owners[i];
                if (row.Key <= previous || row.Key > WeaponProductionNativeDefinition.MaxUnitId || !row.Value.IsKnown)
                    throw new InvalidDataException("Invalid or unordered issued workshop cargo owner.");
                writer.Write((ushort)row.Key);
                writer.Write(row.Value.Encoded);
                previous = row.Key;
            }
        }

        // Merge against the already-validated sorted worker wire. In particular,
        // a trailer cannot invent a worker, alias a different slot, or turn a
        // manufacturing / buffered row into issued cargo.
        internal static Dictionary<int, WeaponProductionCargoOwner> Read(ReadOnlySpan<byte> trailer,
            ReadOnlySpan<byte> workers)
        {
            int width = WeaponProductionRuntime.WorkerWireBytes;
            if (trailer.Length < HeaderBytes || workers.Length % width != 0)
                throw new InvalidDataException("Incomplete issued workshop cargo trailer.");
            int count = BinaryPrimitives.ReadUInt16LittleEndian(trailer);
            if (count == 0 || count > workers.Length / width ||
                count > WeaponProductionNativeDefinition.MaxUnitId || trailer.Length != HeaderBytes + RowBytes * count)
                throw new InvalidDataException("Invalid issued workshop cargo trailer length.");
            var owners = new Dictionary<int, WeaponProductionCargoOwner>(count);
            int workerOffset = 0, previous = 0;
            for (int i = 0, row = HeaderBytes; i < count; i++, row += RowBytes)
            {
                int slot = BinaryPrimitives.ReadUInt16LittleEndian(trailer.Slice(row));
                if (slot <= previous || !WeaponProductionCargoOwner.TryDecode(trailer[row + 2], out var owner))
                    throw new InvalidDataException("Invalid or unordered issued workshop cargo owner.");
                while (workerOffset < workers.Length && BinaryPrimitives.ReadUInt16LittleEndian(workers.Slice(workerOffset)) < slot)
                    workerOffset += width;
                if (workerOffset == workers.Length || BinaryPrimitives.ReadUInt16LittleEndian(workers.Slice(workerOffset)) != slot ||
                    (workers[workerOffset + WorkerPhaseOffset] >> 1) != (int)WeaponProductionBatchPhase.Cargo)
                    throw new InvalidDataException("Issued workshop cargo does not name a saved carrying worker.");
                owners.Add(slot, owner);
                previous = slot;
            }
            return owners;
        }
    }
}
