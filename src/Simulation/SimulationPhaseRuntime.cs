using System;
using Snapshot = APIShared.Simulation.SimulationPhaseSnapshot;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Multiplayer;
using APIShared.NativeSites;
using APIShared.Savegames;
using BepInEx.Logging;
using SHCDESE.API.LowLevel;

namespace APIShared.Simulation
{
    // FBCB9319, RECRUIT_TRANSFORMATION.md / Three player selectors and calendar phase.
    // Vanilla saves the selectors but resets their parent clock. Neither map tick nor
    // selector residues identify the phase after calendar stops or previous loads.
    internal static class SimulationPhaseRuntime
    {
        private const string Name = "simulation-phase", Feature = Name + "-v1", Key = "clock";
        private const int Tick = 0x3665F58, Phase = 0x3A0FA28, FirstSelector = 0x382D078;
        private static IntPtr module;
        private static ManualLogSource logger;
        private static volatile bool ready, agreed;
        private static VersionedSavePreparedSource source;
        private static VersionedSavePreparedOrigin prepared;
        private static PendingLoad pending;

        private sealed class PendingLoad
        {
            internal readonly VersionedSavePreparedOrigin Origin;
            internal readonly Snapshot Clock;
            internal PendingLoad(VersionedSavePreparedOrigin origin, Snapshot clock)
            {
                Origin = origin;
                Clock = clock;
            }
        }

        internal static void RegisterAgreement() =>
            SimulationAgreement.Register(APISharedPlugin.PluginGuid, Feature, false, () => ready, enabled => agreed = enabled);

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase) ||
                context.ModuleHandle == IntPtr.Zero || context.Memory.Length < Phase + sizeof(int))
                throw new InvalidOperationException("Unsupported native simulation clock.");
            module = context.ModuleHandle;
            logger = log;
            NativeIndirectEntry.VerifyBytes(IntPtr.Add(module, 0xD1ADA),
                new byte[] { 0x44, 0x8B, 0x81, 0x18, 0x38, 0x3A, 0 });
            // The calendar function entry can be detoured. Verify the three reset
            // stores in its body without depending on the entry's instruction layout.
            NativeIndirectEntry.VerifyBytes(IntPtr.Add(module, 0xCE381),
                new byte[] { 0x44, 0x89, 0x91, 0x68, 0x0E, 0x1C, 0 });
            NativeIndirectEntry.VerifyBytes(IntPtr.Add(module, 0xCE3B6),
                new byte[] { 0x44, 0x89, 0x91, 0x6C, 0x0E, 0x1C, 0 });
            NativeIndirectEntry.VerifyBytes(IntPtr.Add(module, 0xCE3DD),
                new byte[] { 0x44, 0x89, 0x91, 0x70, 0x0E, 0x1C, 0 });
            if (!MultiplayerResync.TryRegister<Snapshot>(APISharedPlugin.PluginGuid, Name, 1, Snapshot.Size,
                CaptureRepair, PrepareRepair, CommitRepair, out string reason, checkpoint: CaptureRepair, automatic: true))
                throw new InvalidOperationException(reason);
            var save = new VersionedSaveDataRegistration(APISharedPlugin.PluginGuid, Name, 1, 1,
                new[] { Key }, Capture, Loaded)
            {
                Prepared = Prepared, SimulationRelevant = true, RequireMatchingMultiplayerSave = true,
                Scope = VersionedSaveScope.SaveGames, RequireAtomicWrite = true
            };
            if (!VersionedSaveData.TryRegister(save, out var handle, out reason) ||
                !VersionedSaveDataRuntime.TryTrackPreparedSource(APISharedPlugin.PluginGuid, handle, out source, out reason))
                throw new InvalidOperationException(reason);
            ready = true;
        }

        private static Snapshot Read(long session) => new Snapshot(session, Marshal.ReadInt32(module, Tick),
            Marshal.ReadInt32(module, Phase), Marshal.ReadInt32(module, FirstSelector),
            Marshal.ReadInt32(module, FirstSelector + 4), Marshal.ReadInt32(module, FirstSelector + 8));

        private static bool Capture(VersionedSaveWriter writer)
        {
            // Atomic capture runs under EngineInterface.threadLock before native serialization.
            writer.Write(Key, Read(0).Encode());
            return true;
        }

        private static void Prepared(VersionedSaveLoad load)
        {
            Interlocked.Exchange(ref pending, null);
            Interlocked.Exchange(ref prepared, null);
            if (ready && load.Status == VersionedSaveLoadStatus.Restored && load.MissionSessionId > 0 &&
                source.TryGetCurrent(load, out var origin, out _))
                Volatile.Write(ref prepared, origin);
        }

        private static void Loaded(VersionedSaveLoad load)
        {
            var origin = Interlocked.Exchange(ref prepared, null);
            if (origin == null || load.Status != VersionedSaveLoadStatus.Restored || load.MissionSessionId <= 0) return;
            if (!load.Entries.TryGetValue(Key, out var bytes)) throw new InvalidDataException("Missing simulation clock.");
            Volatile.Write(ref pending, new PendingLoad(origin, Snapshot.Decode(load.MissionSessionId, bytes)));
        }

        // Successful native load, still inside the loader's engine monitor. Public
        // mission-start observers can run after the first simulation update in SP.
        internal static void CompleteNativeLoad(long session, MissionStartKind kind, bool multiplayer)
        {
            var candidate = Interlocked.Exchange(ref pending, null);
            if (kind != MissionStartKind.LoadedSave || candidate == null || !ready || (multiplayer && !agreed)) return;
            var saved = candidate.Clock;
            var expected = multiplayer ? VersionedSaveLoadSource.MultiplayerSave : VersionedSaveLoadSource.SaveGame;
            if (saved.Session != session || candidate.Origin.LoadSource != expected ||
                !source.TryValidateCompleted(candidate.Origin, out _)) return;
            if (saved.Matches(Read(session)))
            {
                Marshal.WriteInt32(module, Phase, saved.Position);
                NativeApiLog.Info(logger, $"Simulation phase restored at tick {saved.MapTick}: {saved.Position}.");
                return;
            }
            const string message = "Simulation clock does not match the loaded tick and selectors.";
            if (multiplayer)
            {
                SimulationAgreement.ReportFault(APISharedPlugin.PluginGuid, Feature, "restore", message);
                throw new MissionLifecycleService.NativeAdmissionAbort(message);
            }
            NativeApiLog.Warning(logger, message);
        }

        private static long RepairSession()
        {
            var world = MissionLifecycleService.ActiveContext;
            if (!ready || !agreed || world == null || !world.Mode.IsRealMultiplayer ||
                !MissionLifecycleService.HasStartedMission) return 0;
            if (!MultiplayerResyncDataNativeRuntime.HoldsEngineMonitor)
                throw new InvalidOperationException("Simulation clock repair requires the engine monitor.");
            return world.SessionId;
        }

        private static byte[] CaptureRepair()
        {
            long session = RepairSession();
            return session == 0 ? Array.Empty<byte>() : Read(session).Encode();
        }

        private static Snapshot PrepareRepair(ReadOnlyMemory<byte> record)
        {
            long session = RepairSession();
            if (session == 0 && record.IsEmpty) return null;
            if (session == 0) throw new InvalidDataException("Unexpected simulation clock repair.");
            return Snapshot.Decode(session, record.Span);
        }

        private static void CommitRepair(Snapshot value)
        {
            if (value == null) return;
            if (RepairSession() != value.Session || Marshal.ReadInt32(module, Tick) != value.MapTick)
                throw new InvalidOperationException("Stale simulation clock repair.");
            // Native world transfer has completed. Restore the host's whole scheduling tuple.
            Marshal.WriteInt32(module, FirstSelector, value.Fast);
            Marshal.WriteInt32(module, FirstSelector + 4, value.Week);
            Marshal.WriteInt32(module, FirstSelector + 8, value.Month);
            Marshal.WriteInt32(module, Phase, value.Position);
            NativeApiLog.Info(logger, $"Simulation phase resynced at tick {value.MapTick}: {value.Position}.");
        }
    }
}
