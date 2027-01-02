using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Economy;
using APIShared.Multiplayer;
using APIShared.NativeSites;
using APIShared.Savegames;
using BepInEx.Logging;
using SHCDESE.API.LowLevel;

namespace APIShared.Simulation
{
    // One session-bound snapshot. Lords must be restored before health policies.
    // MP reinitializes the random table after native load, in StartSave or processMessage.
    internal static class ContinuationRuntime
    {
        internal const string Name = "simulation-continuation";
        private const string Key = "state", Animals = "herds", Entrances = "entrances";
        private const int Tick = 0x3665F58;
        private static IntPtr module;
        private static ManualLogSource logger;
        private static volatile bool ready, agreed;
        private static VersionedSavePreparedSource source;
        private static VersionedSavePreparedOrigin prepared;
        private static Pending pending, afterStart;

        private sealed class Pending
        {
            internal VersionedSavePreparedOrigin Origin;
            internal long Session;
            internal byte[] Data, Herds, Doors;
        }

        internal static void RegisterAgreement() =>
            SimulationAgreement.Register(APISharedPlugin.PluginGuid, Name, false, () => ready, enabled => agreed = enabled);

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase) ||
                context.ModuleHandle == IntPtr.Zero || context.Memory.Length < AnimalContinuation.End ||
                context.Memory.Length < ContinuationState.Random + ContinuationState.Cursor + 8)
                throw new InvalidOperationException("Unsupported native continuation layout.");
            module = context.ModuleHandle;
            logger = log;
            NativeIndirectEntry.VerifyBytes(IntPtr.Add(module, 0x19C37A),
                new byte[] { 0x43, 0x8B, 0x84, 0x1A, 0x24, 0x8E, 0x7E, 0x06, 0x43, 0x39, 0x84, 0x1A, 0x20, 0x8E, 0x7E, 0x06 });
            NativeIndirectEntry.VerifyBytes(IntPtr.Add(module, 0x861A),
                new byte[] { 0x33, 0xC0, 0x48, 0x8D, 0x5E, 0x08, 0x48, 0x89, 0x86, 0x48, 0x9C, 0, 0 });
            NativeIndirectEntry.VerifyBytes(IntPtr.Add(module, 0x87894),
                new byte[] { 0x48, 0x8D, 0x0D, 0x35, 0x2E, 0x4E, 0x08, 0xE8, 0x60, 0x0D, 0xF8, 0xFF });
            // Native transfer (0x154AD, 0x154F9, 0x1558F) consumes simulation RNG and
            // rebuilds the sector grid while the world is paused. Freeze the same
            // host snapshot the clients compare against, before any of those writes.
            if (!MultiplayerResync.TryRegister<Pending>(APISharedPlugin.PluginGuid, Name, 5, ContinuationState.Size + KeepEntrance.Size + AnimalContinuation.Maximum,
                CaptureRepair, PrepareRepair, CommitRepair, out string reason, captureAtStart: true, checkpoint: CaptureCheckpoint, automatic: true))
                throw new InvalidOperationException(reason);
            var save = new VersionedSaveDataRegistration(APISharedPlugin.PluginGuid, Name, 4, 1,
                new[] { Key, Animals, Entrances }, Capture, Loaded)
            {
                Prepared = Prepared, SimulationRelevant = true, RequireMatchingMultiplayerSave = true,
                Scope = VersionedSaveScope.SaveGames, RequireAtomicWrite = true
            };
            if (!VersionedSaveData.TryRegister(save, out var handle, out reason) ||
                !VersionedSaveDataRuntime.TryTrackPreparedSource(APISharedPlugin.PluginGuid, handle, out source, out reason))
                throw new InvalidOperationException(reason);
            CastleDirections.Initialize(module);
            ready = true;
        }

        internal static bool EnabledFor(bool multiplayer) => ready && (!multiplayer || agreed);

        private static bool SetupMode(int mode) => mode == 1 || mode == 99;

        private static byte[] Read() => ContinuationState.Capture(module, Marshal.ReadInt32(module, Tick));

        private static byte[] ReadHerds(bool includeAppearance) =>
            AnimalContinuation.CaptureWorld(module, Marshal.ReadInt32(module, Tick), includeAppearance);

        // Keep the raw digest for older peers. Only canonical, known envelopes may
        // supply a second comparison digest. Never rewrite a save or a repair payload.
        internal static byte[] ComparableSave(byte[] stored)
        {
            if (stored == null) return null;
            var record = VersionedSaveRecordCodec.Decode(stored, 4);
            if (record.Status != VersionedSaveRecordCodec.DecodeStatus.Valid ||
                record.RecordVersion < 2 || record.RecordVersion > 4 ||
                !record.Entries.TryGet(Animals, out var animals) || animals.Length < sizeof(int)) return null;

            int tick = BinaryPrimitives.ReadInt32LittleEndian(animals);
            int split;
            try
            {
                split = AnimalContinuation.ValidateWorld(animals, tick);
                if (record.Entries.TryGet(Key, out var state)) ContinuationState.Validate(state, tick);
                if (record.Entries.TryGet(Entrances, out var doors)) KeepEntrance.Validate(doors, tick);
            }
            catch (InvalidDataException) { return null; }

            var copy = (byte[])animals.Clone();
            if (!AnimalMovement.NormalizeChickenColours(copy.AsSpan(split))) return null;
            byte[] Encode() => VersionedSaveRecordCodec.Encode(record.RecordVersion,
                record.MinimumReaderVersion, System.Linq.Enumerable.ToList(record.Entries.Items));
            if (!stored.AsSpan().SequenceEqual(Encode())) return null;
            record.Entries.Set(Animals, copy);
            return Encode();
        }

        private static bool Capture(VersionedSaveWriter writer)
        {
            if (SetupMode(Marshal.ReadInt32(module, AutoTrade.ModeRva))) writer.Write(Key, Read());
            writer.Write(Animals, ReadHerds(includeAppearance: true));
            writer.Write(Entrances, KeepEntrance.Capture(Marshal.ReadInt32(module, Tick)));
            return true;
        }

        private static void Prepared(VersionedSaveLoad load)
        {
            Interlocked.Exchange(ref pending, null);
            Interlocked.Exchange(ref afterStart, null);
            Interlocked.Exchange(ref prepared, null);
            if (ready && load.MissionSessionId > 0 && source.TryGetCurrent(load, out var origin, out _))
                Volatile.Write(ref prepared, origin);
        }

        private static void Loaded(VersionedSaveLoad load)
        {
            var origin = Interlocked.Exchange(ref prepared, null);
            if (origin == null || load.MissionSessionId <= 0) return;
            if (load.Status != VersionedSaveLoadStatus.Restored) return;
            load.Entries.TryGetValue(Key, out var data);
            load.Entries.TryGetValue(Animals, out var herds);
            load.Entries.TryGetValue(Entrances, out var doors);
            if (data == null && herds == null && doors == null) return;
            Volatile.Write(ref pending, new Pending { Origin = origin, Session = load.MissionSessionId, Data = data, Herds = herds, Doors = doors });
        }

        // Runs inside the loader's engine monitor, before the first calendar pulse.
        internal static void CompleteNativeLoad(long session, MissionStartKind kind, bool multiplayer)
        {
            var item = Interlocked.Exchange(ref pending, null);
            if (!ready || kind != MissionStartKind.LoadedSave || item == null || item.Session != session ||
                (multiplayer && !agreed)) return;
            var expected = multiplayer ? VersionedSaveLoadSource.MultiplayerSave : VersionedSaveLoadSource.SaveGame;
            if (item.Origin.LoadSource != expected || !source.TryValidateCompleted(item.Origin, out _)) return;
            try
            {
                int tick = Marshal.ReadInt32(module, Tick);
                bool setup = item.Data != null && SetupMode(Marshal.ReadInt32(module, AutoTrade.ModeRva));
                if (setup) ContinuationState.Validate(item.Data, tick);
                if (item.Doors != null) KeepEntrance.Validate(item.Doors, tick);
                // Old archives have no herd entry. Never infer counters from a different session.
                if (item.Herds != null)
                {
                    int restored = AnimalContinuation.RestoreWorld(module, item.Herds, tick);
                    NativeApiLog.Info(logger, $"Animal herds restored={restored}.");
                }
                if (item.Doors != null)
                {
                    int doors = KeepEntrance.Restore(item.Doors, tick);
                    NativeApiLog.Info(logger, $"Keep entrances restored={doors}.");
                }
                if (!setup) return;
                int changes = ContinuationState.RestoreLords(item.Data);
                if (multiplayer) Volatile.Write(ref afterStart, item);
                else ContinuationState.RestoreRandom(module, item.Data);
                NativeApiLog.Info(logger, $"Simulation continuation loaded. Lords restored={changes}, random={item.Data[14]}.");
            }
            catch (InvalidDataException error)
            {
                if (multiplayer)
                {
                    SimulationAgreement.ReportFault(APISharedPlugin.PluginGuid, Name, "restore", error.Message);
                    throw new MissionLifecycleService.NativeAdmissionAbort(error.Message);
                }
                NativeApiLog.Warning(logger, error.Message);
            }
        }

        // StartSave and the deferred processMessage path both call postLoading
        // after their last seed exchange. The first public tick is too late,
        // because the native calendar has already consumed a random word.
        internal static void BeforePostLoading(long session)
        {
            var item = Interlocked.Exchange(ref afterStart, null);
            if (item == null || item.Session != session || !ready || !agreed) return;
            object engine = Internal.EngineMonitor.Current;
            if (engine == null) throw new InvalidOperationException("Missing engine monitor for continuation.");
            lock (engine)
            {
                ContinuationState.Validate(item.Data, Marshal.ReadInt32(module, Tick));
                if (ContinuationState.RestoreRandom(module, item.Data))
                    NativeApiLog.Info(logger, "Multiplayer simulation random stream restored before postLoading.");
            }
        }

        private static long RepairSession()
        {
            var world = MissionLifecycleService.ActiveContext;
            if (!ready || !agreed || world == null || !world.Mode.IsRealMultiplayer ||
                !MissionLifecycleService.HasStartedMission) return 0;
            if (!MultiplayerResyncDataNativeRuntime.HoldsEngineMonitor)
                throw new InvalidOperationException("Continuation repair requires the engine monitor.");
            return world.SessionId;
        }

        // The checkpoint digest changed, so require matching MP schema 5.
        // Save schema 4 and its legacy readers remain unchanged.
        private static byte[] CaptureCheckpoint() => CaptureWorld(includeAppearance: false);
        private static byte[] CaptureRepair() => CaptureWorld(includeAppearance: true);

        private static byte[] CaptureWorld(bool includeAppearance)
        {
            if (RepairSession() == 0) return Array.Empty<byte>();
            byte[] data = Read(), herds = ReadHerds(includeAppearance);
            byte[] doors = KeepEntrance.Capture(BinaryPrimitives.ReadInt32LittleEndian(data));
            byte[] result = new byte[data.Length + doors.Length + herds.Length];
            data.CopyTo(result, 0);
            doors.CopyTo(result, data.Length);
            herds.CopyTo(result, data.Length + doors.Length);
            return result;
        }

        private static Pending PrepareRepair(ReadOnlyMemory<byte> record)
        {
            long session = RepairSession();
            if (session == 0 && record.IsEmpty) return null;
            if (session == 0 || record.Length <= ContinuationState.Size + KeepEntrance.Size)
                throw new InvalidDataException("Unexpected continuation repair.");
            int tick = BinaryPrimitives.ReadInt32LittleEndian(record.Span);
            var data = record.Slice(0, ContinuationState.Size);
            var doors = record.Slice(ContinuationState.Size, KeepEntrance.Size);
            var herds = record.Slice(ContinuationState.Size + KeepEntrance.Size);
            KeepEntrance.Validate(doors.Span, tick);
            ContinuationState.Validate(data.Span, tick);
            AnimalContinuation.ValidateWorld(herds.Span, tick);
            return new Pending { Session = session, Data = data.ToArray(), Herds = herds.ToArray(), Doors = doors.ToArray() };
        }

        private static void CommitRepair(Pending item)
        {
            if (item == null) return;
            if (RepairSession() != item.Session || !SetupMode(Marshal.ReadInt32(module, AutoTrade.ModeRva)))
                throw new InvalidOperationException("Stale continuation repair.");
            int tick = Marshal.ReadInt32(module, Tick);
            ContinuationState.Validate(item.Data, tick);
            KeepEntrance.Validate(item.Doors, tick);
            int restored = AnimalContinuation.RestoreWorld(module, item.Herds, tick);
            int doors = KeepEntrance.Restore(item.Doors, tick);
            Interlocked.Exchange(ref afterStart, null);
            int changes = ContinuationState.RestoreLords(item.Data);
            bool random = ContinuationState.RestoreRandom(module, item.Data);
            NativeApiLog.Info(logger, $"Simulation continuation repaired. Lords restored={changes}, random={random}, herds={restored}, doors={doors}.");
        }
    }
}
