using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using APIShared.Modifiers;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using SHCDESE.API;
using SHCDESE.Interop;
using Yield = SHCDESE.Detours.BulkUnitDetours.c_game_unit_calculate_worker_good_yield_delegate;

namespace APIShared.Economy
{
    // One scoped lookup entry, consumed synchronously under the same engine monitor as OriginalUnit.
    // The existing quantizer remains the only writer of physical credits and zero-batch flags.
    internal static unsafe class WorkerOutputEffects
    {
        private static Patching.SafeIlHook hook;
        internal static bool Enable(out string reason)
        {
            if (!WorkerProductionRuntime.BaseAvailable)
            { reason = "The extended production backend is unavailable."; return false; }
            if (hook == null && !Patching.SafeIlHook.TryInstall(APISharedPlugin.PluginGuid, "APIShared.Effects.Batch",
                WorkerProductionYieldContext.Resolve(), Rewrite, BepInEx.Logging.Logger.CreateLogSource("APIShared.WorkerOutputEffects"), out hook, out reason)) return false;
            if (!WorkerProductionModifiers.TryRegister(APISharedPlugin.PluginGuid, "effects-output", out var handle, out reason)) return false;
            var one = ValueModifierContribution.Factor(1m);
            var roles = new Dictionary<eChimps, WorkerProductionValues>();
            foreach (var role in WorkerProductionModifiers.SupportedWorkers)
                if (role != eChimps.CHIMP_TYPE_MILLER) roles.Add(role, new WorkerProductionValues(one, one));
            handle.SetProfile(new WorkerProductionProfile(roles) { RuntimeEffects = true });
            return true;
        }

        internal static void Rewrite(ILContext il)
        {
            // Keep Pre, skip, Post and the original actor's try/finally intact.
            var call = il.Body.Instructions.Single(i => i.OpCode == OpCodes.Callvirt &&
                i.Operand is MethodReference m && m.Name == "Invoke" &&
                m.DeclaringType.FullName.Replace('/', '+') == typeof(Yield).FullName);
            call.OpCode = OpCodes.Call;
            call.Operand = il.Import(typeof(WorkerOutputEffects).GetMethod(nameof(Invoke), BindingFlags.Static | BindingFlags.NonPublic));
        }

        private static long Invoke(Yield original, int id, int input, int bonus)
        {
            long* slot = (long*)WorkerProductionRuntime.EffectSlot;
            long previous = *slot;
            long* entry = stackalloc long[4];
            *slot = 0;
            try
            {
                try { if (Prepare(input, entry)) *slot = (long)entry; }
                catch (Exception error) { Health.HealthRuntime.Report("production effect", error); }
                return original(id, input, bonus);
            }
            finally { *slot = previous; }
        }

        private static bool Prepare(int input, long* entry)
        {
            var session = GameEffects.Current;
            if (session == null || !session.Has(EffectCatalog.Production) ||
                (uint)input > WorkerProductionCompiler.MaximumInput) return false;
            var rules = WorkerProductionRuntime.ActiveOutput;
            if (rules == null || !rules.HasBaseContributions) return false;
            int actor = *(int*)WorkerProductionYieldContext.OriginalUnitAddress;
            if (!UnitAccess.TryGetById(actor, out GameUnit* worker, out _) ||
                worker->r_ControllableForPlayerId < 1 || worker->r_ControllableForPlayerId > GamePlayerManagerAPI.MAX_PLAYERS ||
                !GameEffects.TryGet(EffectDomain.Building, worker->r_LinkedProductionBuildingId, out var home) ||
                home.GlobalId != worker->r_LinkedProductionBuildingGlobalId || home.Owner != worker->r_ControllableForPlayerId ||
                !session.Applies(home, EffectCatalog.Production)) return false;
            var role = worker->r_UnitChimp;
            if (role == eChimps.CHIMP_TYPE_QUARRY_OX) role = eChimps.CHIMP_TYPE_QUARRY_GRUNT;
            if (role == eChimps.CHIMP_TYPE_MILLER || !WorkerProductionCompiler.IsWorker(role)) return false;
            var basis = rules.GetEntry(role, WorkerProductionRuntime.IsAiRole(home.Owner), input);
            session.GetRatio(home, EffectCatalog.Production, 1, out var n, out var d);
            if (n == d) return false;
            int limit = WorkerProductionCompiler.MaximumBase(rules.FixedBonusPercent, role,
                WorkerProductionCompiler.MaximumFearBonus(rules.FearBonusByLevel));
            var scaled = Scale(basis, n, d, limit);
            entry[0] = scaled.Whole; entry[1] = (long)scaled.Numerator; entry[2] = (long)scaled.Denominator;
            entry[3] = ((long)worker->r_GlobalId << 32) | (uint)input;
            return true;
        }

        internal static WorkerProductionCompiledEntry Scale(WorkerProductionCompiledEntry basis, BigInteger n, BigInteger d, int limit)
        {
            BigInteger units = (BigInteger)basis.Whole * basis.Denominator + basis.Numerator;
            units = BigInteger.Min((units * n + d / 2) / d, (BigInteger)limit * basis.Denominator);
            var whole = BigInteger.DivRem(units, basis.Denominator, out var fraction);
            return new WorkerProductionCompiledEntry((uint)whole, (ulong)fraction, basis.Denominator);
        }
    }
}
