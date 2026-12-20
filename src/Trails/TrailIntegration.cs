using APIShared;
using BepInEx.Logging;
using System;
using SHCDESE.BepInEx.Bootstrap;

namespace ExtendedData
{
    internal static class TrailIntegration
    {
        internal const string Owner = APISharedPlugin.PluginGuid;
        internal static ExtendedDataSettingsViewModel Settings;
        internal static readonly MissingModSaveChoice SaveChoice = new MissingModSaveChoice();
        private static ExtendedDataRuntime runtime;
        private static APIShared.Presentation.IUiFrameWorkRegistration refresh;
        internal static bool Available => !BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("ExtendedData_Serp");

        internal static void Start(ManualLogSource log)
        {
            if (!Available) { log.LogWarning("Remove the standalone ExtendedData plugin to enable integrated Trail support."); return; }
            if (!APIShared.Savegames.SaveLoadDialogEvents.IsAvailable || Settings == null)
                throw new InvalidOperationException("Map and Trail services require the save dialog and settings registry.");
            SHCDESE.API.GameXAMLManagerAPI.Instance.RegisterBinding("APISharedMissingSettings", SaveChoice);
            Settings.ImportLegacy(log);
            runtime = new ExtendedDataRuntime(log, ConfigSettings.GetUserCustomTrailsPath(), Settings);
            try { runtime.Initialize(); }
            catch { runtime.Dispose(); throw; }
            if (!ApiShared.ForMod(Owner).Ui.TryRegisterBeforeRender("trail-registrations",
                runtime.CompleteRegistration, out refresh, out string reason, 100))
                throw new InvalidOperationException(reason);
            refresh.Request();
            Plugin.ModSettingsHubViewModel.PropertyChanged += (_, __) => runtime.RefreshModCompatibility();
        }
    }

    internal static class TrailLog
    {
        // The APIShared health ledger throttles identical causes and preserves distinct errors.
        internal static void Error(ManualLogSource log, string site, params object[] details)
        {
            APIShared.Internal.DebugLogHelper.LogError(log, site + " " + string.Concat(details));
        }
        internal static void Warning(ManualLogSource log, string site, params object[] details)
        {
            APIShared.Internal.DebugLogHelper.LogWarning(log, site + " " + string.Concat(details));
        }
    }
}
