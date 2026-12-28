using System;
using APIShared.Internal;
using CrusaderDE;

namespace APIShared.Events
{
    /// <summary>One permanent managed interception per lobby operation.</summary>
    /// <remarks>Register once on the initialized Unity thread. Lower order wraps higher order, then
    /// ordinal owner GUID and ID break ties. Handlers run synchronously on the caller thread. Forward
    /// the operation once through the first argument, or omit it to consume a command or veto a launch.
    /// Always forward Update. Never retain the continuation or retry on failure. Exceptions propagate.
    /// Disposal on Unity disables future calls without detaching the hook or releasing the identity.
    /// No replay. Duplicate identities, invalid arguments, wrong thread and missing targets throw.
    /// Keep simulation decisions consistent across peers. Use LobbyLaunchGuards for readiness checks.</remarks>
    public static class LobbyHooks
    {
        internal sealed class Subscription : IDisposable
        {
            internal bool Active { get; private set; } = true;
            public void Dispose() => Active = false;
        }

        internal static IDisposable Subscribe<T, TValue>(HookChain<Action<T, TValue>> chain,
            string owner, string id, Action<Action<T, TValue>, T, TValue> handler, int order)
        {
            var subscription = new Subscription();
            chain.Add(owner, id, order, next => (self, value) =>
            {
                if (subscription.Active) handler(next, self, value);
                else next(self, value);
            });
            return subscription;
        }

        private static void Check(string owner, string id, Delegate handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Lobby hooks require a GUID and registration ID.");
            if (!UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Register lobby hooks on Unity.");
        }

        private static readonly ManagedInterceptionHook<Action<FRONT_Multiplayer>> UpdateHook =
            new ManagedInterceptionHook<Action<FRONT_Multiplayer>>();
        private static readonly HookChain<Action<FRONT_Multiplayer>> UpdateChain =
            new HookChain<Action<FRONT_Multiplayer>>((self) => UpdateHook.Original(self));

        /// <summary>Wrap FRONT_Multiplayer.Update. See LobbyHooks for ordering, forwarding, errors and lifetime.</summary>
        public static IDisposable RegisterUpdate(string ownerGuid, string registrationId,
            Action<Action<FRONT_Multiplayer>, FRONT_Multiplayer> handler, int order = 0)
        {
            Check(ownerGuid, registrationId, handler);
            UpdateHook.Install(typeof(FRONT_Multiplayer), "Update", typeof(void),
                Type.EmptyTypes, InvokeUpdate, "LobbyUpdate");
            var subscription = new Subscription();
            UpdateChain.Add(ownerGuid, registrationId, order, next => (self) =>
            {
                if (subscription.Active) handler(next, self);
                else next(self);
            });
            return subscription;
        }

        private static void InvokeUpdate(FRONT_Multiplayer self) => UpdateChain.Current(self);

        private static readonly ManagedInterceptionHook<Action<FRONT_Multiplayer, string>> ButtonHook =
            new ManagedInterceptionHook<Action<FRONT_Multiplayer, string>>();
        // All public wrappers finish choosing (or consuming) their effective command
        // before validation, launch agreement and the irreversible host/client transition.
        internal enum ButtonStage { Validate, Admit, Commit }
        private static readonly HookChain<Action<FRONT_Multiplayer, string>> ButtonStages =
            new HookChain<Action<FRONT_Multiplayer, string>>((self, command) => ButtonHook.Original(self, command));

        private static readonly HookChain<Action<FRONT_Multiplayer, string>> ButtonChain =
            new HookChain<Action<FRONT_Multiplayer, string>>((self, command) => ButtonStages.Current(self, command));

        internal static IDisposable RegisterStage(ButtonStage stage,
            Action<Action<FRONT_Multiplayer, string>, FRONT_Multiplayer, string> handler)
        {
            string id = stage.ToString();
            Check(APISharedPlugin.PluginGuid, id, handler);
            InstallButton();
            return Subscribe(ButtonStages, APISharedPlugin.PluginGuid, id, handler, (int)stage);
        }

        /// <summary>Wrap FRONT_Multiplayer.ButtonClicked before internal validation and launch admission. See LobbyHooks for ordering, forwarding, errors and lifetime.</summary>
        public static IDisposable RegisterButton(string ownerGuid, string registrationId,
            Action<Action<FRONT_Multiplayer, string>, FRONT_Multiplayer, string> handler, int order = 0)
        {
            Check(ownerGuid, registrationId, handler);
            InstallButton();
            return Subscribe(ButtonChain, ownerGuid, registrationId, handler, order);
        }

        private static void InstallButton() =>
            ButtonHook.Install(typeof(FRONT_Multiplayer), "ButtonClicked", typeof(void),
                new[] { typeof(string) }, InvokeButton, "LobbyButton");

        private static void InvokeButton(FRONT_Multiplayer self, string command) => ButtonChain.Current(self, command);

        private static readonly ManagedInterceptionHook<Action<FRONT_Multiplayer_AISettings, string>> AiButtonHook =
            new ManagedInterceptionHook<Action<FRONT_Multiplayer_AISettings, string>>();
        private static readonly HookChain<Action<FRONT_Multiplayer_AISettings, string>> AiButtonChain =
            new HookChain<Action<FRONT_Multiplayer_AISettings, string>>((self, command) => AiButtonHook.Original(self, command));

        /// <summary>Wrap FRONT_Multiplayer_AISettings.ButtonClicked. See LobbyHooks for ordering, forwarding, errors and lifetime.</summary>
        public static IDisposable RegisterAiButton(string ownerGuid, string registrationId,
            Action<Action<FRONT_Multiplayer_AISettings, string>, FRONT_Multiplayer_AISettings, string> handler, int order = 0)
        {
            Check(ownerGuid, registrationId, handler);
            AiButtonHook.Install(typeof(FRONT_Multiplayer_AISettings), "ButtonClicked", typeof(void),
                new[] { typeof(string) }, InvokeAiButton, "LobbyAiButton");
            return Subscribe(AiButtonChain, ownerGuid, registrationId, handler, order);
        }

        private static void InvokeAiButton(FRONT_Multiplayer_AISettings self, string command) => AiButtonChain.Current(self, command);

        private static readonly ManagedInterceptionHook<Action<FRONT_Multiplayer, HUD_IngameMenu.RestartSkirmishMapInfo>> SkirmishHook =
            new ManagedInterceptionHook<Action<FRONT_Multiplayer, HUD_IngameMenu.RestartSkirmishMapInfo>>();
        private static readonly HookChain<Action<FRONT_Multiplayer, HUD_IngameMenu.RestartSkirmishMapInfo>> SkirmishChain =
            new HookChain<Action<FRONT_Multiplayer, HUD_IngameMenu.RestartSkirmishMapInfo>>((self, info) => SkirmishHook.Original(self, info));

        /// <summary>Wrap FRONT_Multiplayer.StartSkirmishGame. See LobbyHooks for ordering, forwarding, errors and lifetime.</summary>
        public static IDisposable RegisterSkirmish(string ownerGuid, string registrationId,
            Action<Action<FRONT_Multiplayer, HUD_IngameMenu.RestartSkirmishMapInfo>, FRONT_Multiplayer, HUD_IngameMenu.RestartSkirmishMapInfo> handler, int order = 0)
        {
            Check(ownerGuid, registrationId, handler);
            SkirmishHook.Install(typeof(FRONT_Multiplayer), "StartSkirmishGame", typeof(void),
                new[] { typeof(HUD_IngameMenu.RestartSkirmishMapInfo) }, InvokeSkirmish, "LobbySkirmish");
            return Subscribe(SkirmishChain, ownerGuid, registrationId, handler, order);
        }

        private static void InvokeSkirmish(FRONT_Multiplayer self, HUD_IngameMenu.RestartSkirmishMapInfo info) => SkirmishChain.Current(self, info);
    }
}
