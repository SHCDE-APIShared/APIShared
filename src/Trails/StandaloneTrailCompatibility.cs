using BepInEx.Logging;
using MonoMod.RuntimeDetour;
using SHCDESE.API;
using SHCDESE.API.Components.ModManager;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;

namespace ExtendedData
{
    // SE indexes assets before APIShared.Awake. BepInEx has not yet published dependent
    // plugins in PluginInfos at this point, even when their patches are already indexed.
    internal static class StandaloneTrailCompatibility
    {
        private delegate List<XDocument> ReadPatches(GameXAMLManagerAPI manager, string path);
        private static Hook hook;
        private static ReadPatches original;
        internal static bool IsStandalone { get; private set; }

        internal static bool OwnsTrails(string guid, string name) =>
            string.Equals(guid, "ExtendedData_Serp", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(name, "Extended Data (retired)", StringComparison.Ordinal);

        internal static void Initialize(ManualLogSource log)
        {
            if (hook != null) return;
            try
            {
                IsStandalone = GameAssetModManager.Instance.GetRegisteredAssetDirectories()
                    .Any(asset => OwnsTrails(asset.Key.GUID, asset.Key.Name));
                if (!IsStandalone) return;

                // Only the old owner's presence requires a filter. The Extender constructs
                // fresh documents for every call. Leave the other mods and unrelated
                // APIShared operations in those same documents in their original order.
                var method = typeof(GameXAMLManagerAPI).GetMethod("GetPatchesForPath",
                    BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(string) }, null);
                if (method == null || method.ReturnType != typeof(List<XDocument>))
                    throw new MissingMethodException("Unexpected Script Extender patch reader.");
                hook = new Hook(method, (ReadPatches)Read,
                    new HookConfig { ManualApply = true, ID = "APIShared.Trails.Standalone" });
                original = hook.GenerateTrampoline<ReadPatches>();
                hook.Apply();
                log.LogInfo("Standalone ExtendedData owns the Trail handlers and patches for this process.");
            }
            catch (Exception error)
            {
                TrailLog.Error(log, "Standalone Trail compatibility", error);
            }
        }

        private static List<XDocument> Read(GameXAMLManagerAPI manager, string path)
        {
            var documents = original(manager, path);
            foreach (var document in documents) RemoveIntegratedOperations(document);
            return documents;
        }

        internal static void RemoveIntegratedOperations(XDocument document)
        {
            document.Root?.Elements("Operation")
                .Where(op => (string)op.Attribute("APISharedTrail") == "integrated").Remove();
        }
    }
}
