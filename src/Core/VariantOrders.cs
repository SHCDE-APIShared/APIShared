using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;

using APIShared.Units;
using SHCDESE.Interop;

namespace APIShared
{
    /// <summary>A registered variant requested before a synchronous purchase. Any-thread immutable value.
    /// Key is stable across loads and safe in case-insensitive settings stores.</summary>
    public sealed class VariantOrder
    {
        internal VariantOrder(string owner, string id, bool building, int type)
        {
            OwnerGuid = owner;
            VariantId = id;
            IsBuilding = building;
            NativeType = type;
            Key = (building ? "bv." : "uv.") + BitConverter.ToString(System.Text.Encoding.UTF8.GetBytes(
                UnitCatalog.KeyOf(owner, id))).Replace("-", "");
        }
        /// <summary>Owner GUID.</summary>
        public string OwnerGuid { get; }
        /// <summary>Owner-local variant ID.</summary>
        public string VariantId { get; }
        /// <summary>True for buildings, false for troops.</summary>
        public bool IsBuilding { get; }
        /// <summary>Carrier structure or unit type after acquisition.</summary>
        public int NativeType { get; }
        /// <summary>Opaque, stable, case-preserving settings key.</summary>
        public string Key { get; }
        /// <summary>Unambiguous label when no localized name exists.</summary>
        public override string ToString() => VariantId + " (" + OwnerGuid + ")";
    }

    /// <summary>Combined restrictions on one purchase. The producer owns its base price,
    /// affordability check, payment, rollback and marking. This quote never mutates the world.</summary>
    public sealed class VariantQuote
    {
        private readonly Dictionary<eGoods, int> extras = new Dictionary<eGoods, int>();
        /// <summary>True only for the recruitment-specific quote and purchase methods. Gold
        /// included by a RecruitmentGold rule must be omitted from this quote's extras.</summary>
        public bool UsesRecruitmentGold { get; }
        internal VariantQuote(bool recruitment = false) { UsesRecruitmentGold = recruitment; ExtraCosts = new ReadOnlyDictionary<eGoods, int>(extras); }
        /// <summary>Additional goods per item, excluding the producer's base price.</summary>
        public IReadOnlyDictionary<eGoods, int> ExtraCosts { get; }
        /// <summary>Maximum remaining items, or int.MaxValue if unrestricted.</summary>
        public int Remaining { get; private set; } = int.MaxValue;
        /// <summary>During the callback only. Restrictions from all providers intersect.</summary>
        public void LimitTo(int remaining) => Remaining = Math.Min(Remaining, Math.Max(0, remaining));
        /// <summary>During the callback only. Nonnegative contributions from all providers add up.</summary>
        public void AddCost(eGoods good, int amount)
        {
            if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
            if (amount == 0) return;
            extras.TryGetValue(good, out int old);
            extras[good] = checked(old + amount);
        }
    }

    /// <summary>Opt-in purchase coordination. Producers must announce the intended variant before
    /// acquisition, on every peer. A later TryMark cannot identify an earlier purchase.</summary>
    public static class VariantOrders
    {
        private static readonly Lazy<BepInEx.Logging.ManualLogSource> log = new Lazy<BepInEx.Logging.ManualLogSource>(() => BepInEx.Logging.Logger.CreateLogSource("APIShared.VariantOrders"));
        private static readonly SortedDictionary<string, Action<VariantOrder, int, VariantQuote>> rules =
            new SortedDictionary<string, Action<VariantOrder, int, VariantQuote>>(StringComparer.Ordinal);
        private static Action<VariantOrder, int, VariantQuote>[] snapshot = Array.Empty<Action<VariantOrder, int, VariantQuote>>();
        [ThreadStatic] private static VariantOrder current;
        [ThreadStatic] private static int player;
        [ThreadStatic] private static bool evaluating;

        /// <summary>Register once per owner during startup, for the process. Providers run in ordinal
        /// owner order on the caller's thread and must only read state and contribute to this quote.</summary>
        public static bool TryRegister(string ownerGuid, Action<VariantOrder, int, VariantQuote> rule)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid) || rule == null) return false;
            lock (rules)
            {
                if (rules.ContainsKey(ownerGuid)) return false;
                rules.Add(ownerGuid, rule);
                var next = new Action<VariantOrder, int, VariantQuote>[rules.Count];
                rules.Values.CopyTo(next, 0);
                Volatile.Write(ref snapshot, next);
                return true;
            }
        }

        /// <summary>Query for presentation or immediately before an order. Invalid arguments,
        /// recursive evaluation and provider failures refuse the quote. Never retain across ticks.</summary>
        public static bool TryQuote(VariantOrder order, int playerId, out VariantQuote quote) =>
            TryQuote(order, playerId, false, out quote);

        private static bool TryQuote(VariantOrder order, int playerId, bool recruitment, out VariantQuote quote)
        {
            quote = null;
            if (order == null || playerId <= 0 || playerId > SHCDESE.API.GamePlayerManagerAPI.MAX_PLAYERS || evaluating) return false;
            evaluating = true;
            try
            {
                var result = new VariantQuote(recruitment);
                foreach (var rule in Volatile.Read(ref snapshot)) rule(order, playerId, result);
                quote = result;
                return true;
            }
            catch (Exception error)
            {
                log.Value.LogError(error);
                return false;
            }
            finally { evaluating = false; }
        }

        /// <summary>Preview the remaining producer-owned charges for a unit. Combine with
        /// Recruitment.RecruitmentGold.Quote for the native price. Same lifetime as TryQuote.</summary>
        public static bool TryQuoteRecruitment(VariantOrder order, int playerId, out VariantQuote quote)
        {
            quote = null;
            return order != null && !order.IsBuilding && TryQuote(order, playerId, true, out quote);
        }

        [ThreadStatic] private static bool nativeRecruitment;
        internal static VariantOrder RecruitmentFor(int payer, int carrier) =>
            nativeRecruitment && player == payer && current?.NativeType == carrier ? current : null;

        /// <summary>Like TryPurchase, for one synchronous native unit recruitment only. The executor
        /// pays RecruitmentGold. The producer owns remaining extras, marking and rollback. Never wrap
        /// queued MakeTroop here. Carry the variant ID to the synchronized executor on every peer.</summary>
        public static bool TryPurchaseRecruitment(VariantOrder order, int playerId, Func<VariantQuote, bool> purchase)
        {
            if (order == null || order.IsBuilding) return false;
            return Purchase(order, playerId, purchase, true);
        }

        /// <summary>Only inside the producer's synchronous callback, for this player. No authority
        /// for unrelated actions, deferred work or another thread.</summary>
        public static VariantOrder Current(int playerId) => playerId == player ? current : null;

        /// <summary>Execute exactly one purchase on the simulation thread. Requires a synchronized,
        /// authorized caller. Rechecks available capacity, forbids nesting and clears intent even on
        /// exception. The producer checks and pays the combined price, performs and marks one purchase
        /// before returning. Exceptions propagate. Never save, dispatch or pump the loop in the callback.</summary>
        public static bool TryPurchase(VariantOrder order, int playerId, Func<VariantQuote, bool> purchase) =>
            Purchase(order, playerId, purchase, false);

        private static bool Purchase(VariantOrder order, int playerId, Func<VariantQuote, bool> purchase, bool recruitment)
        {
            if (purchase == null || current != null || !TryQuote(order, playerId, recruitment, out var quote) || quote.Remaining == 0) return false;
            nativeRecruitment = recruitment;
            current = order;
            player = playerId;
            try { return purchase(quote); }
            finally { nativeRecruitment = false; current = null; player = 0; }
        }
    }
}
