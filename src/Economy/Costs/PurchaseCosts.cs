using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using APIShared.Buildings;
using APIShared.Goods;
using APIShared.Economy;
using APIShared.Modifiers;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Costs
{
    /// <summary>A registered virtual or stored good available to purchase rules.</summary>
    public sealed class PurchaseGood
    {
        private readonly CustomGoodsInventory.Listing listing;
        private readonly CustomGoodsClient provider;
        private readonly NativeStoredGood store;
        private readonly NativeStockpileGood pile;
        internal readonly CustomGoodId Id;
        internal PurchaseGood(CustomGoodId id, string name = null, CustomGoodsClient client = null,
            CustomGoodsInventory.Listing source = null, NativeStoredGood storage = null, NativeStockpileGood stockpile = null)
        {
            Id = id;
            DisplayName = name ?? id.LocalId;
            Key = PurchaseCosts.KeyOf(id);
            provider = client;
            listing = source;
            store = storage;
            pile = stockpile;
        }

        /// <summary>Stable settings key independent of language and registration order.</summary>
        public string Key { get; }
        /// <summary>Provider-supplied presentation name or local ID.</summary>
        public string DisplayName { get; }
        /// <summary>Use with Material for construction or Good for recruitment.</summary>
        public EffectKey Effect => new EffectKey(Id.OwnerGuid, Id.LocalId);
        private CustomGoodsInventory Inventory => provider != null ? provider.InventoryIdentity :
            listing != null && listing.Source.TryGetTarget(out var source) ? source : null;

        /// <summary>Unreserved inventory for the payer. Storage requires a live world.</summary>
        public int Available(int player)
        {
            if (store == null && pile == null)
                return Inventory is CustomGoodsInventory inv && inv.Read(Id, player, out var value) ? value.Available : 0;
            object monitor = NativeStorageRuntime.Instance.PurchaseMonitor;
            if (monitor == null) return 0;
            lock (monitor)
            {
                GoodsBalance stock;
                return (pile != null ? pile.TryGetStock(player, out stock, out _) : store.TryGetStock(player, out stock, out _))
                    ? stock.Available : 0;
            }
        }

        internal bool Take(int player, int n, out Func<bool, bool> finish) => Change(player, -n, out finish);
        internal bool Return(int player, int n) => Change(player, n, out _);

        private bool Change(int player, int delta, out Func<bool, bool> finish)
        {
            finish = null;
            if (store == null && pile == null)
                return Inventory is CustomGoodsInventory inv && inv.Purchase(Id, player, delta, out finish);

            // Physical storage owns both the ledger and occupied slots. Only use
            // authenticated exchanges. Reverse an unsuccessful order in the same scope.
            if (pile != null)
            {
                if (delta < 0) finish = success => success || ExchangePile(player, -delta);
                return ExchangePile(player, delta);
            }
            var runtime = NativeStorageRuntime.Instance;
            var changes = new List<NativeStorageChange>();
            if (delta < 0)
            {
                foreach (var row in runtime.ObserveGoodRows(Id))
                {
                    if (row.Player != player) continue;
                    if (!runtime.TryObserve(row.Slot, out var storage, out _) || storage.GlobalId != row.GlobalId ||
                        storage.PlayerId != player || storage.Pool != store.Pool) return false;
                    int amount = Math.Min(-delta, row.Quantity);
                    changes.Add(new NativeStorageChange(store, storage, -amount));
                    delta += amount;
                    if (delta == 0) break;
                }
                finish = success => success || Restore(changes);
            }
            else
            {
                for (int slot = 1; delta > 0 && slot < NativeStorageState.BuildingSlots; slot++)
                {
                    if (!runtime.TryObserve(slot, out var storage, out _) || storage.PlayerId != player ||
                        storage.Pool != store.Pool || storage.Available == 0) continue;
                    int amount = Math.Min(delta, storage.Available);
                    changes.Add(new NativeStorageChange(store, storage, amount));
                    delta -= amount;
                }
            }
            return delta == 0 && ExchangeStores(changes);
        }

        private bool Restore(List<NativeStorageChange> changes)
        {
            for (int i = 0; i < changes.Count; i++)
                changes[i] = new NativeStorageChange(store, changes[i].Storage, -changes[i].QuantityDelta);
            return ExchangeStores(changes);
        }

        private bool ExchangeStores(List<NativeStorageChange> changes) =>
            NativeStorageRuntime.Instance.TryExchangeBatch(Id.OwnerGuid, 0, changes, 0, out var status, out _, nativePurchase: true) &&
            status == GoodsTransactionStatus.Applied;

        private bool ExchangePile(int player, int delta) =>
            NativeStorageRuntime.Instance.TryExchangeStockpilePlayer(pile, player, 0, delta, 0,
                out var status, out _, nativePurchase: true) && status == GoodsTransactionStatus.Applied;
    }

    /// <summary>One read-only quote after resolution. Set costs only inside a registered rule.
    /// Recruitment excludes native equipment, horses and gold. Use RecruitmentGold for gold.</summary>
    public sealed class PurchasePrice
    {
        internal readonly SortedDictionary<string,int> Lines = new SortedDictionary<string,int>(StringComparer.Ordinal);
        internal bool Open, Customized;
        internal PurchasePrice(int payer, bool ai, ConstructionCostTarget target, eChimps unit, VariantOrder variant)
        {
            Player = payer;
            IsAI = ai;
            Building = target;
            Unit = unit;
            Variant = variant;
            Amounts = new ReadOnlyDictionary<string,int>(Lines);
        }

        /// <summary>Player slot of the payer.</summary>
        public int Player { get; }
        /// <summary>Game AI classification at quote time.</summary>
        public bool IsAI { get; }
        /// <summary>Valid only on construction.</summary>
        public ConstructionCostTarget Building { get; }
        /// <summary>Carrier on recruitment, otherwise zero.</summary>
        public eChimps Unit { get; }
        /// <summary>Producer-selected variant, null for originals.</summary>
        public VariantOrder Variant { get; }
        /// <summary>Positive final costs, keyed by native enum name or PurchaseGood.Key.</summary>
        public IReadOnlyDictionary<string,int> Amounts { get; }
        /// <summary>Current amount, including zero for an absent line.</summary>
        public int Get(string key) => Lines.TryGetValue(key, out int n) ? n : 0;
        /// <summary>Set or remove a material. Unknown mod keys remain unpayable.</summary>
        public void Set(string key, int amount)
        {
            if (!Open) throw new InvalidOperationException("Quote is closed.");
            if (string.IsNullOrEmpty(key) || key.Length > 600 || amount < 0 || amount > 10000 ||
                (!key.StartsWith("mod/", StringComparison.Ordinal) &&
                 (!PurchaseCosts.Native.TryGetValue(key, out var good) ||
                  (!Building.IsValid && good == eGoods.STORED_GOLD))))
                throw new ArgumentException("Unsupported purchase good or amount.");
            Customized = true;
            if (amount == 0) Lines.Remove(key);
            else Lines[key] = amount;
        }
        /// <summary>Current funds per line including custom reservations. Rechecked at execution.</summary>
        public int Maximum()
        {
            int max = int.MaxValue;
            foreach (var line in Lines)
            {
                int have = PurchaseCosts.Balance(Player, line.Key);
                max = Math.Min(max, Math.Max(0, have) / line.Value);
            }
            return max;
        }

        internal int Amount(eGoods good) => Get(good.ToString());
        internal ConstructionCostValues Row => new ConstructionCostValues(Amount(eGoods.STORED_WOOD_PLANKS),
            Amount(eGoods.STORED_STONE_BLOCKS), Amount(eGoods.STORED_IRON_INGOTS),
            Amount(eGoods.STORED_PITCH_RAW), Amount(eGoods.STORED_GOLD));
    }

    /// <summary>Process registrations on initialized Unity, before lobby or load. Supply identical
    /// rules and inventories on all peers. Providers own inventory persistence and replication.</summary>
    public static class PurchaseCosts
    {
        internal static readonly Dictionary<string,eGoods> Native = NativeMap();
        private static Dictionary<string,eGoods> NativeMap()
        {
            var map = new Dictionary<string,eGoods>(StringComparer.Ordinal);
            foreach (var good in HumanConstructionGoods.All) map.Add(good.ToString(), good);
            return map;
        }

        private static readonly object Gate = new object();
        private static readonly SortedDictionary<string,Action<PurchasePrice>> Buildings =
            new SortedDictionary<string,Action<PurchasePrice>>(StringComparer.Ordinal);
        private static readonly SortedDictionary<string,Action<PurchasePrice>> Units =
            new SortedDictionary<string,Action<PurchasePrice>>(StringComparer.Ordinal);
        private static volatile Action<PurchasePrice>[] build = Array.Empty<Action<PurchasePrice>>();
        private static volatile Action<PurchasePrice>[] recruit = Array.Empty<Action<PurchasePrice>>();
        private static readonly Dictionary<string, PurchaseGood> named = new Dictionary<string, PurchaseGood>(StringComparer.Ordinal);
        private static volatile Catalog current;
        [ThreadStatic] private static bool quoting;

        private sealed class Catalog
        {
            internal readonly CustomGoodsInventory.Listing[] Virtual = CustomGoodsInventory.Listings;
            internal readonly NativeStoredGood[] Stores = NativeStorageRuntime.Instance.PurchaseStores;
            internal readonly NativeStockpileGood[] Piles = NativeStorageRuntime.Instance.PurchasePiles;
            internal readonly IReadOnlyList<PurchaseGood> Items;
            internal bool Fresh => Virtual == CustomGoodsInventory.Listings && Stores == NativeStorageRuntime.Instance.PurchaseStores &&
                Piles == NativeStorageRuntime.Instance.PurchasePiles;

            internal Catalog()
            {
                var all = new SortedDictionary<string, PurchaseGood>(StringComparer.Ordinal);
                foreach (var item in Virtual) all[KeyOf(item.Id)] = new PurchaseGood(item.Id, source: item);
                foreach (var item in named) all[item.Key] = item.Value;
                foreach (var item in Stores) all[KeyOf(item.Key)] = new PurchaseGood(item.Key, storage: item);
                foreach (var item in Piles) all[KeyOf(item.Key)] = new PurchaseGood(item.Key, stockpile: item);
                Items = new List<PurchaseGood>(all.Values).AsReadOnly();
            }
        }

        /// <summary>Stable rule key, also usable before the supplying mod loads.</summary>
        public static string KeyOf(CustomGoodId id) =>
            "mod/" + Uri.EscapeDataString(id.OwnerGuid) + "/" + Uri.EscapeDataString(id.LocalId);

        /// <summary>Optional process-lifetime virtual provider and label. Physical storage takes precedence.</summary>
        public static bool TryOffer(CustomGoodsClient client, CustomGoodId id, string displayName, out PurchaseGood good)
        {
            good = null;
            if (client == null || string.IsNullOrWhiteSpace(displayName) || client.OwnerGuid != id.OwnerGuid ||
                !client.TryGetBalance(id.LocalId, 1, out _)) return false;
            var item = new PurchaseGood(id, displayName, client);
            lock (Gate)
            {
                if (named.ContainsKey(item.Key) || Array.Exists(NativeStorageRuntime.Instance.PurchaseStores, x => x.Key.Equals(id)) ||
                    Array.Exists(NativeStorageRuntime.Instance.PurchasePiles, x => x.Key.Equals(id))) return false;
                named.Add(item.Key, item);
                current = null;
                good = item;
                return true;
            }
        }

        /// <summary>Stable ordinal order, refreshed on registration.</summary>
        public static IReadOnlyList<PurchaseGood> Goods
        {
            get
            {
                var snapshot = current;
                if (snapshot != null && snapshot.Fresh) return snapshot.Items;
                lock (Gate) return (current = new Catalog()).Items;
            }
        }
        /// <summary>Returns null for an unavailable provider.</summary>
        public static PurchaseGood Find(string key)
        {
            foreach (var g in Goods) if (g.Key == key) return g;
            return null;
        }
        internal static int Balance(int player, string key) =>
            Native.TryGetValue(key, out var g) ? GamePlayerManagerAPI.Instance.GetGoodAmount(player, g) :
            Find(key)?.Available(player) ?? 0;

        /// <summary>One pure rule per GUID per domain. Ordinal owner order, then effects.
        /// Callbacks run during both UI and simulation. Register on Unity after LibraryLoaded.</summary>
        public static bool TryRegister(string owner, bool construction, Action<PurchasePrice> rule, out string reason)
        {
            reason = null;
            if (string.IsNullOrWhiteSpace(owner) || rule == null) { reason = "Rule and owner required."; return false; }
            if (!Enable(construction, out reason)) return false;
            lock (Gate)
            {
                var rules = construction ? Buildings : Units;
                if (rules.ContainsKey(owner)) { reason = "Duplicate purchase rule."; return false; }
                rules.Add(owner, rule);
                var snapshot = new Action<PurchasePrice>[rules.Count];
                rules.Values.CopyTo(snapshot, 0);
                if (construction) build = snapshot; else recruit = snapshot;
                return true;
            }
        }

        internal static bool Enable(bool construction, out string reason)
        {
            if (!construction) return Recruitment.RecruitmentGold.Enable(out reason);
            if (!HumanConstructionRuntime.Available) { reason = "Construction payment adapter unavailable."; return false; }
            return PurchaseHistory.Initialize(out reason) && ConstructionPriceNative.Enable(out reason) &&
                ConstructionPriceUi.Install(out reason);
        }
        internal static bool BuildingDemand => build.Length > 0 || GameEffects.Current?.Has(EffectCatalog.ConstructionCost) == true;
        internal static bool UnitDemand => recruit.Length > 0;

        /// <summary>Check the current native free-building exemption for the local preview.
        /// Call under the normal game read lock, outside price rules. Explicit free creation
        /// and editor operations are separate from this check.</summary>
        public static bool IsFreeConstruction(int player, ConstructionCostTarget target) =>
            !quoting && IsValidPlayer(player) &&
            HumanConstructionRuntime.PricedSession && HumanConstructionRuntime.IsFreeConstruction(target, player);

        /// <summary>Quote a construction before free-placement exemptions and legacy credits.</summary>
        public static PurchasePrice Construction(int player, ConstructionCostTarget target, VariantOrder variant = null)
        {
            if (!target.IsValid || (variant != null && (!variant.IsBuilding ||
                !ConstructionCostTarget.FromStructure((eStructs)variant.NativeType).Equals(target))))
                throw new ArgumentException("Invalid construction target.");
            ConstructionCostValues basis = default;
            if (target.SupportsVanillaCosts && !ConstructionCosts.TryGetCurrent(target, out basis, out string why))
                throw new InvalidOperationException(why);
            return Resolve(player, target, default, variant, basis);
        }
        /// <summary>Quote goods in addition to the native recruitment equipment and gold.</summary>
        public static PurchasePrice RecruitmentGoods(int player, eChimps carrier, VariantOrder variant = null)
        {
            if ((int)carrier <= 0 || (int)carrier >= APIShared.Units.UnitVariantValuesRuntime.Rows || (variant != null && (variant.IsBuilding || variant.NativeType != (int)carrier)))
                throw new ArgumentException("Invalid recruitment target.");
            return Resolve(player, default, carrier, variant, default);
        }
        internal static bool IsValidPlayer(int player) => player > 0 && player <= GamePlayerManagerAPI.MAX_PLAYERS;

        internal static PurchasePrice Resolve(int player, ConstructionCostTarget target, eChimps carrier,
            VariantOrder variant, ConstructionCostValues basis)
        {
            if (quoting || !IsValidPlayer(player))
                throw new InvalidOperationException("Invalid or recursive purchase quote.");
            quoting = true;
            try
            {
                var price = new PurchasePrice(player, GamePlayerManagerAPI.Instance.IsAIPlayer(player), target, carrier, variant);
                if (target.IsValid)
                    foreach (var line in Native)
                    {
                        int n = basis.GetAmount(line.Value);
                        if (n > 0) price.Lines.Add(line.Key, n);
                    }
                price.Open = true;
                try { foreach (var rule in target.IsValid ? build : recruit) rule(price); }
                finally { price.Open = false; }
                var session = GameEffects.Current;
                var key = target.IsValid ? EffectCatalog.ConstructionCost : EffectCatalog.RecruitmentGoods;
                if (session != null && session.Has(key) && price.Lines.Count != 0)
                {
                    EffectKey type = target.IsValid ?
                        (variant == null ? GameEffects.Building((eStructs)target.Row) : GameEffects.BuildingVariant(variant.OwnerGuid, variant.VariantId)) :
                        (variant == null ? GameEffects.Unit(carrier) : GameEffects.UnitVariant(variant.OwnerGuid, variant.VariantId));
                    var subject = new EffectSubject(target.IsValid ? EffectDomain.Building : EffectDomain.Unit, 1, 1, 1, type, player);
                    foreach (var line in new List<KeyValuePair<string,int>>(price.Lines))
                    {
                        EffectKey material;
                        if (Native.TryGetValue(line.Key, out var g)) material = GameEffects.Good(g);
                        else if (Find(line.Key) is PurchaseGood offered) material = offered.Effect;
                        else continue;
                        var facts = new EffectContext(target.IsValid ? EffectAxis.Material : EffectAxis.Good, material);
                        int n = session.Evaluate(subject, key, line.Value, facts);
                        if (n != line.Value) price.Customized = true;
                        if (n == 0) price.Lines.Remove(line.Key);
                        else price.Lines[line.Key] = n;
                    }
                }
                return price;
            }
            finally { quoting = false; }
        }
    }
}
