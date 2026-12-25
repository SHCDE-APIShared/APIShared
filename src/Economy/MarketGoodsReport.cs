using System;
using System.Linq;
using System.Reflection;
using APIShared.Modifiers;
using APIShared.Patching;
using CrusaderDE;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Economy
{
    // UpdateSHGoodsData displays a stock-independent unit sale price. Its native
    // source CEB30 lacks a player and also values assets. Change only this view.
    internal static class MarketGoodsReport
    {
        private static SafeIlHook hook;
        private const long Projected = 1L << 48;
        private static long failures;

        internal static bool Install(out string reason)
        {
            reason = string.Empty;
            if (hook != null) return hook.IsApplied;
            var target = typeof(MainViewModel).GetMethod("UpdateSHGoodsData", BindingFlags.Public | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            if (target == null || target.ReturnType != typeof(void))
            { reason = "Missing goods report."; return false; }
            return SafeIlHook.TryInstall(APISharedPlugin.PluginGuid, "APIShared.MarketReport", target,
                Apply, null, out hook, out reason);
        }

        private static void Apply(ILContext il)
        {
            var code = il.Body.Instructions;
            var key = code.Single(i => i.OpCode == OpCodes.Stloc_1 && i.Previous.OpCode == OpCodes.Conv_I8 &&
                i.Previous.Previous.OpCode == OpCodes.Or && i.Next.OpCode == OpCodes.Ldloc_1);
            var fixedPrice = code.Single(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference field &&
                field.FullName == "System.Int16[] EngineInterface/PlayState::trade_sell_costs_fixed");
            var address = fixedPrice.Next.Next;
            var format = address.Next;
            if (il.Body.Variables[0].VariableType.MetadataType != MetadataType.Int32 ||
                il.Body.Variables[1].VariableType.MetadataType != MetadataType.Int64 ||
                fixedPrice.Next.OpCode != OpCodes.Ldloc_0 || address.OpCode != OpCodes.Ldelema ||
                format.OpCode != OpCodes.Call || !(format.Operand is MethodReference method) ||
                method.FullName != "System.String System.Int16::ToString()")
                throw new InvalidOperationException("Unexpected goods price display.");
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var writer = il.Body.GetILProcessor();
            writer.InsertBefore(key, Instruction.Create(OpCodes.Ldloc_0));
            writer.InsertBefore(key, Instruction.Create(OpCodes.Call, il.Import(typeof(MarketGoodsReport).GetMethod(nameof(Key), flags))));
            address.OpCode = OpCodes.Ldloc_1;
            address.Operand = null;
            format.Operand = il.Import(typeof(MarketGoodsReport).GetMethod(nameof(Format), flags));
        }

        // Vanilla ORs buy and sell, so two different pairs can share a cache key.
        // Store both amounts separately. On expiry the ordinary key forces a refresh.
        private static long Key(long original, int good)
        {
            try
            {
                var session = GameEffects.Current;
                if (good <= 0 || good >= (int)eGoods.Count || !MarketEffects.Active(session)) return original;
                var state = GameData.Instance.lastGameState;
                int amount = state.trade_buy_amounts[good];
                if (amount < 0) return original;
                int player = GamePlayerManagerAPI.Instance.GetLocalPlayerId();
                if (player < 1 || player > GamePlayerManagerAPI.MAX_PLAYERS) return original;
                int sell = MarketEffects.ReportSale(session, player, good);
                return Projected | ((long)amount << 32) | ((long)(ushort)state.trade_buy_costs[good] << 16) | (ushort)sell;
            }
            catch (Exception error)
            {
                if (FailureThrottle.ShouldReport(ref failures)) Health.HealthRuntime.Report("market report", error);
                return original;
            }
        }

        private static string Format(short[] prices, int good, long key) =>
            (key >> 48 == 1 ? unchecked((short)key) : prices[good]).ToString();
    }
}
