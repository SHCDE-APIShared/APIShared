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
    // FBCB9319, TAX_DONATION_SETTLEMENT.md. StartSave initializes the native
    // setup to Balanced. Reapplying the entire setup would reset other live state.
    internal static class AdvantageRuntime
    {
        private const string Name = "simulation-advantage", Key = "fairness";
        private const int Fairness = 0x87ECAD0, Tick = 0x3665F58;
        private static IntPtr module;
        private static ManualLogSource logger;
        private static volatile bool ready, agreed;
        private static VersionedSavePreparedSource source;
        private static VersionedSavePreparedOrigin prepared;
        private static Pending pending;

        private sealed class Pending
        {
            internal VersionedSavePreparedOrigin Origin;
            internal long Session;
            internal byte[] Data;
        }

        internal static void RegisterAgreement() =>
            SimulationAgreement.Register(APISharedPlugin.PluginGuid, Name, false, () => ready, enabled => agreed = enabled);

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase) ||
                context.ModuleHandle == IntPtr.Zero || context.Memory.Length < Fairness + sizeof(int))
                throw new InvalidOperationException("Unsupported native advantage layout.");
            module = context.ModuleHandle;
            logger = log;
            NativeIndirectEntry.VerifyBytes(IntPtr.Add(module, 0xCBD21),
                new byte[] { 0x8B, 0x0D, 0xA9, 0x0D, 0x72, 0x08, 0x83, 0xF9, 0x04, 0x74, 0x28, 0x83, 0xF9, 0x05 });
            if (!MultiplayerResync.TryRegister<Pending>(APISharedPlugin.PluginGuid, Name, 1, 5,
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

        private static bool SetupMode(int mode) => mode == 1 || mode == 99;

        // Zero explicitly marks an inapplicable or unknown setup. It must not
        // trigger legacy recovery or be interpreted as a balanced game.
        internal static byte[] Encode(int tick, int mode, int value)
        {
            var bytes = new byte[5];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, tick);
            if (SetupMode(mode) && value >= 1 && value <= 5) bytes[4] = (byte)value;
            return bytes;
        }

        internal static int? Decode(ReadOnlySpan<byte> bytes, int tick)
        {
            if (bytes.Length != 5 || bytes[4] > 5 || BinaryPrimitives.ReadInt32LittleEndian(bytes) != tick)
                throw new InvalidDataException("Invalid or stale simulation advantage record.");
            return bytes[4] == 0 ? (int?)null : bytes[4];
        }

        private static byte[] Read() => Encode(Marshal.ReadInt32(module, Tick),
            Marshal.ReadInt32(module, AutoTrade.ModeRva), Marshal.ReadInt32(module, Fairness));

        private static bool Capture(VersionedSaveWriter writer)
        {
            writer.Write(Key, Read());
            return true;
        }

        private static void Prepared(VersionedSaveLoad load)
        {
            Interlocked.Exchange(ref pending, null);
            Interlocked.Exchange(ref prepared, null);
            if (ready && load.MissionSessionId > 0 && source.TryGetCurrent(load, out var origin, out _))
                Volatile.Write(ref prepared, origin);
        }

        private static void Loaded(VersionedSaveLoad load)
        {
            var origin = Interlocked.Exchange(ref prepared, null);
            if (origin == null || load.MissionSessionId <= 0) return;
            byte[] data = null;
            if (load.Status == VersionedSaveLoadStatus.Restored)
            {
                if (!load.Entries.TryGetValue(Key, out data)) throw new InvalidDataException("Missing advantage entry.");
            }
            else if (load.Status != VersionedSaveLoadStatus.NoRecord || origin.HasRecord) return;
            Volatile.Write(ref pending, new Pending { Origin = origin, Session = load.MissionSessionId, Data = data });
        }

        // Runs inside the loader's engine monitor, before the first calendar pulse.
        internal static void CompleteNativeLoad(long session, MissionStartKind kind, string file, bool multiplayer)
        {
            var item = Interlocked.Exchange(ref pending, null);
            if (!ready || kind != MissionStartKind.LoadedSave || item == null || item.Session != session ||
                (multiplayer && !agreed) || !SetupMode(Marshal.ReadInt32(module, AutoTrade.ModeRva))) return;
            var expected = multiplayer ? VersionedSaveLoadSource.MultiplayerSave : VersionedSaveLoadSource.SaveGame;
            if (item.Origin.LoadSource != expected || !source.TryValidateCompleted(item.Origin, out _)) return;
            try
            {
                int? value = item.Data != null ? Decode(item.Data, Marshal.ReadInt32(module, Tick)) :
                    multiplayer ? null : AutoTrade.LegacyAdvantage(session, file);
                Apply(value, item.Data == null ? "legacy skirmish" : "save");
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

        private static void Apply(int? value, string route)
        {
            if (!value.HasValue) return;
            int before = Marshal.ReadInt32(module, Fairness);
            if (before != value.Value) Marshal.WriteInt32(module, Fairness, value.Value);
            NativeApiLog.Info(logger, $"Simulation advantage ({route}): {before} -> {value.Value}.");
        }

        private static long RepairSession()
        {
            var world = MissionLifecycleService.ActiveContext;
            if (!ready || !agreed || world == null || !world.Mode.IsRealMultiplayer ||
                !MissionLifecycleService.HasStartedMission) return 0;
            if (!MultiplayerResyncDataNativeRuntime.HoldsEngineMonitor)
                throw new InvalidOperationException("Advantage repair requires the engine monitor.");
            return world.SessionId;
        }

        private static byte[] CaptureRepair() => RepairSession() == 0 ? Array.Empty<byte>() : Read();

        private static Pending PrepareRepair(ReadOnlyMemory<byte> record)
        {
            long session = RepairSession();
            if (session == 0 && record.IsEmpty) return null;
            if (session == 0 || record.Length != 5 || record.Span[4] > 5)
                throw new InvalidDataException("Unexpected advantage repair.");
            return new Pending { Session = session, Data = record.ToArray() };
        }

        private static void CommitRepair(Pending item)
        {
            if (item == null) return;
            if (RepairSession() != item.Session || !SetupMode(Marshal.ReadInt32(module, AutoTrade.ModeRva)))
                throw new InvalidOperationException("Stale advantage repair.");
            Apply(Decode(item.Data, Marshal.ReadInt32(module, Tick)), "resync");
        }
    }
}
