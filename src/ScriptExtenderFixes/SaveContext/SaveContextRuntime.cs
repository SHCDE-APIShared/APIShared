using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;
using SHCDESE.API;
using SHCDESE.API.Components.SaveData;
using SHCDESE.EventAPI.MapLoader;

namespace APIShared.ScriptExtenderFixes
{
    // Correct the shared factory, before any mod receives its context. No per-consumer
    // workaround, settings rule change, archive rewrite, or inferred filename is needed.
    internal static class SaveContextRuntime
    {
        internal delegate bool TrailSaveCall(string destination, byte[] restartInfo);
        private static readonly Events.ManagedInterceptionHook<TrailSaveCall> TrailHook =
            new Events.ManagedInterceptionHook<TrailSaveCall>();
        [ThreadStatic] private static int synchronizedSaveDepth;
        [ThreadStatic] private static int trailSaveDepth;
        internal static bool IsTrailSave => trailSaveDepth != 0 && synchronizedSaveDepth == 0;
        private static readonly List<Patching.SafeIlHook> hooks = new List<Patching.SafeIlHook>();
        private static int attempted;
        // Gameplay readiness stays fixed for the process, as before: a rollback in a later rebuild is reported by SafeIlHook and must not flip a feature mid-mission.
        internal static bool ManagedReady { get; private set; }

        internal static void InitializeManaged(ManualLogSource log)
        {
            if (Interlocked.Exchange(ref attempted, 1) != 0) return;
            string stage = "validate-methods";
            try
            {
                var edits = new[] {
                    Tuple.Create(Require("PrepareMapArchiveAndGetBytes", typeof(bool)), (ILContext.Manipulator)CorrectSaveFactory),
                    Tuple.Create(Require("OnLoadMap", typeof(MapLoadEventArgs)), (ILContext.Manipulator)(il => CorrectLoadFlag(il, false))),
                    Tuple.Create(Require("OnLoadSave", typeof(LoadSaveGameEventArgs)), (ILContext.Manipulator)(il => CorrectLoadFlag(il, true)))
                };
                // Validate and generate all bodies before publishing any of the permanent hooks.
                foreach (var edit in edits)
                    using (var definition = new DynamicMethodDefinition(edit.Item1))
                    using (var context = new ILContext(definition.Definition))
                    {
                        context.ReferenceBag = RuntimeILReferenceBag.Instance;
                        context.Invoke(edit.Item2);
                        definition.Generate();
                    }
                // Published hooks are never undone; a failed installation leaves nothing behind.
                stage = "publish-hooks";
                foreach (var edit in edits)
                {
                    if (!Patching.SafeIlHook.TryInstall(APISharedPlugin.PluginGuid, "APIShared.ScriptExtenderFixes.SaveContext." + edit.Item1.Name,
                        edit.Item1, edit.Item2, log, out var hook, out string failure))
                        throw new InvalidOperationException(failure);
                    lock (hooks) hooks.Add(hook);
                }
                ManagedReady = true;
                InitializeTrailSave(log);
                NativeApiLog.Info(log, "SE_SAVE_CONTEXT: managed save factory and map/save load flags corrected; process lifetime.");
            }
            catch (Exception error)
            {
                NativeApiLog.Error(log, "SE_SAVE_CONTEXT: correction unavailable; stage=" + stage +
                    ",extender=" + typeof(GameMapArchiveManagerAPI).Assembly.FullName +
                    "; synchronized saves may omit save-only records; error=" + error);
            }
        }

        private static void InitializeTrailSave(ManualLogSource log)
        {
            try
            {
                ValidateTrailSaveWrapper();
                TrailHook.Install(typeof(EngineInterface), nameof(EngineInterface.CreateTrailMission),
                    typeof(bool), new[] { typeof(string), typeof(byte[]) },
                    (destination, restartInfo) => RunTrailSave(TrailHook.Original, destination, restartInfo),
                    "SaveContext.Trail");
            }
            catch (Exception error)
            {
                NativeApiLog.Error(log, "SE_SAVE_CONTEXT: Trail save classification unavailable; " + error);
            }
        }

        internal static void ValidateTrailSaveWrapper()
        {
            var wrapper = typeof(EngineInterface).GetMethod(nameof(EngineInterface.CreateTrailMission),
                BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), typeof(byte[]) }, null);
            if (wrapper?.ReturnType != typeof(bool))
                throw new MissingMethodException("EngineInterface.CreateTrailMission");
            using (var definition = new DynamicMethodDefinition(wrapper))
            {
                var body = definition.Definition.Body;
                var calls = body.Instructions.Where(i => i.OpCode == OpCodes.Call)
                    .Select(i => i.Operand).OfType<MethodReference>().ToArray();
                if (calls.Count(m => m.DeclaringType.FullName == "EngineInterface" &&
                    m.Name == "DLL_CreateTrailMission" && m.ReturnType.FullName == "System.Int32" &&
                    m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(
                        new[] { "System.Byte*", "System.Int32", "System.Byte*", "System.Int32" })) != 1 ||
                    calls.Count(m => m.DeclaringType.FullName == "System.Threading.Monitor" && m.Name == "Enter") != 1 ||
                    calls.Count(m => m.DeclaringType.FullName == "System.Threading.Monitor" && m.Name == "Exit") != 1 ||
                    body.ExceptionHandlers.Count != 1 || body.ExceptionHandlers[0].HandlerType != ExceptionHandlerType.Finally)
                    throw new InvalidOperationException("Trail wrapper native call/monitor/finally contract differs.");
            }
        }

        internal static bool RunTrailSave(TrailSaveCall original, string destination, byte[] restartInfo)
        {
            trailSaveDepth++;
            try { return original(destination, restartInfo); }
            finally { trailSaveDepth--; }
        }

        private static MethodInfo Require(string name, Type argument) =>
            typeof(GameMapArchiveManagerAPI).GetMethod(name, BindingFlags.Instance | BindingFlags.Static |
                BindingFlags.NonPublic, null, new[] { argument }, null) ??
                throw new MissingMethodException(typeof(GameMapArchiveManagerAPI).FullName, name);

        internal static void CorrectSaveFactory(ILContext il)
        {
            Instruction[] constructors = il.Body.Instructions.Where(i => i.OpCode == OpCodes.Newobj &&
                i.Operand is MethodReference method && method.DeclaringType.FullName == typeof(SaveContext).FullName).ToArray();
            if (constructors.Length != 1 || !(constructors[0].Operand is MethodReference ctor) ||
                ctor.Parameters.Count != 3 || ctor.Parameters[0].ParameterType.FullName != "System.Boolean" ||
                ctor.Parameters[1].ParameterType.FullName != "System.Boolean" || ctor.Parameters[2].ParameterType.FullName != "System.String" ||
                !il.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                    m.DeclaringType.FullName == typeof(ModSaveDataAPI).FullName && m.Name == "WriteAllModDataToArchive"))
                throw new InvalidOperationException("SaveContext factory/dispatch contract differs: " + il.Method.FullName);
            var cursor = new ILCursor(il);
            cursor.Goto(constructors[0], MoveType.After);
            cursor.EmitDelegate<Func<SaveContext, SaveContext>>(NormalizeSave);
        }

        internal static void CorrectLoadFlag(ILContext il, bool editorCapable)
        {
            Instruction[] archiveReads = il.Body.Instructions.Where(i => i.Operand is MethodReference m &&
                m.Name == "LoadMapArchive" && m.DeclaringType.FullName == typeof(GameMapArchiveManagerAPI).FullName).ToArray();
            Instruction[] stores = il.Body.Instructions.Where(i => i.OpCode == OpCodes.Stfld &&
                i.Operand is FieldReference field && field.DeclaringType.FullName == typeof(GameMapArchiveManagerAPI).FullName &&
                field.Name == "_currentFileIsSaveFile" && field.FieldType.FullName == "System.Boolean").ToArray();
            if (stores.Length != 1 || stores[0].Previous?.OpCode != (editorCapable ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0) ||
                archiveReads.Length != 1)
                throw new InvalidOperationException("Archive load classification contract differs: " + il.Method.FullName);
            var cursor = new ILCursor(il);
            cursor.Goto(stores[0], MoveType.Before);
            cursor.Emit(OpCodes.Pop);
            cursor.Emit(OpCodes.Ldarg_0);
            if (editorCapable) cursor.EmitDelegate<Func<LoadSaveGameEventArgs, bool>>(e => !e.LoadingEditorMap);
            else cursor.EmitDelegate<Func<MapLoadEventArgs, bool>>(e => e.bMultiplayerSave != 0);
            cursor = new ILCursor(il);
            cursor.Emit(OpCodes.Ldarg_0);
            if (editorCapable) cursor.EmitDelegate<Action<LoadSaveGameEventArgs>>(Savegames.VersionedSaveDataRuntime.BeginArchive);
            else cursor.EmitDelegate<Action<MapLoadEventArgs>>(Savegames.VersionedSaveDataRuntime.BeginArchive);
            cursor.Goto(archiveReads[0], MoveType.After);
            cursor.Emit(OpCodes.Ldarg_0);
            if (editorCapable) cursor.EmitDelegate<Action<LoadSaveGameEventArgs>>(Savegames.VersionedSaveDataRuntime.CompleteArchive);
            else cursor.EmitDelegate<Action<MapLoadEventArgs>>(Savegames.VersionedSaveDataRuntime.CompleteArchive);
        }

        internal static SaveContext NormalizeSave(SaveContext context)
        {
            // SE's path may still name the source map. The Chore has no managed target path.
            if (synchronizedSaveDepth != 0) return new SaveContext(true, false, null);
            if (IsTrailSave && context != null) return new SaveContext(false, false, context.FilePath);
            return context;
        }

        internal static void RunSynchronizedSave(Action original)
        {
            synchronizedSaveDepth++;
            try { original(); }
            finally { synchronizedSaveDepth--; }
        }
    }
}
