using System;
using System.Buffers.Binary;
using System.IO;

namespace APIShared.Simulation
{
    internal sealed class SimulationPhaseSnapshot
    {
        internal const int Size = 5 * sizeof(int);
        internal readonly long Session;
        internal readonly int MapTick, Position, Fast, Week, Month;

        internal SimulationPhaseSnapshot(long session, int tick, int phase, int fast, int week, int month)
        {
            if ((uint)phase >= 200) throw new InvalidDataException("Invalid simulation phase.");
            Session = session;
            MapTick = tick;
            Position = phase;
            Fast = fast;
            Week = week;
            Month = month;
        }

        internal bool Matches(SimulationPhaseSnapshot other) => Session == other.Session && MapTick == other.MapTick &&
            Fast == other.Fast && Week == other.Week && Month == other.Month;

        internal byte[] Encode()
        {
            var bytes = new byte[Size];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, MapTick);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), Position);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), Fast);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), Week);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), Month);
            return bytes;
        }

        internal static SimulationPhaseSnapshot Decode(long session, ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length != Size) throw new InvalidDataException("Invalid simulation clock record length.");
            return new SimulationPhaseSnapshot(session, BinaryPrimitives.ReadInt32LittleEndian(bytes),
                BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(4)), BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(8)),
                BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(12)), BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(16)));
        }
    }
}
