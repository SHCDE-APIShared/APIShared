using System;
using System.Linq;
using System.Reflection;
using APIShared.Buildings;
using APIShared.Patching;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using R3;
using SHCDESE.API;
using SHCDESE.EventAPI;
using SHCDESE.Interop;

namespace APIShared.Costs
{
    internal static class ConstructionPriceUi
    {
        private static SafeIlHook hook;
        private static IDisposable woodRepair, stoneRepair;

        internal static bool Install(out string reason)
        {
            reason = null;
            if (hook != null) return hook.IsApplied;
            var target = typeof(GameData).GetMethod(nameof(GameData.getStructureCosts), BindingFlags.Static | BindingFlags.Public);
            if (!SafeIlHook.TryInstall(APISharedPlugin.PluginGuid, "Construction.PlayerMaterials", target,
                Modify, null, out hook, out reason)) return false;
            woodRepair = BuildingR3EventHooks.OnBuildingCalculateWoodRepairCost.Observable.Subscribe(e =>
                e.RepairCost = Repair(e.BuildingId, true, e.RepairCost));
            stoneRepair = BuildingR3EventHooks.OnBuildingCalculateStoneRepairCost.Observable.Subscribe(e =>
                e.RepairCost = Repair(e.BuildingId, false, e.RepairCost));
            return true;
        }

        private static void Modify(ILContext il)
        {
            var stores = il.Body.Instructions.Where(i => i.OpCode == OpCodes.Stind_I4).ToArray();
            if (stores.Length != 5 || il.Method.Parameters.Count != 6)
                throw new InvalidOperationException("Unexpected construction HUD price layout.");
            // Free and invalid rows skip the five stores altogether.
            var edit = new ILCursor(il);
            edit.Goto(stores[4], MoveType.After);
            for (int i = 0; i < 6; i++) edit.Emit(OpCodes.Ldarg, il.Method.Parameters[i]);
            edit.Emit(OpCodes.Call, il.Import(typeof(ConstructionPriceUi).GetMethod(nameof(Display),
                BindingFlags.NonPublic | BindingFlags.Static)));
        }

        private static void Display(int type, ref int wood, ref int stone, ref int iron, ref int pitch, ref int gold)
        {
            try
            {
                if (!PurchaseCosts.BuildingDemand || !HumanConstructionRuntime.PricedSession) return;
                int player = GamePlayerManagerAPI.Instance.GetLocalPlayerId();
                if (player <= 0) return;
                var target = ConstructionCostTarget.FromStructure((eStructs)type);
                if (!target.SupportsVanillaCosts) return;
                var price = HumanConstructionRuntime.CurrentPrice(player, target);
                if (price == null) return;
                var row = price.Row;
                wood = row.Wood; stone = row.Stone; iron = row.Iron; pitch = row.Pitch; gold = row.Gold;
            }
            catch (Exception error) { Health.HealthRuntime.Report("construction display", error); }
        }

        private static unsafe int Repair(int id, bool wood, int fallback)
        {
            try
            {
                if (!PurchaseCosts.BuildingDemand || !BuildingAccess.TryGetById(id, out GameBuilding* b, out _)) return fallback;
                var target = ConstructionCostTarget.FromStructure(b->r_BuildingType);
                var price = HumanConstructionRuntime.CurrentPrice(b->r_PlayerIdOwner, target);
                if (price == null || !ConstructionCosts.TryGetCurrent(target, out var current, out _)) return fallback;
                int n = wood ? price.Row.Wood : price.Row.Stone;
                if (n == (wood ? current.Wood : current.Stone)) return fallback;
                return BuildingRepairService.RepairCost(n, b->r_CurrentHealth, b->r_MaxHealth);
            }
            catch (Exception error) { Health.HealthRuntime.Report("repair material", error); return fallback; }
        }
    }
}
