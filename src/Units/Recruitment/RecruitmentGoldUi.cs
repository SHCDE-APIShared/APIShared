using System;
using System.Reflection;
using APIShared.Patching;
using CrusaderDE;
using Mono.Cecil;
using System.Collections.Generic;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Recruitment
{
    // Patch the consumers, leaving the Script Extender's global GameData detour intact.
    internal static class RecruitmentGoldUi
    {
        private static SafeIlHook availability, common, support;
        private static long failures;

        internal static bool Install(out string reason) =>
            Attach(typeof(FatControler), "NoesisGUIUpdateChecksInGame", 31, ref availability, out reason) &&
            Attach(typeof(MainViewModel), "setCreateTroopText", 1, ref common, out reason) &&
            Attach(typeof(MainViewModel), "ButtonEnterCreateTroop", 4, ref support, out reason);

        private static bool Attach(Type type, string name, int count, ref SafeIlHook hook, out string reason)
        {
            reason = string.Empty;
            if (hook != null) return hook.IsApplied;
            var target = type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null, name == "ButtonEnterCreateTroop" ? new[] { typeof(object) } : Type.EmptyTypes, null);
            if (target == null || target.ReturnType != typeof(void))
            { reason = "Missing recruitment HUD method " + name; return false; }
            return SafeIlHook.TryInstall(APISharedPlugin.PluginGuid, "APIShared.Gold." + name, target,
                il => Apply(il, count), null, out hook, out reason);
        }

        private static void Apply(ILContext il, int expected)
        {
            var replacement = il.Import(typeof(RecruitmentGoldUi).GetMethod(nameof(Display),
                BindingFlags.NonPublic | BindingFlags.Static));
            if (expected == 31)
            {
                var store = System.Linq.Enumerable.Single(il.Body.Instructions, i => i.OpCode == OpCodes.Stfld &&
                    i.Operand is FieldReference field && field.Name == "lastTroopsAmountToMakeMax");
                if (!(store.Previous.Operand is VariableDefinition count) || count.VariableType.MetadataType != MetadataType.Int32)
                    throw new InvalidOperationException("Unexpected Ctrl quantity layout.");
                var edit = new ILCursor(il);
                edit.Goto(store, MoveType.Before);
                edit.Emit(OpCodes.Call, il.Import(typeof(RecruitmentGoldUi).GetMethod(nameof(Limit),
                    BindingFlags.NonPublic | BindingFlags.Static)));
                edit.Emit(OpCodes.Dup);
                edit.Emit(OpCodes.Stloc, count);
            }
            var comparisons = new List<Instruction>();
            int found = 0;
            foreach (var instruction in il.Body.Instructions)
            {
                if (instruction.OpCode != OpCodes.Call || !(instruction.Operand is MethodReference method) ||
                    method.FullName != "System.Int32 GameData::getChimpGoldCost(System.Int32)") continue;
                if (expected == 31 && instruction.Next.Next.OpCode == OpCodes.Mul)
                    comparisons.Add(instruction.Next.Next);
                instruction.Operand = replacement;
                found++;
            }
            if (found != expected || (expected == 31 && comparisons.Count != 30))
                throw new InvalidOperationException("Unexpected recruitment HUD price or comparison layout.");
            // A large buff on another button can overflow Int32 when multiplied by
            // the hovered type's Ctrl count. Compare the full product to the wallet.
            var compare = il.Import(typeof(RecruitmentGoldUi).GetMethod(nameof(Affordable),
                BindingFlags.NonPublic | BindingFlags.Static));
            foreach (var multiply in comparisons)
            {
                var branch = multiply.Next.Next;
                var op = branch.OpCode;
                if (op == OpCodes.Ble || op == OpCodes.Ble_S) branch.OpCode = OpCodes.Brtrue;
                else if (op == OpCodes.Bgt || op == OpCodes.Bgt_S) branch.OpCode = OpCodes.Brfalse;
                else throw new InvalidOperationException("Unexpected recruitment comparison.");
                multiply.OpCode = OpCodes.Nop;
                il.Body.GetILProcessor().InsertBefore(branch, Instruction.Create(OpCodes.Call, compare));
            }
        }

        private static int Limit(int vanilla)
        {
            if (vanilla <= 0 || !Costs.PurchaseCosts.UnitDemand) return vanilla;
            try
            {
                int player = GamePlayerManagerAPI.Instance.GetLocalPlayerId();
                var type = (eChimps)MainViewModel.Instance.lastTroopBuildChimp;
                if (!Costs.PurchaseCosts.IsValidPlayer(player) || (int)type <= 0 || type == eChimps.CHIMP_NUM_TYPES) return vanilla;
                return Math.Min(vanilla, Costs.PurchaseCosts.RecruitmentGoods(player, type).Maximum());
            }
            catch (Exception error) { Health.HealthRuntime.Report("recruitment maximum", error); return vanilla; }
        }

        internal static bool Affordable(int price, int amount, int gold) => (long)price * amount <= gold;

        private static int Display(int type)
        {
            try
            {
                int player = GamePlayerManagerAPI.Instance.GetLocalPlayerId();
                if (player > 0 && player <= GamePlayerManagerAPI.MAX_PLAYERS)
                    return RecruitmentGold.Quote(player, (eChimps)type, VariantOrders.RecruitmentFor(player, type));
            }
            catch (Exception error)
            {
                if (FailureThrottle.ShouldReport(ref failures)) Health.HealthRuntime.Report("recruitment HUD", error);
            }
            return GameData.getChimpGoldCost(type);
        }
    }
}
