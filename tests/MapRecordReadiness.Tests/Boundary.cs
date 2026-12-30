using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Linq;
using System.Text;
using APIShared;
using APIShared.Savegames;

// Controlled managed/Steam/archive boundaries. Both production coordinators and the
// actual packet formatter/agreement are linked unchanged; no game or hook is loaded.
internal static class Boundary
{
    internal static Delegate MapHook, SaveHook, RefreshHook;
    internal static int MapStarts, SaveStarts, Captures, Popups, StartWithdrawals, SaveExchangeChecks;
    internal static bool MainThread = true, Prepare = true, SendOk = true, SaveVeto, SaveGuardWaiting;
    internal static bool CheckPreparedPacketRoutes;
    internal static bool MapAliasHookAvailable = true;
    internal static ulong Local = 2001, Host = 2001;
    internal static string Settings = "host-settings", Path;
    internal static FileHeader LookupHeader;
    internal static Func<string, bool, APIShared.Maps.MapLoadDecision> DecideMapLoad;
    internal static Action DuringCapture, DuringPrepare;
    internal static IReadOnlyList<SavegameRecordDigest> Records = Array.Empty<SavegameRecordDigest>();
    internal static IReadOnlyList<SavegameRecordDigest> SaveRecords = Array.Empty<SavegameRecordDigest>();
    internal static IReadOnlyList<string> UnknownSaveRecords = Array.Empty<string>();
    internal static byte[] HostSaveRecord;
    internal static byte[] AutoTradeSaveRecord;
    internal static readonly Dictionary<Type, Action<object, ulong>> Receivers = new Dictionary<Type, Action<object, ulong>>();
    internal static readonly List<object> Sent = new List<object>();
    internal static readonly List<string> Logs = new List<string>();
    internal static readonly List<string> Broadcast = new List<string>(), LocalChat = new List<string>(),
        WaitingBroadcast = new List<string>(), WaitingLocal = new List<string>();
    internal static readonly Queue<Action> Presented = new Queue<Action>();
    internal static void MapOriginal(Platform_Multiplayer self) { MapStarts++; }
    internal static void SaveOriginal(Platform_Multiplayer self, string name) { SaveStarts++; }
    // Vanilla re-reads the published start value from Steam on every refresh.
    internal static string PublishedStart;
    // One process-lived provider, as a consumer mod registers it; default means no customized launch.
    internal static APIShared.GameModes.CustomizedLaunchOrigin Origin;
    static Boundary() { APIShared.GameModes.CustomizedLaunchOrigins.Register("fixture.origin", () => Origin); }
    internal static bool RefreshOriginal(Platform_Multiplayer self, ref EngineInterface.MultiplayerSetupData setup,
        ref bool refreshTeams, ref bool settingsChanged, bool coop)
    { if (self.activeLobby != null) self.activeLobby.startGame = PublishedStart; return false; }
    internal static void Receive<T>(T packet, ulong sender) where T : class => Receivers[typeof(T)](packet, sender);
}
namespace BepInEx.Logging { public sealed class ManualLogSource { } }
namespace APIShared.Maps
{
    public static partial class MapLoadPolicy
    {
        internal static bool CanAlias => Boundary.MapAliasHookAvailable;

        private static bool TryInstallNativeAlias(out string diagnostic)
        {
            // The tests cover managed admission; IL installation belongs to the game boundary.
            diagnostic = null;
            return CanAlias;
        }
    }
}
namespace SHCDESE.API
{
    internal sealed class GameNetworkAPI
    {
        internal static readonly GameNetworkAPI Instance = new GameNetworkAPI();
        // These are the fields PacketRouteAgreement binds on the Extender boundary.
        private readonly Dictionary<Type, short> _typeToIdRegistry = new Dictionary<Type, short> { [typeof(SavegameLoadPacket)] = 1120 };
        private readonly object _registryLock = new object();
    }
}
namespace UnityEngine { internal sealed class Unused { } }
namespace Steamworks
{
    public struct CSteamID { public ulong m_SteamID; public CSteamID(ulong value) { m_SteamID = value; } }
    internal static class SteamUser { internal static CSteamID GetSteamID() => new CSteamID(Boundary.Local); }
    internal sealed class Callback<T>
    {
        internal static Callback<T> Create(Action<T> action) => new Callback<T>();
    }
    internal struct LobbyDataUpdate_t { internal ulong m_ulSteamIDLobby { get; } }
    internal struct LobbyChatUpdate_t { internal ulong m_ulSteamIDLobby { get; } }

    internal static class SteamMatchmaking
    {
        private const string RouteReportKey = "apishared_route_report";
        private static readonly Dictionary<(ulong Lobby, string Key), string> LobbyData = new();
        private static readonly Dictionary<(ulong Lobby, ulong Member, string Key), string> MemberData = new();
        private static readonly Dictionary<(ulong Observer, ulong Lobby, ulong Member), string> RouteReadbacks = new();
        internal static readonly List<(ulong Lobby, ulong Sender, string Report)> RouteWrites = new();
        // The default peer agrees with the local routes. Individual tests supply their own readback.
        internal static Func<string, string> PeerReport = report => report;
        internal static Func<string, string> PeerRequiredReport = report => report;

        internal static void Reset()
        {
            LobbyData.Clear();
            MemberData.Clear();
            RouteReadbacks.Clear();
            RouteWrites.Clear();
            DataRequests = 0;
            PeerReport = report => report;
            PeerRequiredReport = report => report;
        }

        private static ulong[] Members(CSteamID lobby) =>
            Platform_Multiplayer.Instance?.activeLobby is { } current && current.id.m_SteamID == lobby.m_SteamID
                ? LobbyReadinessSupport.ObservedHumans(current) : Array.Empty<ulong>();

        internal static int GetNumLobbyMembers(CSteamID lobby) => Members(lobby).Length;
        internal static CSteamID GetLobbyMemberByIndex(CSteamID lobby, int index) => new CSteamID(Members(lobby)[index]);
        internal static CSteamID GetLobbyOwner(CSteamID lobby) => new CSteamID(Boundary.Host);
        internal static bool SetLobbyData(CSteamID lobby, string key, string value)
        {
            if (key == "start" && value.Length == 0) Boundary.StartWithdrawals++;
            LobbyData[(lobby.m_SteamID, key)] = value;
            return true;
        }

        internal static int DataRequests;
        internal static bool RequestLobbyData(CSteamID lobby) { DataRequests++; return true; }

        internal static string GetLobbyData(CSteamID lobby, string key) =>
            LobbyData.GetValueOrDefault((lobby.m_SteamID, key), "");

        internal static void SetLobbyMemberData(CSteamID lobby, string key, string value)
        {
            MemberData[(lobby.m_SteamID, Boundary.Local, key)] = value;
            if (key == RouteReportKey) RouteWrites.Add((lobby.m_SteamID, Boundary.Local, value));
        }

        internal static void SetRouteReadback(ulong observer, CSteamID lobby, ulong sender, string report) =>
            RouteReadbacks[(observer, lobby.m_SteamID, sender)] = report;

        internal static string GetLobbyMemberData(CSteamID lobby, CSteamID member, string key)
        {
            if (key == RouteReportKey &&
                RouteReadbacks.TryGetValue((Boundary.Local, lobby.m_SteamID, member.m_SteamID), out string readback))
                return readback;
            if (MemberData.TryGetValue((lobby.m_SteamID, member.m_SteamID, key), out string value))
                return value;
            if (member.m_SteamID == Boundary.Local) return "";
            string local = MemberData.GetValueOrDefault((lobby.m_SteamID, Boundary.Local, key), "");
            return key switch
            {
                RouteReportKey => PeerReport(local),
                "apishared_route_required" => PeerRequiredReport(local),
                _ => "",
            };
        }
    }
    internal static class SteamFriends { internal static string GetFriendPersonaName(CSteamID id) => "peer-" + id.m_SteamID; }
}
public static class EngineInterface { public sealed class MultiplayerSetupData { } }
public sealed class Platform_Multiplayer
{
    public static Platform_Multiplayer Instance;
    public MPLobby activeLobby;
    public void HostStartGame() { }
    public void HostLoadGame(string name) { }
    public bool RefreshLobbyList(ref EngineInterface.MultiplayerSetupData setup, ref bool refreshTeams,
        ref bool settingsChanged, bool coopgame = false) => false;
    public sealed class MPLobby
    {
        public Steamworks.CSteamID id;
        public bool isHost, coopTrailGame, coopOrderSwapped;
        public int coopTrailID, coopSelectedMission;
        public string startGame;
        public string mapFileName = "readiness.map", crc = "17", settings = "native-settings", maxPlayers = "8", AIPlayers = "0", gameTypeCoop = "0", Aiv = "aiv";
        public readonly List<MPLobbyMember> members = new List<MPLobbyMember>();
        public string AIVDataChecksum() => Aiv;
        public int CountAIPlayers() => members.Count(member => member.id.m_SteamID < 1000);
        public int getThisPlayerFromSteamID(ulong id) => members.FindIndex(member => member.id.m_SteamID == id) + 1;
    }
    public sealed class MPLobbyMember { public Steamworks.CSteamID id; public bool SkirmishMember, dummyToBeKicked; }
}
public sealed class FileHeader { public string fileName, filePath; public uint crc; public int xPlaySaveChecksum, xPlaySaveTime; }
public sealed class MapFileManager
{
    public static readonly MapFileManager Instance = new MapFileManager();
    public FileHeader GetHeaderFromFileNameMP(string name, int crc) => Boundary.LookupHeader ?? new FileHeader { fileName = name, filePath = Boundary.Path, crc = (uint)crc };
    public FileHeader GetHeaderFromMpSaveFileName(string name) => new FileHeader { fileName = name, filePath = Boundary.Path, xPlaySaveChecksum = 1, xPlaySaveTime = 2 };
}
namespace CrusaderDE
{
    internal static class HUD_ConfirmationPopup { internal static void ShowConfirmationOKMessage(string title, Action ok, string reason) { Boundary.Popups++; } }
    internal sealed class FRONT_Multiplayer
    {
        private FileHeader selectedMPHeader;
        public Platform_Multiplayer.MPLobby currentLobby;
        internal void Select(FileHeader header){selectedMPHeader=header;}
    }
}
namespace MonoMod.RuntimeDetour
{
    internal sealed class HookConfig { internal bool ManualApply; }
    internal sealed class Hook : IDisposable
    {
        private readonly MethodInfo target;
        internal Hook(MethodInfo target, Delegate callback, HookConfig config)
        {
            this.target = target;
            if (target.Name == "HostStartGame") Boundary.MapHook = callback;
            else if (target.Name == "RefreshLobbyList") Boundary.RefreshHook = callback;
            else Boundary.SaveHook = callback;
        }
        internal T GenerateTrampoline<T>() => (T)(object)Delegate.CreateDelegate(typeof(T), typeof(Boundary).GetMethod(
            target.Name == "HostStartGame" ? nameof(Boundary.MapOriginal) :
            target.Name == "RefreshLobbyList" ? nameof(Boundary.RefreshOriginal) : nameof(Boundary.SaveOriginal),
            BindingFlags.Static | BindingFlags.NonPublic));
        internal void Apply() { }
        public void Dispose() { }
    }
}
namespace APIShared.Internal
{
    internal static class UnityMainThreadDispatch
    { internal static bool IsMainThread => Boundary.MainThread; internal static bool TryEnqueue(Action action) { Boundary.Presented.Enqueue(action); return true; } }
}
namespace APIShared.Presentation
{
    internal interface IUiFrameWorkRegistration { void SetContinuous(bool value); void CancelPending(); }
    internal sealed class Work : IUiFrameWorkRegistration { internal bool Continuous; public void SetContinuous(bool value) { Continuous = value; } public void CancelPending() { } }
    internal static class UiWorkRuntime
    {
        internal static readonly Dictionary<string, Action> Ticks = new Dictionary<string, Action>();
        internal static bool TryRegister(string owner, string id, Action action, int priority, out IUiFrameWorkRegistration work, out string reason)
        { Ticks.Add(id, action); work = new Work(); reason = ""; return true; }
    }
}
namespace APIShared.Networking
{
    internal sealed class NetworkMessage<T> { internal T Packet; internal ulong SenderSteamId; }
    internal sealed class MessageChannelOptions<T> { internal int MaximumBodyBytes; }
    internal sealed class SendResult { internal bool Submitted => Boundary.SendOk; internal string Reason => "send-failed"; }
    internal sealed class StableMessageChannel<T> where T : class
    {
        internal SendResult SendToLobby(T packet) { Boundary.Sent.Add(packet); return new SendResult(); }
        internal SendResult SendToSteamPeer(T packet, ulong id) { Boundary.Sent.Add(packet); return new SendResult(); }
    }
    internal sealed class NetworkClient
    {
        internal StableMessageChannel<T> RegisterStableMessage<T>(string id, ushort version,
            Action<NetworkMessage<T>> receive, MessageChannelOptions<T> options) where T : class
        { Boundary.Receivers.Add(typeof(T), (packet, sender) => receive(new NetworkMessage<T> { Packet = (T)packet, SenderSteamId = sender })); return new StableMessageChannel<T>(); }
    }
    internal static class StablePacketRuntime
    {
        internal static PacketRouteBackend AgreementBackend => PacketRouteBackend.Ready;
    }

    internal readonly struct PacketRouteKeys
    {
        internal string[] All => Array.Empty<string>();
        internal string[] Required => Array.Empty<string>();
    }

    internal struct StablePacketKey
    {
        internal string OwnerGuid => "";
        internal string RegistrationId => "";
        internal string Transport => "";
        internal int ProtocolVersion => 0;

        internal static bool TryDecode(byte[] bytes, out StablePacketKey key)
        {
            key = default;
            return false;
        }
    }
}
namespace APIShared.Economy
{
    // External production agreement only; the real save coordinator below remains under test.
    internal static class WorkerProductionAgreement
    {
        internal static bool Waiting,Blocked;
        internal static int Checks;
        internal static string SavePath;
        internal static string PreparedDataPath=>SavePath;
        internal static void SetPreparedDataPath(string path){SavePath=path;}
        internal static void SetPreparedSavePath(string path){SavePath=path;}
        internal static bool TryPrepareSaveAdmission(string path,out bool waiting,out string diagnostic)
        {Checks++;SavePath=path;waiting=Waiting;diagnostic=Blocked?"production rejected":"production pending";return !Waiting&&!Blocked;}
    }
}
namespace APIShared.Lobby
{
    internal enum LobbyLaunchGuardState { Ready, Waiting, Rejected }
    internal enum LobbyLaunchOperation { Ready, PreparedSave }

    internal sealed class LobbyLaunchGuardContext
    {
        internal bool RequiresPeerAgreement { get; init; }
        internal LobbyLaunchOperation Operation { get; init; }
    }

    internal sealed class LobbyStateSnapshot
    {
        internal ulong? LobbyId { get; init; }
        internal bool PreserveForMapTransition { get; init; }
    }

    internal sealed class RouteLobbyObserver
    {
        internal bool TryRegisterObserver(string id, Action<LobbyStateSnapshot> observe, out RouteLobbyDiagnostic diagnostic)
        {
            diagnostic = null;
            return true;
        }
    }

    internal sealed class RouteLobbyDiagnostic { internal string Reason => "Fixture registration failed."; }

    internal readonly struct LobbyLaunchGuardResult
    {
        internal static LobbyLaunchGuardResult Waiting(string reason) => new(LobbyLaunchGuardState.Waiting, reason);
        internal static LobbyLaunchGuardResult Rejected(string reason) => new(LobbyLaunchGuardState.Rejected, reason);
        internal LobbyLaunchGuardResult(LobbyLaunchGuardState state, string reason) { State = state; Reason = reason; }
        internal LobbyLaunchGuardState State { get; }
        internal string Reason { get; }
    }
    internal readonly struct LobbyLaunchGuardDecision
    {
        private readonly LobbyLaunchGuardResult routes;

        internal LobbyLaunchGuardDecision(LobbyLaunchGuardResult routes) => this.routes = routes;
        internal bool Blocked => Boundary.SaveVeto || routes.State == LobbyLaunchGuardState.Rejected || Waiting;
        internal bool Waiting => !Boundary.SaveVeto && routes.State != LobbyLaunchGuardState.Rejected &&
            (Boundary.SaveGuardWaiting || routes.State == LobbyLaunchGuardState.Waiting);
        internal string Reason => routes.Reason ?? (Waiting ? "fixture simulation acknowledgement pending" : "fixture save veto");
    }
    internal static class LobbyLaunchStatus
    {
        internal static void ClearPreparationWaiting() { }
        internal static void RequestRefresh() { }
        internal static void ReportPreparationWaiting(BepInEx.Logging.ManualLogSource fallback, string text, string detail,
            ulong lobbyId, bool broadcast, bool showLocal)
        {
            Boundary.Logs.Add(detail + ": " + text);
            if (broadcast) Boundary.WaitingBroadcast.Add(text);
            if (showLocal) Boundary.WaitingLocal.Add(text);
        }
        internal static void ReportPreparationBlocked(BepInEx.Logging.ManualLogSource fallback, string text, string detail,
            ulong lobbyId, bool broadcast, bool showLocal)
        {
            Boundary.Logs.Add(detail + ": " + text);
            if (broadcast) Boundary.Broadcast.Add(text);
            if (showLocal) Boundary.LocalChat.Add(text);
        }
        internal static void ReportPreparationWarning(BepInEx.Logging.ManualLogSource fallback, string text, string detail,
            ulong lobbyId, bool broadcast, bool writeLog = true)
        {
            if (writeLog) Boundary.Logs.Add(detail + ": " + text);
            if (broadcast) Boundary.Broadcast.Add(text);
        }
        internal static void WriteAttemptError(BepInEx.Logging.ManualLogSource target, string text, string detail)
            => Boundary.Logs.Add(text + "; " + detail);
    }
    internal static class LobbyLaunchGuards
    {
        private static Func<LobbyLaunchGuardContext, LobbyLaunchGuardResult> packetRoutes;

        internal static bool TryRegisterReadiness(string owner, string id,
            Func<LobbyLaunchGuardContext, LobbyLaunchGuardResult> guard, out string error, int priority)
        {
            packetRoutes = guard;
            error = null;
            return true;
        }

        internal static LobbyLaunchGuardDecision EvaluatePreparedMultiplayerLoad(int humans) =>
            new(Boundary.CheckPreparedPacketRoutes
                ? packetRoutes(new LobbyLaunchGuardContext
                {
                    RequiresPeerAgreement = humans > 1,
                    Operation = LobbyLaunchOperation.PreparedSave,
                })
                : default);
    }
}
namespace APIShared.Multiplayer
{
    internal static class SimulationAgreement
    {
        internal static bool AutomaticRepairAgreed;
        internal static bool IsAutomaticRepairAgreed(ulong lobbyId) => AutomaticRepairAgreed;
        internal static Lobby.LobbyLaunchGuardResult AdvancePreparedSaveExchange(ulong lobbyId)
        {
            Boundary.SaveExchangeChecks++;
            return Boundary.SaveGuardWaiting
                ? new Lobby.LobbyLaunchGuardResult(Lobby.LobbyLaunchGuardState.Waiting, "fixture simulation acknowledgement pending")
                : default;
        }
    }
}
namespace APIShared.ModSettings { internal static class ModSettingsApplication { internal static bool PrepareLaunch() { Boundary.DuringPrepare?.Invoke(); return Boundary.Prepare; } } }
namespace APIShared.Savegames
{
    internal static class VersionedSaveDataRuntime
    {
        internal static SavegameMismatchPolicy GetSaveMismatchPolicy(string owner, string identifier) =>
            identifier == "fixture-construction" ? SavegameMismatchPolicy.RequireMatch :
            identifier == "fixture-automatic" ? SavegameMismatchPolicy.AutomaticRepair : SavegameMismatchPolicy.Advisory;
        internal static IReadOnlyList<SavegameRecordDigest> CaptureMapSimulationDigests(string path)
        { Boundary.Captures++; Boundary.DuringCapture?.Invoke(); return Boundary.Records; }
        internal static IReadOnlyList<SavegameRecordDigest> CaptureSimulationDigests(string path) => Boundary.SaveRecords;
        internal static byte[] ReadHostSaveRecord(string path, string identifier, int maximumBytes) =>
            identifier == SavegameLoadCoordinator.AutoTradeHostRecordIdentifier ? Boundary.AutoTradeSaveRecord : Boundary.HostSaveRecord;
        internal static void ValidateAiHostSaveRecord(byte[] bytes) { }
        internal static bool DecodeAutoTradeHostSaveRecord(byte[] bytes) => bytes.Length == 1 && bytes[0] <= 1
            ? bytes[0] == 1 : throw new InvalidDataException("Invalid AutoTrade stub record.");
        internal static IReadOnlyList<string> FindUnknownSaveRecords(string path) => Boundary.UnknownSaveRecords;
    }
}
namespace APIShared
{
    internal static class ApiShared
    {
        internal static Client Current { get; } = new Client();
        internal static Client ForMod(string owner) => new Client();
    }

    internal sealed class Client
    {
        internal readonly Networking.NetworkClient Network = new Networking.NetworkClient();

        internal bool TryGetLobbyState(string owner, out Lobby.RouteLobbyObserver observer, out Lobby.RouteLobbyDiagnostic diagnostic)
        {
            observer = new Lobby.RouteLobbyObserver();
            diagnostic = null;
            return true;
        }
    }

    internal static class MissionLifecycleService { internal static bool HasContext => false; }
    internal static class APISharedPlugin { internal const string PluginGuid = "APIShared-Test"; }
    internal static class NativeApiLog
    { internal static void Info(object log, string text) { Boundary.Logs.Add(text); } internal static void Debug(object log, string text) { Boundary.Logs.Add(text); } internal static void Error(object log, string text) { Boundary.Logs.Add(text); } internal static void Warning(object log, string text) { Boundary.Logs.Add(text); } }
    internal sealed class SavegameModSettingsRecord { internal readonly Dictionary<string, int> Mods = new Dictionary<string, int>(); }
    internal static class SavegameModSettings
    {
        internal static string CaptureHostFingerprint() => SavegameLoadAgreement.Fingerprint(CaptureHostSettingsForReadiness());
        internal static Dictionary<string, Dictionary<string, byte[]>> CaptureHostSettingsForReadiness() =>
            new Dictionary<string, Dictionary<string, byte[]>> {
                ["fixture.mod"] = new Dictionary<string, byte[]> { ["HostSetting"] = Encoding.UTF8.GetBytes(Boundary.Settings) }
            };
        internal static SavegameModSettingsRecord PrepareHostSave(string path) => null;
        internal static void PublishPreparedHostValues() { }
        internal static void RepublishRequiredPerPlayerReports(ulong preparedLobbyId) { }
        internal static void CancelLoadChoice() { }
        internal static void ClearRejectedNativeLoadRecord() { }
        internal static void AcceptPreparedClient(string path, SavegameModSettingsRecord record) { }
        internal static bool TryDeserialize(byte[] bytes, out SavegameModSettingsRecord record) { record = null; return false; }
    }
}
