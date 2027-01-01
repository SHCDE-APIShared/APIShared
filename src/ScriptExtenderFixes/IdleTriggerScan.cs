using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using SHCDESE.API;

namespace APIShared.ScriptExtenderFixes
{
    // CrynCara's Speed & Input identified this idle pass. Only the zone manager's
    // own Update is optional. The surrounding clock, events and tick always run.
    /// <summary>Compatibility control for the shared Script Extender trigger pass.</summary>
    public static class IdleTriggerScan
    {
        private static volatile bool enabled, requireFullScan;

        /// <summary>Keep the original trigger pass even with no zones, for this process.
        /// Call at startup from any thread. This is a one-way veto, not an unpatch.
        /// A scan already in progress is unaffected.</summary>
        public static void RequireFullScan() => requireFullScan = true;

        internal static void Initialize(ConfigFile config, ManualLogSource log)
        {
            if (!config.Bind("ScriptExtenderFixes", "SkipEmptyTriggerScan", true,
                "Skip the Script Extender unit scan when no trigger zones exist. Restart to apply.").Value) return;
            var target = AccessTools.DeclaredMethod(typeof(GameTriggerManager), "Update", Type.EmptyTypes);
            var zones = AccessTools.DeclaredField(typeof(GameTriggerManager), "_allTriggers");
            if (target == null || target.IsStatic || target.ReturnType != typeof(void) || zones == null ||
                zones.IsStatic || !typeof(ICollection).IsAssignableFrom(zones.FieldType))
            {
                log.LogWarning("Idle trigger scan: unknown GameTriggerManager contract, leaving Update unchanged.");
                return;
            }
            var body = PatchProcessor.GetOriginalInstructions(target);
            if (!body.Any(i => i.operand is MethodInfo m && m.Name == "GetUnitsAsSpan") ||
                body.Any(i => i.operand is MethodInfo m && m.Name == "get_Count" && m.DeclaringType == zones.FieldType))
            {
                log.LogInfo("Idle trigger scan: no unconditional unit scan detected, leaving Update unchanged.");
                return;
            }
            // Only the audited enter / exit pass may be omitted. Reject new side effects.
            if (!body.Any(i => i.LoadsField(zones)) ||
                !body.Any(i => i.operand is FieldInfo f && f.Name == "_grid") ||
                body.Any(i => i.opcode == OpCodes.Stsfld ||
                    (i.opcode == OpCodes.Stfld && i.operand is FieldInfo field &&
                     !field.DeclaringType.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)) ||
                    (i.operand is MethodInfo call && !ZoneOperation(call.Name) &&
                     !(i.opcode == OpCodes.Ldftn && call.Name.StartsWith("<Update>", StringComparison.Ordinal) &&
                       call.DeclaringType.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)))))
            {
                log.LogWarning("Idle trigger scan: unrecognized work in Update, keeping the complete call.");
                return;
            }
            new Harmony("APIShared.ScriptExtenderFixes.IdleTriggerScan").Patch(target,
                prefix: new HarmonyMethod(typeof(IdleTriggerScan), nameof(BeforeUpdate)));
            enabled = true;
            log.LogInfo("Idle trigger scan: installed on GameTriggerManager.Update.");
        }

        private static bool ZoneOperation(string name)
        {
            switch (name)
            {
                case "get_Instance": case "GetUnitsAsSpan": case "get_Item": case "AsRef": case "AsPointer":
                case "Get": case "GetEnumerator": case "get_Current": case "Contains": case "Add":
                case "get_EntitiesInsideLastFrame": case "get_Handle": case "Raise": case "MoveNext":
                case "Dispose": case "get_Length": case "get_Values": case "RemoveWhere": return true;
                default: return false;
            }
        }

        // Harmony injects the actual field on this instance. Never cache the count across ticks.
        private static bool BeforeUpdate(ICollection ____allTriggers) =>
            !enabled || requireFullScan || ShouldScan(____allTriggers);

        internal static bool ShouldScan(ICollection zones) => zones == null || zones.Count != 0;
    }
}
