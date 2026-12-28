using System;
using System.Collections.Generic;
using System.Diagnostics;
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

        // Only inventory already owned by the player goes through the normal material
        // debits. Missing goods go directly to the order, never through an AI stockpile.
        // Keep the full receipt immutable for demolition and other quote consumers.
        internal static bool Plan(PurchasePrice price, long budget, Func<string, int> balance,
            Func<string, int, long> quote, out PurchasePrice due, out int charge)
        {
            due = null;
            charge = 0;
            if (budget < 0 || !price.IsAI || !price.Customized) return false;
            var stock = new PurchasePrice(price.Player, true, price.Building, price.Unit, price.Variant) { Customized = true };
            long total = 0;
            foreach (var line in price.Lines)
            {
                int available = balance(line.Key);
                if (available < 0) return false;
                int take = Math.Min(available, line.Value);
                if (take > 0) stock.Lines.Add(line.Key, take);
                if (take == line.Value) continue;
                if (line.Value > 10000 || line.Key == nameof(eGoods.STORED_GOLD)) return false;
                long cost = quote(line.Key, line.Value - take);
                if (cost < 0 || cost > budget - total || cost > int.MaxValue - total) return false;
                total += cost;
            }
            due = stock;
            charge = (int)total;
            return true;
        }

        // One local, monotonic cooldown for all goods, order types and severities
        // of a player. Only the diagnostic depends on time, never the purchase.
        internal sealed class NoticeWindow
        {
            private readonly long[] next = new long[GamePlayerManagerAPI.MAX_PLAYERS + 1];
            private long session;

            internal bool Allow(long mission, int player, long now)
            {
                if (player <= 0 || player >= next.Length) return false;
                lock (next)
                {
                    if (session != mission)
                    {
                        session = mission;
                        Array.Clear(next, 0, next.Length);
                    }
                    if (now < next[player]) return false;
                    next[player] = now + 600L * Stopwatch.Frequency;
                    return true;
                }
            }
        }

        private static readonly NoticeWindow notices = new NoticeWindow();

        private static void Report(PurchasePrice price, string key, int missing, bool error, string reason)
        {
            if (!notices.Allow(MissionLifecycleService.ActiveContext?.SessionId ?? 0,
                price.Player, Stopwatch.GetTimestamp())) return;
            string target = price.Variant?.Key ?? (price.Building.IsValid ? price.Building.Key : price.Unit.ToString());
            string material = key == null ? string.Empty : $" good={key} missing={missing}";
            Internal.RuntimeHealth.Failure(ApiSharedRuntime.ProcessInstance.Logger, "ai-procurement", error,
                $"AI player={price.Player} target={target}{material}. {reason}");
        }

        private static long Quote(PurchasePrice price, string key, int count)
        {
            int player = price.Player;
            if (PurchaseCosts.Native.TryGetValue(key, out var native))
            {
                // Same events, player price and temporary modifiers as CEB10. Use
                // division before multiplication and reject overflow before booking.
                var manager = GamePlayerManagerAPI.Instance.GetPlayerManager();
                if (manager == IntPtr.Zero) return -1;
                return Economy.MarketPriceEvents.Dispatch(Economy.MarketPriceDirection.Buy,
                    manager, player, (int)native, count, (m, p, g, n) =>
                        checked((Economy.MarketEffects.Read(m, g, true) / 5) * n));
            }
            var good = PurchaseCosts.Find(key);
            if (good == null)
            {
                Report(price, key, count, true, "Unknown good. Check the cost rule and the supplying mod.");
                return -1;
            }
            Func<int, int> offer;
            lock (offers) offers.TryGetValue(key, out offer);
            int unit;
            try { unit = offer?.Invoke(player) ?? 0; }
            catch (Exception ex)
            {
                Report(price, key, count, true, "Buy offer failed: " + ex.Message);
                return -1;
            }
            if (unit <= 0)
            {
                Report(price, key, count, false, "No active buy offer. Supply the good or enable a market offer.");
                return -1;
            }
            var session = GameEffects.Current;
            if (session != null && session.Has(EffectCatalog.MarketPrice))
                unit = session.Evaluate(EffectSubject.Player(player), EffectCatalog.MarketPrice, unit,
                    new EffectContext(EffectAxis.Good, good.Effect).And(EffectAxis.Trade, EffectContext.Buy));
            return (long)count * unit;
        }

        internal static unsafe bool TryReserve(PurchasePrice price, out PurchasePrice due, out Func<bool, bool> finish)
        {
            due = null;
            finish = null;
            var bank = Economy.GoodsWalletNative.Instance;
            var world = bank.World;
            if (!enabled || !price.IsAI || !price.Customized || buying ||
                Multiplayer.MultiplayerResyncEvents.IsInProgress || world == null ||
                !(bank.EngineMonitor is object monitor) || !Monitor.IsEntered(monitor)) return false;
            int player = price.Player;
            if (!bank.TryGetGoldCell(player, out var wallet) ||
                !GamePlayerManagerAPI.Instance.TryGetPlayerResourcesById(player, out var r) || r == null ||
                wallet != &r->r_TotalGoodsGold ||
                !BuildingAccess.TryGetById((int)r->r_TradePostId, out var market, out _) ||
                market->r_AliveState != AliveState.IsAlive || market->r_BuildingType != eStructs.STRUCT_TRADEPOST ||
                market->r_PlayerIdOwner != player) return false;
            buying = true;
            try
            {
                int reserve = price.Building.IsValid ? price.Amount(eGoods.STORED_GOLD) :
                    Recruitment.RecruitmentGold.Quote(player, price.Unit, price.Variant);
                if (!Plan(price, (long)*wallet - reserve, key => PurchaseCosts.Balance(player, key),
                    (key, n) => Quote(price, key, n), out due, out int charge)) return false;
                if (!ReferenceEquals(world, bank.World) || !bank.TryGetGoldCell(player, out var current) ||
                    current != wallet || (long)*current - reserve < charge) return false;
                finish = success =>
                {
                    if (success || charge == 0) return true;
                    if (!ReferenceEquals(world, bank.World) || !bank.TryGetGoldCell(player, out var cell) ||
                        *cell > int.MaxValue - charge) return false;
                    *cell += charge;
                    return true;
                };
                *current -= charge;
                return true;
            }
            catch (Exception ex) { Report(price, null, 0, true, "Payment preparation failed: " + ex.Message); return false; }
            finally { buying = false; }
        }
    }
}
