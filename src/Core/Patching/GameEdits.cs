using System;
using System.Collections.Generic;
using System.Reflection;
using APIShared.Events;
using APIShared.Internal;
using CrusaderDE;
using HarmonyLib;

namespace APIShared.Patching
{
    /// <summary>Central owner of edits that require the original managed body or its exact call boundaries.</summary>
    public static class GameEdits
    {
        private static readonly Harmony Patches = new Harmony("APIShared_Serp.GameEdits");
        private static readonly HashSet<(MethodBase, string, string)> Published =
            new HashSet<(MethodBase, string, string)>();
        private static readonly HookChain<MapperPrepared> Prepared =
            new HookChain<MapperPrepared>((ref int x, ref int y) => { });
        private static bool observingMapper;

        /// <summary>Observes the final coordinates after editor preparation inside the engine lock.</summary>
        public delegate void MapperPrepared(ref int x, ref int y);

        /// <summary>Register once per owner and ID at startup on Unity. Callbacks run synchronously
        /// in ascending order, owner and ID. Changes are visible to later callbacks. No replay or removal.
        /// Throwing callbacks propagate and abort the remaining chain. Do not access Unity here.</summary>
        public static void AfterMapper(string ownerGuid, string registrationId, MapperPrepared handler, int order = 0)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (!observingMapper)
            {
                var byRef = typeof(int).MakeByRefType();
                Install("APIShared_Serp", "prepared", typeof(EditorDirector).GetMethod("preDLLCallActions",
                    new[] { byRef, byRef }), postfix: new HarmonyMethod(typeof(GameEdits), nameof(NotifyPrepared)));
                observingMapper = true;
            }
            if (!UnityMainThreadDispatch.IsMainThread) throw new InvalidOperationException("Register on Unity.");
            Prepared.Add(ownerGuid, registrationId, order, next => (ref int x, ref int y) =>
            { handler(ref x, ref y); next(ref x, ref y); });
        }

        private static void NotifyPrepared(ref int __0, ref int __1) => Prepared.Current(ref __0, ref __1);

        // These are the only shared bodies accepting an IL transformation. Harmony must recompose
        // from the original body when another transpiler joins. Never edit a generated trampoline.
        private static bool Supported(MethodBase method)
        {
            Type type = method.DeclaringType;
            string name = method.Name;
            if (type == typeof(EditorDirector)) return name == "Update" || name == "preDLLCallActions";
            if (type == typeof(EngineInterface)) return name == "run" || name == "SaveSaveGame";
            if (type == typeof(HUD_Troops)) return name == "SetupSelectedTroops";
            if (type == typeof(Director)) return name == "MyFixedUpdate" || name == "forceEarlyEngine" ||
                name == "UpdateMultiplayer" || name == "startSimThread";
            return false;
        }

        /// <summary>Publish one permanent Harmony registration per target, owner GUID and ID on Unity at startup.</summary>
        /// <remarks>Only the shared editor, simulation, save and troop-panel bodies are supported. Resolve the
        /// exact audited overload first. Harmony priority, caller thread, prefix veto and exception semantics
        /// apply. Use SafeTranspiler for repeatable edits. No replay or removal. Registration and patch errors
        /// propagate. Use GameHooks instead for ordinary synchronous wrappers.</remarks>
        public static void Install(string ownerGuid, string registrationId, MethodBase target,
            HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod transpiler = null,
            HarmonyMethod finalizer = null)
        {
            if (!UnityMainThreadDispatch.IsMainThread) throw new InvalidOperationException("Register on Unity.");
            if (target == null || !Supported(target) || string.IsNullOrWhiteSpace(ownerGuid) ||
                string.IsNullOrWhiteSpace(registrationId) ||
                (prefix == null && postfix == null && transpiler == null && finalizer == null))
                throw new ArgumentException("Unsupported target or incomplete game edit.");
            var key = (target, ownerGuid, registrationId);
            if (!Published.Add(key)) throw new InvalidOperationException("Duplicate game edit: " + key);
            Patches.Patch(target, prefix: prefix, postfix: postfix, transpiler: transpiler, finalizer: finalizer, ilmanipulator: null);
        }
    }
}
