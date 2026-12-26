using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Goods;
using APIShared.Modifiers;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Costs
{
    /// <summary>Demand from actual AI payments only. No UI, dry run or persistent mod queue.</summary>
    public static class AiProcurement
    {
        private static volatile bool enabled;
        [ThreadStatic] private static bool buying;
        private static readonly Dictionary<string, Func<int, int>> offers =
            new Dictionary<string, Func<int, int>>(StringComparer.Ordinal);

        /// <summary>Off by default. A single host settings owner sets the same value on all peers before play.</summary>
        public static bool Enabled { get => enabled; set => enabled = value; }

        /// <summary>Offer a mod good for unlimited market purchase at a permanent gold price per unit.
        /// Register once per good on Unity before play, identically on every peer. First registration wins
        /// for the process. The read-only simulation callback receives the player ID. Return a positive
        /// price, or zero to close the offer. Buy-side effects apply afterwards. Inventory remains provider-owned.</summary>
        public static bool TryOffer(CustomGoodId good, Func<int, int> unitPrice)
        {
            if (good.OwnerGuid == null || good.LocalId == null || unitPrice == null) return false;
            string key = PurchaseCosts.KeyOf(good);
            lock (offers)
            {
                if (offers.ContainsKey(key)) return false;
                offers.Add(key, unitPrice);
                return true;
            }
        }

        // Every supported native material except gold occurs in 3EC90's priority list.
        // Leave existing orders and their BugfixesAndQoL provenance entirely alone.
        internal static int Request(eGoods good, int required, int stock, uint pending) =>
            pending == 0 && stock >= 0 && required > stock && required <= 10000 &&
            good != eGoods.STORED_GOLD && Buildings.HumanConstructionGoods.IsSupported(good)
                ? required - stock : 0;

        internal static unsafe void Supply(PurchasePrice price)
        {
            if (!enabled || !price.IsAI || !price.Customized || buying ||
                Multiplayer.MultiplayerResyncEvents.IsInProgress || Economy.GoodsWalletNative.Instance.World == null ||
                !(Economy.GoodsWalletNative.Instance.EngineMonitor is object monitor) || !Monitor.IsEntered(monitor)) return;
            int player = price.Player;
            if (!Economy.GoodsWalletNative.Instance.TryGetGoldCell(player, out var wallet) ||
                !GamePlayerManagerAPI.Instance.TryGetPlayerResourcesById(player, out var r) || r == null ||
                wallet != &r->r_TotalGoodsGold ||
                !BuildingAccess.TryGetById((int)r->r_TradePostId, out var market, out _) ||
                market->r_AliveState != AliveState.IsAlive || market->r_BuildingType != eStructs.STRUCT_TRADEPOST ||
                market->r_PlayerIdOwner != player) return;
            buying = true;
            try
            {
                int reserve = price.Building.IsValid ? price.Amount(eGoods.STORED_GOLD) :
                    Recruitment.RecruitmentGold.Quote(player, price.Unit, price.Variant);
                if (r->r_TotalGoodsGold < reserve) return;
                // Check the whole basket before spending. Never order equipment or a horse
                // inferred from a carrier. The original recruitment routine owns those.
                eGoods missing = eGoods.STORED_NULL;
                int required = 0, available = 0;
                long budget = r->r_TotalGoodsGold - (long)reserve;
                List<(PurchaseGood good, int count, int gold)> purchases = null;
                foreach (var line in price.Lines)
                {
                    int stock = PurchaseCosts.Balance(player, line.Key);
                    if (stock >= line.Value) continue;
                    if (stock < 0 || line.Value > 10000) return;
                    if (PurchaseCosts.Native.TryGetValue(line.Key, out var native))
                    {
                        if (missing == eGoods.STORED_NULL)
                        {
                            missing = native;
                            required = line.Value;
                            available = stock;
                        }
                        continue;
                    }
                    var good = PurchaseCosts.Find(line.Key);
                    if (good == null) return;
                    Func<int, int> offer;
                    lock (offers) if (!offers.TryGetValue(line.Key, out offer)) return;
                    int unit = offer(player);
                    if (unit <= 0) return;
                    var session = GameEffects.Current;
                    if (session != null && session.Has(EffectCatalog.MarketPrice))
                        unit = session.Evaluate(EffectSubject.Player(player), EffectCatalog.MarketPrice, unit,
                            new EffectContext(EffectAxis.Good, good.Effect).And(EffectAxis.Trade, EffectContext.Buy));
                    int count = line.Value - stock;
                    long total = (long)count * unit;
                    if (total < 0 || total > budget) return;
                    budget -= total;
                    if (purchases == null) purchases = new List<(PurchaseGood, int, int)>();
                    purchases.Add((good, count, (int)total));
                }
                if (missing != eGoods.STORED_NULL)
                {
                    // FBCB9319, offset 2A70, the game owns persistence, priority, lot pricing and payment.
                    uint* pending = &r->r_AIPendingMarketPurchaseAmountNull + (int)missing;
                    int quantity = Request(missing, required, available, *pending);
                    if (quantity > 0) *pending = (uint)quantity;
                    return;
                }
                if (purchases == null) return;
                foreach (var buy in purchases)
                {
                    // Return is the existing positive, capacity-checked inventory operation.
                    // A completed trade remains in stock even when the subsequent order fails.
                    if (r->r_TotalGoodsGold - (long)reserve < buy.gold ||
                        !buy.good.Return(player, buy.count)) return;
                    *wallet -= buy.gold;
                }
            }
            catch (Exception ex) { Health.HealthRuntime.Report("AI procurement", ex); }
            finally { buying = false; }
        }
    }
}
