using System;
using System.Runtime.InteropServices;
using APIShared.Modifiers;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Economy
{
    // One immutable context per native good and direction. The cache is bounded by
    // player slots and cells, and never survives an instance or input change.
    internal static class MarketEffects
    {
        private const int Cells = (int)eGoods.Count * 2;
        private static readonly EffectContext[] Facts = CreateFacts();
        [ThreadStatic] private static Cache cache;

        private static EffectContext[] CreateFacts()
        {
            var facts = new EffectContext[Cells];
            for (int i = 2; i < Cells; i++)
                facts[i] = new EffectContext(EffectAxis.Good, GameEffects.Good((eGoods)(i / 2)))
                    .And(EffectAxis.Trade, i % 2 == 0 ? EffectContext.Buy : EffectContext.Sell);
            return facts;
        }

        private sealed class Cache
        {
            internal EffectInstance[] Snapshot;
            internal bool Active;
            internal readonly (bool valid, int input, int output)[] Prices =
                new (bool, int, int)[Cells * (GamePlayerManagerAPI.MAX_PLAYERS + 1)];
        }

        internal static bool Active(EffectSession session)
        {
            if (session == null || !MarketPriceNativeRuntime.MarketReady) return false;
            var state = cache ?? (cache = new Cache());
            var snapshot = session.Instances;
            if (state.Snapshot != snapshot)
            {
                state.Active = session.Has(EffectCatalog.MarketPrice);
                Array.Clear(state.Prices, 0, state.Prices.Length);
                state.Snapshot = snapshot;
            }
            return state.Active;
        }

        internal static int Resolve(EffectSession session, int player, int good, bool buying, int permanent)
        {
            if (player < 1 || player > GamePlayerManagerAPI.MAX_PLAYERS || good <= 0 ||
                good >= (int)eGoods.Count || permanent < 0 || !Active(session)) return permanent;
            int index = good * 2 + (buying ? 0 : 1);
            ref var cell = ref cache.Prices[player * Cells + index];
            if (cell.valid && cell.input == permanent) return cell.output;
            var payer = EffectSubject.Player(player);
            int result = session.Evaluate(payer, EffectCatalog.MarketPrice, permanent, Facts[index]);
            cell = (true, permanent, result);
            return result;
        }

        // A displayed sale with no stock still needs a unit price. Read the
        // actual permanent lot under the same monitor as AI substitutions.
        internal static int ReportSale(EffectSession session, int player, int good)
        {
            lock (Internal.EngineMonitor.Current)
            {
                var manager = GamePlayerManagerAPI.Instance.GetPlayerManager();
                return Resolve(session, player, good, false, Read(manager, good, false)) / 5;
            }
        }

        internal static int Read(IntPtr manager, int good, bool buying)
            => Marshal.ReadInt32(manager, MarketPriceNativeRuntime.BuyPriceTableOffset + good * 8 + (buying ? 0 : 4));
    }
}
