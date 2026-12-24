using System;
using System.Linq;
using System.Threading;
using APIShared.Internal;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace APIShared.Presentation
{
    /// <summary>Process-lived opt-in to advance a normal singleplayer tick after accepted world mouse input.</summary>
    public sealed class InputTickAdvanceRegistration
    {
        internal volatile bool Enabled, AllowBusy;
        internal volatile int LateMilliseconds;

        /// <summary>Opt in to queuing behind an ordinary running tick and an optional late
        /// Unity buffer drain. Zero disables the drain. The 0-15 ms budget bounds the wait
        /// for publication, excluding rendering. Call from any thread. Both default off.</summary>
        public void ConfigurePresentation(bool allowRunningTick, int waitMilliseconds)
        {
            if (waitMilliseconds < 0 || waitMilliseconds > 15) throw new ArgumentOutOfRangeException(nameof(waitMilliseconds));
            AllowBusy = allowRunningTick;
            LateMilliseconds = waitMilliseconds;
        }
        internal InputTickAdvanceRegistration() { }

        /// <summary>Changes logical activation. Unity owns input capture and never replays input.</summary>
        public void SetEnabled(bool enabled) => Enabled = enabled;
    }

    public static partial class SinglePlayerTickScheduling
    {
        // Due and Publishing track an ordinary tick that still owes Unity a picture,
        // but no longer owes the timer a credit. Cancellation must leave that tick queued.
        private enum InputAdvance { None, Pending, Running, Repay, Due, Publishing }

        private const string InputPatchId = "singleplayer-input-advance";
        private static InputTickAdvanceRegistration inputRegistration;
        private static string inputOwner;
        private static volatile Exception inputInstallError;
        private static ModApiClient inputClient;
        private static IMissionPlayStateReadinessCapability inputReadiness;
        private static Director inputDirector;
        private static MissionContext inputMission;
        private static InputAdvance inputAdvance;
        private static bool inputTimerCredit;
        [ThreadStatic] private static Director inputClaim;
        [ThreadStatic] private static MemoryBuffers.MemBuffer inputBuffer;
        [ThreadStatic] private static bool inputPublished;

        private static AccessTools.FieldRef<EditorDirector, DateTime> leftStateTime;
        private static AccessTools.FieldRef<EditorDirector, bool> leftStateRead, rightDown, rightUp;
        private static AccessTools.FieldRef<EditorDirector, int> leftState;
        private static MouseEdges capturedEdges;
        private static int capturedFrame = -1;
        private static EditorDirector capturedEditor;
        private static MissionContext capturedMission;
        private static bool legacyClockChecked;
        private static int lateFrame = -1, publication;
        private static AccessTools.FieldRef<Director, Action> pendingCallback;
        private static AccessTools.FieldRef<Director, DateTime> lastGui;

        /// <summary>Register one process-lifetime owner in plugin Awake, before Director starts its worker.
        /// This registration shares the clock with the independent high-speed owner. Input advances only
        /// after Unity updates have finished, with a ready local mission and a free write buffer. The worker must be idle unless opted in.
        /// Registration starts disabled. A legacy conflicting clock or an unavailable hook yields a diagnostic.</summary>
        public static bool TryRegisterInputAdvance(string pluginGuid, out InputTickAdvanceRegistration registration, out string reason)
        {
            registration = null;
            reason = null;
            if (string.IsNullOrWhiteSpace(pluginGuid) || !UnityMainThreadDispatch.IsMainThread)
            {
                reason = "An owner GUID and the Unity startup thread are required.";
                return false;
            }
            lock (Gate)
            {
                if (inputInstallError != null)
                {
                    reason = inputInstallError.GetBaseException().Message;
                    return false;
                }
                if (inputRegistration != null)
                {
                    if (string.Equals(inputOwner, pluginGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        registration = inputRegistration;
                        return true;
                    }
                    reason = "Input tick advance is already registered by " + inputOwner;
                    return false;
                }
                try
                {
                    CheckLegacyClock();
                    if (!installed)
                    {
                        if (failure != null) throw failure;
                        try { Install(); }
                        catch (Exception error) { failure = error; throw; }
                    }
                    if (!renderReleaseReady) throw new InvalidOperationException("The read-buffer release hook is unavailable.");
                    InstallInput();
                    inputClient = ApiShared.ForMod(pluginGuid);
                    inputOwner = pluginGuid;
                    Volatile.Write(ref inputRegistration, new InputTickAdvanceRegistration());
                    registration = inputRegistration;
                    return true;
                }
                catch (Exception error)
                {
                    inputInstallError = error;
                    reason = error.GetBaseException().Message;
                    return false;
                }
            }
        }

        private static void CheckLegacyClock()
        {
            if (Chainloader.PluginInfos.TryGetValue("xcara.truegamespeedde", out var info) &&
                info.Metadata.Version < new Version(0, 5, 0))
                throw new InvalidOperationException("True Game Speed before 0.5.0 patches the same timer and buffer paths.");
            if (Harmony.GetPatchInfo(Method(typeof(Director), "MyFixedUpdate", typeof(object)))?.Owners.Contains(
                "xcara.truegamespeedde") == true)
                throw new InvalidOperationException("A legacy True Game Speed timer patch is active.");
        }

        private static void InstallInput()
        {
            pendingCallback = AccessTools.FieldRefAccess<Director, Action>(Field(typeof(Director), "postUpdateCallback", typeof(Action)));
            lastGui = AccessTools.FieldRefAccess<Director, DateTime>(Field(typeof(Director), "lastNoesisGUICheck", typeof(DateTime)));
            leftStateTime = AccessTools.FieldRefAccess<EditorDirector, DateTime>(Field(typeof(EditorDirector), "mouseStateSetTime", typeof(DateTime)));
            leftStateRead = AccessTools.FieldRefAccess<EditorDirector, bool>(Field(typeof(EditorDirector), "stateRead", typeof(bool)));
            leftState = AccessTools.FieldRefAccess<EditorDirector, int>(Field(typeof(EditorDirector), "leftMouseStateForEngine", typeof(int)));
            rightDown = AccessTools.FieldRefAccess<EditorDirector, bool>(Field(typeof(EditorDirector), "rightDownForEngine", typeof(bool)));
            rightUp = AccessTools.FieldRefAccess<EditorDirector, bool>(Field(typeof(EditorDirector), "rightUpForEngine", typeof(bool)));
            Type type = typeof(SinglePlayerTickScheduling);
            var harmony = new Harmony(APISharedPlugin.PluginGuid + "." + InputPatchId);
            harmony.Patch(Method(typeof(EditorDirector), "Update"),
                prefix: new HarmonyMethod(type, nameof(BeginMouseInput)) { priority = Priority.First },
                postfix: new HarmonyMethod(type, nameof(EndMouseInput)) { priority = Priority.Last });
            harmony.Patch(Method(typeof(Director), nameof(Director.SetPausedState), typeof(bool)),
                prefix: Hook(nameof(PauseInput)));
            Application.onBeforeRender += AdvanceAfterUnityUpdates;
        }

        private readonly struct MouseEdges
        {
            internal MouseEdges(EditorDirector editor)
            {
                LeftTime = leftStateTime(editor);
                Left = leftState(editor);
                RightDown = rightDown(editor);
                RightUp = rightUp(editor);
                Active = true;
            }

            internal readonly DateTime LeftTime;
            internal readonly int Left;
            internal readonly bool Active, RightDown, RightUp;
        }

        private static void BeginMouseInput(EditorDirector __instance, out MouseEdges __state)
        {
            __state = default;
            if (inputRegistration?.Enabled == true && UnityMainThreadDispatch.IsMainThread &&
                FatControler.currentScene == Enums.SceneIDS.ActualMainGame && IsInputMode(Director.instance))
                __state = new MouseEdges(__instance);
        }

        private static void EndMouseInput(EditorDirector __instance, MouseEdges __state, bool __runOriginal)
        {
            if (!__state.Active || !__runOriginal) return;
            var after = new MouseEdges(__instance);
            bool left = after.LeftTime != __state.LeftTime && (after.Left == 1 || after.Left == 3);
            bool down = !__state.RightDown && after.RightDown;
            bool up = !__state.RightUp && after.RightUp;
            if (!left && !down && !up) return;
            if (inputReadiness == null && !inputClient.TryGetMissionPlayStateReadiness(out inputReadiness, out _)) return;
            var mission = inputReadiness.Current;
            if (mission == null) return;
            capturedEditor = __instance;
            capturedFrame = Time.frameCount;
            capturedMission = mission;
            capturedEdges = after;
            capturedLeft = left;
            capturedDown = down;
            capturedUp = up;
        }

        private static bool capturedLeft, capturedDown, capturedUp;

        private static void AdvanceAfterUnityUpdates()
        {
            var editor = capturedEditor;
            if (ReferenceEquals(editor, null)) return;
            capturedEditor = null;
            if (capturedFrame != Time.frameCount || inputRegistration?.Enabled != true ||
                !Application.isFocused || !ReferenceEquals(editor, EditorDirector.instance) ||
                FatControler.currentScene != Enums.SceneIDS.ActualMainGame) return;
            if (!legacyClockChecked)
            {
                legacyClockChecked = true;
                try { CheckLegacyClock(); }
                catch (InvalidOperationException error)
                {
                    inputInstallError = error;
                    RuntimeHealth.Failure(RuntimeHealth.ProcessLogger, "Presentation/" + InputPatchId, false, error.Message);
                }
            }
            if (inputInstallError != null) return;
            var director = Director.instance;
            int before = Volatile.Read(ref publication);
            lock (Gate)
            {
                if (!ReferenceEquals(capturedMission, inputReadiness.Current)) return;
                // Later Unity input observers may already have consumed/replaced the edge.
                if (!(capturedLeft && !leftStateRead(editor) && leftStateTime(editor) == capturedEdges.LeftTime &&
                      leftState(editor) == capturedEdges.Left) &&
                    !(capturedDown && rightDown(editor)) && !(capturedUp && rightUp(editor))) return;
                if (!TryQueueInputAdvance(director)) return;
                inputMission = capturedMission;
            }
            int budget = inputRegistration.LateMilliseconds;
            if (budget == 0 || lateFrame == capturedFrame || readLease.InUpdate || pendingCallback(director) != null) return;
            lateFrame = capturedFrame;
            long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + budget * System.Diagnostics.Stopwatch.Frequency / 1000;
            while (Volatile.Read(ref publication) == before)
            {
                if (System.Diagnostics.Stopwatch.GetTimestamp() >= deadline) return;
                Thread.Sleep(0);
            }
            if (!IsInputMode(director) || !ReferenceEquals(capturedMission, inputReadiness.Current) ||
                !ReferenceEquals(director, Director.instance) || pendingCallback(director) != null) return;
            try { DrainInputPictures(director); }
            catch (Exception error)
            {
                inputRegistration.LateMilliseconds = 0;
                RuntimeHealth.Failure(RuntimeHealth.ProcessLogger, "Presentation/late-drain", false, error.ToString());
            }
        }

        // This is a bounded reader pass only. Never replay Update, multiplayer polling,
        // cursor handling, post-update callbacks or the idle HUD/row-manager path.
        private static void DrainInputPictures(Director director)
        {
            var buffers = MemoryBuffers.instance;
            var map = GameMap.instance;
            var tiles = TilemapManager.instance;
            if (buffers == null || map == null || tiles == null) return;
            BeginUpdate(out var previous);
            bool started = false;
            try
            {
                for (int i = 0; i < 3 && IsInputMode(director) && pendingCallback(director) == null &&
                    ReferenceEquals(capturedMission, inputReadiness.Current) && ReferenceEquals(buffers, MemoryBuffers.instance); i++)
                {
                    var slot = buffers.getNextBufferToRender();
                    if (slot == null) break;
                    if (!started)
                    {
                        map.PreCalcScreenCentre();
                        tiles.startTileRefresh();
                        started = true;
                    }
                    map.processTestMap(slot.memory, slot.numTiles, slot.gameState, slot.radarMap);
                    Platform_Multiplayer.Instance.SendChores(slot.MPChores);
                    buffers.returnBuffer(slot);
                    FatControler.instance.NoesisGUIUpdateChecksInGame();
                    lastGui(director) = DateTime.UtcNow;
                }
                if (started && ReferenceEquals(map, GameMap.instance)) map.ApplyRadarMap();
            }
            finally
            {
                try { if (started && ReferenceEquals(tiles, TilemapManager.instance)) tiles.endTileRefresh(true); }
                finally { EndUpdate(previous, null); }
            }
        }

        private static bool TryQueueInputAdvance(Director director)
        {
            if (!IsInputMode(director) || ReferenceEquals(saveDirector, director) || inputAdvance != InputAdvance.None ||
                (!inputRegistration.AllowBusy && Volatile.Read(ref inEngine(director))) || queue(director) != 0 || !HasFreeBuffer()) return false;
            inputDirector = director;
            inputAdvance = InputAdvance.Pending;
            Interlocked.Increment(ref queue(director));
            return true;
        }

        private static bool IsInputMode(Director director) =>
            inputRegistration?.Enabled == true && inputInstallError == null && installed && renderReleaseReady &&
            Volatile.Read(ref clockMask) == (1 << ClockPatchCount) - 1 &&
            !ReferenceEquals(director, null) && running(director) && !director.Paused &&
            !director.MultiplayerGame && frameTime(director) >= 1.0 / 90;

        private static bool IsInputSessionCurrent => inputMission == null || ReferenceEquals(inputMission, inputReadiness.Current);

        private static void PauseInput(Director __instance, bool __0)
        {
            if (!__0) return;
            lock (Gate) CancelInputAdvance(__instance);
        }

        // All transitions use the same gate as the vanilla timer credit and worker admission.
        private static void CancelInputAdvance(Director director)
        {
            if (!ReferenceEquals(inputDirector, director) || inputAdvance == InputAdvance.None) return;
            if (inputAdvance == InputAdvance.Pending && queue(director) > 0) Interlocked.Decrement(ref queue(director));
            ClearInputAdvance();
        }

        private static void ClearInputAdvance()
        {
            inputDirector = null;
            inputMission = null;
            inputAdvance = InputAdvance.None;
            inputTimerCredit = false;
        }

        private static bool SettleInputCredit(Director director)
        {
            if (!ReferenceEquals(inputDirector, director)) return false;
            if (inputAdvance == InputAdvance.Pending)
            {
                // The queued request is now paid. Keep its publication signal for the late reader.
                inputAdvance = InputAdvance.Due;
                return true;
            }
            if (inputAdvance == InputAdvance.Repay)
            {
                ClearInputAdvance();
                return true;
            }
            if (inputAdvance == InputAdvance.Running) inputTimerCredit = true;
            return false;
        }

        private static void FinishInputRun(bool published)
        {
            var director = inputClaim;
            if (ReferenceEquals(director, null)) return;
            inputClaim = null;
            inputBuffer = null;
            inputPublished = false;
            lock (Gate)
            {
                if (!ReferenceEquals(inputDirector, director) ||
                    (inputAdvance != InputAdvance.Running && inputAdvance != InputAdvance.Publishing)) return;
                if (!published || !IsInputMode(director) || !IsInputSessionCurrent)
                {
                    ClearInputAdvance();
                    return;
                }
                Interlocked.Increment(ref publication);
                if (inputAdvance == InputAdvance.Publishing) ClearInputAdvance();
                else if (inputTimerCredit)
                {
                    // This worker cannot claim another request until this run returns.
                    if (queue(director) > 0) Interlocked.Decrement(ref queue(director));
                    ClearInputAdvance();
                }
                else inputAdvance = InputAdvance.Repay;
            }
        }
    }
}
