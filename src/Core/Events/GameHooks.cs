using System;
using System.Threading;
using APIShared.Internal;
using CrusaderDE;

namespace APIShared.Events
{
    // Construct continuations at registration. A call sees one immutable chain, including nested
    // finally blocks, even when a new consumer registers during the call.
    internal sealed class HookChain<T> where T : Delegate
    {
        private sealed class Entry
        {
            internal RegistrationKey Key;
            internal Func<T, T> Wrap;
        }

        private readonly T original;
        private T current;
        private Entry[] entries = Array.Empty<Entry>();
        internal HookChain(T original) { this.original = current = original; }
        internal T Current => Volatile.Read(ref current);

        internal void Add(string owner, string id, int order, Func<T, T> wrap)
        {
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id) || wrap == null)
                throw new ArgumentException("A hook requires an owner GUID, registration ID and handler.");
            lock (this)
            {
                if (OrderedRegistrations.Contains(entries, e => e.Key, owner, id))
                    throw new InvalidOperationException("Duplicate hook registration: " + owner + "/" + id);
                var added = OrderedRegistrations.WithAdded(entries,
                    new Entry { Key = new RegistrationKey(owner, id, order), Wrap = wrap }, e => e.Key);
                T next = original;
                for (int i = added.Length - 1; i >= 0; --i) next = added[i].Wrap(next);
                entries = added;
                Volatile.Write(ref current, next);
            }
        }
    }

    /// <summary>Single process-lifetime entry points for synchronous game operations.</summary>
    /// <remarks>Register on Unity after APIShared initialization. Each owner GUID and ID pair is unique per
    /// operation. Lower order runs outside higher order, then ordinal owner and ID break ties. Registrations
    /// affect future calls only. On the original thread call next once, synchronously, with the intended inputs.
    /// Only admission handlers may omit next to reject an operation. Never retain next or retry after failure.
    /// Exceptions propagate. Guard optional work and use finally for scopes. No replay or removal. Disable
    /// through consumer state. Peers must agree on gameplay rules. Bad arguments, duplicate registrations,
    /// unavailable targets and off-thread registration throw before adding the handler.</remarks>
    public static class GameHooks
    {
        private static void Check(Delegate handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (!UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Register shared game hooks on the Unity thread.");
        }

        /// <summary>Continuation for the exact eight-argument mapper operation, including previews.</summary>
        public delegate void Placement(int item, int x, int y, int size, int player, bool inGame, bool preview, int mouse);

        /// <summary>Filter or scope a placement. Pass the effective owner and mode downstream.</summary>
        public delegate void PlacementHandler(Placement next, int item, int x, int y, int size, int player, bool inGame, bool preview, int mouse);
        private static readonly ManagedInterceptionHook<Placement> PlacementHook = new ManagedInterceptionHook<Placement>();
        private static readonly HookChain<Placement> PlacementChain =
            new HookChain<Placement>((item, x, y, size, player, inGame, preview, mouse) => PlacementHook.Original(item, x, y, size, player, inGame, preview, mouse));

        /// <summary>Filter or scope a placement. Pass the effective owner and mode downstream. See GameHooks for ordering, lifetime and failure semantics.</summary>
        public static void RegisterPlacement(string ownerGuid, string registrationId, PlacementHandler handler, int order = 0)
        {
            Check(handler);
            PlacementHook.Install(typeof(EngineInterface), "PlaceMapperItem", typeof(void), new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(int) }, InvokePlacement, "Placement");
            PlacementChain.Add(ownerGuid, registrationId, order,
                next => (item, x, y, size, player, inGame, preview, mouse) => handler(next, item, x, y, size, player, inGame, preview, mouse));
        }

        private static void InvokePlacement(int item, int x, int y, int size, int player, bool inGame, bool preview, int mouse) =>
            PlacementChain.Current(item, x, y, size, player, inGame, preview, mouse);

        /// <summary>Scope camera input and rendering around the original update.</summary>
        public delegate void CameraHandler(Action<CameraControls2D> next, CameraControls2D camera);
        private static readonly ManagedInterceptionHook<Action<CameraControls2D>> CameraHook = new ManagedInterceptionHook<Action<CameraControls2D>>();
        private static readonly HookChain<Action<CameraControls2D>> CameraChain =
            new HookChain<Action<CameraControls2D>>((camera) => CameraHook.Original(camera));

        /// <summary>Scope camera input and rendering around the original update. See GameHooks for ordering, lifetime and failure semantics.</summary>
        public static void RegisterCamera(string ownerGuid, string registrationId, CameraHandler handler, int order = 0)
        {
            Check(handler);
            CameraHook.Install(typeof(CameraControls2D), "Update", typeof(void), Type.EmptyTypes, InvokeCamera, "Camera");
            CameraChain.Add(ownerGuid, registrationId, order,
                next => (camera) => handler(next, camera));
        }

        private static void InvokeCamera(CameraControls2D camera) =>
            CameraChain.Current(camera);

        /// <summary>Observe editor ownership changes. Refresh only after next returns.</summary>
        public delegate void EditorPlayerHandler(Action<EditorDirector, int> next, EditorDirector editor, int player);
        private static readonly ManagedInterceptionHook<Action<EditorDirector, int>> EditorPlayerHook = new ManagedInterceptionHook<Action<EditorDirector, int>>();
        private static readonly HookChain<Action<EditorDirector, int>> EditorPlayerChain =
            new HookChain<Action<EditorDirector, int>>((editor, player) => EditorPlayerHook.Original(editor, player));

        /// <summary>Observe editor ownership changes. Refresh only after next returns. See GameHooks for ordering, lifetime and failure semantics.</summary>
        public static void RegisterEditorPlayer(string ownerGuid, string registrationId, EditorPlayerHandler handler, int order = 0)
        {
            Check(handler);
            EditorPlayerHook.Install(typeof(EditorDirector), "SetEditorPlayerID", typeof(void), new[] { typeof(int) }, InvokeEditorPlayer, "EditorPlayer");
            EditorPlayerChain.Add(ownerGuid, registrationId, order,
                next => (editor, player) => handler(next, editor, player));
        }

        private static void InvokeEditorPlayer(EditorDirector editor, int player) =>
            EditorPlayerChain.Current(editor, player);

        /// <summary>Scope building HUD transitions.</summary>
        public delegate void BuildingHudHandler(Action<MainViewModel> next, MainViewModel view);
        private static readonly ManagedInterceptionHook<Action<MainViewModel>> BuildingHudHook = new ManagedInterceptionHook<Action<MainViewModel>>();
        private static readonly HookChain<Action<MainViewModel>> BuildingHudChain =
            new HookChain<Action<MainViewModel>>((view) => BuildingHudHook.Original(view));

        /// <summary>Scope building HUD transitions. See GameHooks for ordering, lifetime and failure semantics.</summary>
        public static void RegisterBuildingHud(string ownerGuid, string registrationId, BuildingHudHandler handler, int order = 0)
        {
            Check(handler);
            BuildingHudHook.Install(typeof(MainViewModel), "InBuildingGameAction", typeof(void), Type.EmptyTypes, InvokeBuildingHud, "BuildingHud");
            BuildingHudChain.Add(ownerGuid, registrationId, order,
                next => (view) => handler(next, view));
        }

        private static void InvokeBuildingHud(MainViewModel view) =>
            BuildingHudChain.Current(view);

        /// <summary>Adjust panel inputs or refresh after setup.</summary>
        public delegate void BuildingPanelHandler(Action<MainViewModel, int, int> next, MainViewModel view, int panel, int type);
        private static readonly ManagedInterceptionHook<Action<MainViewModel, int, int>> BuildingPanelHook = new ManagedInterceptionHook<Action<MainViewModel, int, int>>();
        private static readonly HookChain<Action<MainViewModel, int, int>> BuildingPanelChain =
            new HookChain<Action<MainViewModel, int, int>>((view, panel, type) => BuildingPanelHook.Original(view, panel, type));

        /// <summary>Adjust panel inputs or refresh after setup. See GameHooks for ordering, lifetime and failure semantics.</summary>
        public static void RegisterBuildingPanel(string ownerGuid, string registrationId, BuildingPanelHandler handler, int order = 0)
        {
            Check(handler);
            BuildingPanelHook.Install(typeof(MainViewModel), "setUpInbuilding", typeof(void), new[] { typeof(int), typeof(int) }, InvokeBuildingPanel, "BuildingPanel");
            BuildingPanelChain.Add(ownerGuid, registrationId, order,
                next => (view, panel, type) => handler(next, view, panel, type));
        }

        private static void InvokeBuildingPanel(MainViewModel view, int panel, int type) =>
            BuildingPanelChain.Current(view, panel, type);

        /// <summary>Observe or consume the primary input before forwarding to the editor.</summary>
        public delegate void PrimaryInputHandler(Action<EditorDirector, int> next, EditorDirector editor, int state);
        private static readonly ManagedInterceptionHook<Action<EditorDirector, int>> PrimaryInputHook = new ManagedInterceptionHook<Action<EditorDirector, int>>();
        private static readonly HookChain<Action<EditorDirector, int>> PrimaryInputChain =
            new HookChain<Action<EditorDirector, int>>((editor, state) => PrimaryInputHook.Original(editor, state));

        /// <summary>Observe or consume the primary input before forwarding to the editor. See GameHooks for ordering, lifetime and failure semantics.</summary>
        public static void RegisterPrimaryInput(string ownerGuid, string registrationId, PrimaryInputHandler handler, int order = 0)
        {
            Check(handler);
            PrimaryInputHook.Install(typeof(EditorDirector), "updateLeftMouseStateForEngine", typeof(void), new[] { typeof(int) }, InvokePrimaryInput, "PrimaryInput");
            PrimaryInputChain.Add(ownerGuid, registrationId, order,
                next => (editor, state) => handler(next, editor, state));
        }

        private static void InvokePrimaryInput(EditorDirector editor, int state) =>
            PrimaryInputChain.Current(editor, state);

        /// <summary>Scope an entire engine call outside admission. Always return the downstream result. Use EngineRunEvents for admitted observers.</summary>
        public delegate int EngineRunHandler(Func<bool, int> next, bool skip);
        private static readonly HookChain<Func<bool, int>> EngineRunChain =
            new HookChain<Func<bool, int>>(MarkedUnitSelectionAPI.RunWithAdmission);

        /// <summary>Scope an entire engine call outside admission. Always return the downstream result. Use EngineRunEvents for admitted observers. See GameHooks for ordering, lifetime and failure semantics.</summary>
        public static void RegisterEngineRun(string ownerGuid, string registrationId, EngineRunHandler handler, int order = 0)
        {
            Check(handler);
            if (!MarkedUnitSelectionAPI.HasRunBoundary) throw new InvalidOperationException("Engine admission unavailable.");
            EngineRunChain.Add(ownerGuid, registrationId, order,
                next => (skip) => handler(next, skip));
        }

        internal static int InvokeEngineRun(bool skip) =>
            EngineRunChain.Current(skip);

        /// <summary>Reject a mapper selection before lifecycle and camera observation or forward once.</summary>
        public delegate int MapperStartHandler(Func<int, int> next, int item);
        private static readonly HookChain<Func<int, int>> MapperStartChain =
            new HookChain<Func<int, int>>(Presentation.MapperStartEvents.InvokeCore);

        /// <summary>Reject a mapper selection before lifecycle and camera observation or forward once. See GameHooks for ordering, lifetime and failure semantics.</summary>
        public static void RegisterMapperStart(string ownerGuid, string registrationId, MapperStartHandler handler, int order = 0)
        {
            Check(handler);
            Presentation.MapperStartEvents.Install();
            MapperStartChain.Add(ownerGuid, registrationId, order,
                next => (item) => handler(next, item));
        }

        internal static int InvokeMapperStart(int item) =>
            MapperStartChain.Current(item);
    }
}
