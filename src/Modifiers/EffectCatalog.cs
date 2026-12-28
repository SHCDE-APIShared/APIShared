using System;
using System.Collections.Generic;
using System.Linq;

namespace APIShared.Modifiers
{
    /// <summary>Domain of a modifier target. A player does not need a unit or building.</summary>
    public enum EffectDomain
    {
        /// <summary>Individual unit.</summary>
        Unit = 1,
        /// <summary>Placed structure.</summary>
        Building,
        /// <summary>Player-only value.</summary>
        Player,
    }

    /// <summary>Optional conditions in addition to the lifetime and type of an individual target.</summary>
    [Flags]
    public enum EffectBinding
    {
        /// <summary>No extra condition.</summary>
        None = 0,
        /// <summary>End on target ownership transfer.</summary>
        TargetOwner = 1,
        /// <summary>Require a living source.</summary>
        SourceAlive = 2,
        /// <summary>End on source ownership transfer or removal.</summary>
        SourceOwner = 4,
        /// <summary>Only apply to the source owner's objects.</summary>
        SameOwner = 8,
    }

    /// <summary>Stable provider-local name. Comparisons are ordinal. Neither part may be empty.</summary>
    public readonly struct EffectKey : IEquatable<EffectKey>, IComparable<EffectKey>
    {
        /// <summary>Provider GUID.</summary>
        public string Owner { get; }
        /// <summary>Provider-local identifier.</summary>
        public string Name { get; }
        /// <summary>Construct a key with two nonblank components.</summary>
        public EffectKey(string owner, string name)
        {
            Owner = Check(owner);
            Name = Check(name);
        }
        internal static bool IsIdentifier(string s)
        {
            if (string.IsNullOrWhiteSpace(s) || s.Length > 256 || s.IndexOf('\0') >= 0) return false;
            // Both the catalog manifest and save codec need lossless UTF-8.
            for (int i = 0; i < s.Length; i++)
            {
                if (!char.IsSurrogate(s[i])) continue;
                if (!char.IsSurrogatePair(s, i)) return false;
                i++;
            }
            return true;
        }

        internal static string Check(string s)
        {
            if (!IsIdentifier(s))
                throw new ArgumentException("Expected a nonempty Unicode identifier of at most 256 characters.");
            return s;
        }
        internal bool Valid => Owner != null && Name != null;
        /// <summary>Compare owner then name using ordinal ordering.</summary>
        public int CompareTo(EffectKey other)
        {
            int c = string.CompareOrdinal(Owner, other.Owner);
            return c != 0 ? c : string.CompareOrdinal(Name, other.Name);
        }
        /// <summary>Equal when both components match.</summary>
        public bool Equals(EffectKey other) => Owner == other.Owner && Name == other.Name;
        /// <summary>Tests value equality.</summary>
        public override bool Equals(object obj) => obj is EffectKey key && Equals(key);
        /// <summary>Process-local lookup hash, never a network identity.</summary>
        public override int GetHashCode() => (Owner?.GetHashCode() ?? 0) * 397 ^ (Name?.GetHashCode() ?? 0);
        /// <summary>Human-readable label only.</summary>
        public override string ToString() => Owner + "/" + Name;
    }

    /// <summary>Immutable simulation identity. Use the actual owner, never an occupier. Generation changes on reinitialization.</summary>
    public readonly struct EffectSubject
    {
        /// <summary>Target kind.</summary>
        public EffectDomain Domain { get; }
        /// <summary>One-based game slot or player ID.</summary>
        public int Id { get; }
        /// <summary>Native instance identity.</summary>
        public uint GlobalId { get; }
        /// <summary>Initialization generation in this mission.</summary>
        public uint Generation { get; }
        /// <summary>Logical type including the variant owner.</summary>
        public EffectKey Type { get; }
        /// <summary>Actual player ID, zero for neutral.</summary>
        public int Owner { get; }
        /// <summary>Create a verified subject from a live generation.</summary>
        public EffectSubject(EffectDomain domain, int id, uint globalId, uint generation, EffectKey type, int owner)
        {
            if ((domain < EffectDomain.Unit || domain > EffectDomain.Player) || id <= 0 || !type.Valid || owner < 0 ||
                globalId == 0 || generation == 0) throw new ArgumentException("Invalid simulation identity.");
            Domain = domain; Id = id; GlobalId = globalId; Generation = generation; Type = type; Owner = owner;
        }
        /// <summary>Player-only target.</summary>
        public static EffectSubject Player(int id) =>
            new EffectSubject(EffectDomain.Player, id, (uint)id, 1, new EffectKey("APIShared", "player"), id);
        internal bool SameSlot(EffectSubject other) => Domain == other.Domain && Id == other.Id;
        internal bool SameLife(EffectSubject other) => SameSlot(other) && GlobalId == other.GlobalId &&
            Generation == other.Generation && Type.Equals(other.Type);
    }

    /// <summary>Intersection of the supplied filters. Omitted domain includes all domains. Categories are ANDed.</summary>
    public sealed class EffectTarget
    {
        /// <summary>Exact instance, or all matching subjects.</summary>
        public EffectSubject? Individual { get; }
        /// <summary>Optional domain restriction.</summary>
        public EffectDomain? Domain { get; }
        /// <summary>Optional actual owner filter.</summary>
        public int? Owner { get; }
        /// <summary>Optional logical type filter.</summary>
        public EffectKey? Type { get; }
        /// <summary>Required category memberships.</summary>
        public IReadOnlyList<EffectKey> Categories { get; }
        /// <summary>Optional transaction requirements. Missing transaction data never matches.</summary>
        public EffectContext Conditions { get; private set; }

        /// <summary>Returns a copy with the supplied conditions replacing any previous ones.</summary>
        public EffectTarget WithContext(EffectContext conditions)
        {
            var copy = (EffectTarget)MemberwiseClone();
            copy.Conditions = conditions;
            return copy;
        }

        /// <summary>Combine selectors. Category inputs are copied and deduplicated.</summary>
        public EffectTarget(EffectSubject? individual = null, EffectDomain? domain = null,
            int? owner = null, EffectKey? type = null, params EffectKey[] categories)
        {
            if (owner < 0 || (domain.HasValue && !Enum.IsDefined(typeof(EffectDomain), domain.Value)) ||
                (type.HasValue && !type.Value.Valid) || (individual.HasValue && (!individual.Value.Type.Valid ||
                (domain.HasValue && individual.Value.Domain != domain) ||
                (type.HasValue && !individual.Value.Type.Equals(type.Value))))) throw new ArgumentException("Invalid target.");
            Individual = individual; Domain = domain; Owner = owner; Type = type;
            if (categories == null || categories.Any(k => !k.Valid)) throw new ArgumentException("Invalid category.");
            Categories = Array.AsReadOnly(categories.Distinct().OrderBy(k => k).ToArray());
        }
        internal bool Matches(EffectCatalog catalog, EffectSubject subject)
        {
            if (!subject.Type.Valid || (Domain.HasValue && Domain != subject.Domain) ||
                (Owner.HasValue && Owner != subject.Owner) || (Type.HasValue && !Type.Value.Equals(subject.Type)) ||
                (Individual.HasValue && !Individual.Value.SameLife(subject))) return false;
            for (int i = 0; i < Categories.Count; ++i)
                if (!catalog.Contains(Categories[i], subject.Type)) return false;
            return true;
        }
    }

    /// <summary>Build on one setup thread before starting a simulation. Starting a session freezes definitions.</summary>
    public sealed partial class EffectCatalog
    {
        private readonly Dictionary<EffectKey, bool> categories = new Dictionary<EffectKey, bool>();
        private readonly Dictionary<(EffectKey, EffectKey), (int order, EffectKey writer, bool included)> members =
            new Dictionary<(EffectKey, EffectKey), (int, EffectKey, bool)>();
        internal readonly Dictionary<EffectKey, int> Definitions = new Dictionary<EffectKey, int>();
        internal readonly Dictionary<EffectKey, EffectValue> Values = new Dictionary<EffectKey, EffectValue>();
        internal bool Frozen;
        internal Action Changed;
        internal byte[] Manifest()
        {
            using (var stream = new System.IO.MemoryStream())
            using (var w = new System.IO.BinaryWriter(stream))
            {
                w.Write(Definitions.Count);
                foreach (var pair in Definitions.OrderBy(p => p.Key))
                { EffectSession.WriteKey(w, pair.Key); w.Write(pair.Value); }
                w.Write(Values.Count);
                foreach (var pair in Values.OrderBy(p => p.Key))
                {
                    EffectSession.WriteKey(w, pair.Key); w.Write(pair.Value.Version);
                    w.Write(pair.Value.Minimum); w.Write(pair.Value.Maximum);
                }
                w.Write(categories.Count);
                foreach (var pair in categories.OrderBy(p => p.Key))
                { EffectSession.WriteKey(w, pair.Key); w.Write(pair.Value); }
                w.Write(members.Count);
                foreach (var pair in members.OrderBy(p => p.Key.Item1).ThenBy(p => p.Key.Item2))
                {
                    EffectSession.WriteKey(w, pair.Key.Item1); EffectSession.WriteKey(w, pair.Key.Item2);
                    w.Write(pair.Value.included); w.Write(pair.Value.order); EffectSession.WriteKey(w, pair.Value.writer);
                }
                return stream.ToArray();
            }
        }
        /// <summary>Effective maximum HP before projection of the current health fraction.</summary>
        public static readonly EffectKey MaximumHealth = new EffectKey("APIShared", "max-health");
        /// <summary>Outgoing damage factor at attack time.</summary>
        public static readonly EffectKey Outgoing = new EffectKey("APIShared", "damage-out");
        /// <summary>Incoming damage factor at contact.</summary>
        public static readonly EffectKey Incoming = new EffectKey("APIShared", "damage-in");
        /// <summary>Monthly income credited to a player after calendar normalization.</summary>
        public static readonly EffectKey TaxIncome = new EffectKey("APIShared", "tax-income");
        /// <summary>Movement rate. The step period is inversely proportional to the product.</summary>
        public static readonly EffectKey MovementSpeed = new EffectKey("APIShared", "movement-speed");
        /// <summary>Gold for a prospective unit, selected by player and logical unit type.</summary>
        public static readonly EffectKey RecruitmentGold = new EffectKey("APIShared", "recruitment-gold");
        /// <summary>Actual worker batch before productivity, selected by producing building.</summary>
        public static readonly EffectKey Production = new EffectKey("APIShared", "production");
        /// <summary>Rate of active production frames for supported workshops, per mille.</summary>
        public static readonly EffectKey ProductionSpeed = new EffectKey("APIShared", "production-speed");
        private static readonly EffectKey[] DamageKeys = Enum.GetValues(typeof(HitKind)).Cast<HitKind>()
            .SelectMany(kind => new[] { new EffectKey("APIShared", "damage-in/" + kind),
                new EffectKey("APIShared", "damage-out/" + kind) }).ToArray();
        /// <summary>Additional multiplier for a specific contact family. Outgoing requires an identified source.</summary>
        public static EffectKey DamageFor(HitKind kind, bool outgoing)
        {
            if ((uint)kind >= DamageKeys.Length / 2) throw new ArgumentOutOfRangeException(nameof(kind));
            return DamageKeys[(int)kind * 2 + (outgoing ? 1 : 0)];
        }
        internal static bool IsIncoming(EffectKey value) => value.Equals(Incoming) ||
            (Array.IndexOf(DamageKeys, value) & 1) == 0;
        /// <summary>Gold per five goods before native lot arithmetic. Target the payer or seller.
        /// Filter with Good and Trade. Ally valuation is excluded.</summary>
        public static readonly EffectKey MarketPrice = new EffectKey("APIShared", "market-price");

        /// <summary>Multiplier for a building cost, optionally filtered by Material.</summary>
        public static readonly EffectKey ConstructionCost = new EffectKey("APIShared", "construction-cost");
        /// <summary>Multiplier for configured non-gold recruitment costs, optionally filtered by Good.</summary>
        public static readonly EffectKey RecruitmentGoods = new EffectKey("APIShared", "recruitment-goods");

        /// <summary>Stone per reload package for a live catapult or trebuchet.</summary>
        public static readonly EffectKey SiegeAmmoCost = new EffectKey("APIShared", "siege-ammo-cost");
        /// <summary>Shots per package, also the target level for Vanilla group reload.</summary>
        public static readonly EffectKey SiegeAmmoAmount = new EffectKey("APIShared", "siege-ammo-amount");

        /// <summary>Ticks per animation step during supported ranged firing actions. Lower intervals are faster.</summary>
        public static readonly EffectKey RangedAttackFrameInterval = new EffectKey("APIShared", "ranged-attack-frame-interval");

        /// <summary>Multiplier for step intervals across all timed phases of a supported ranged attack.</summary>
        public static readonly EffectKey RangedAttackCycleInterval = new EffectKey("APIShared", "ranged-attack-cycle-interval");
        /// <summary>Multiplier for preparation and reload steps of a supported ranged attack.</summary>
        public static readonly EffectKey RangedReloadFrameInterval = new EffectKey("APIShared", "ranged-reload-frame-interval");
        /// <summary>Multiplier for aiming steps of a supported ranged attack.</summary>
        public static readonly EffectKey RangedAimFrameInterval = new EffectKey("APIShared", "ranged-aim-frame-interval");

        /// <summary>Ordinary melee damage calls per 1000 eligible simulation ticks at continuous contact.</summary>
        public static readonly EffectKey MeleeAttackRate = new EffectKey("APIShared", "melee-attack-rate");

        /// <summary>Observer range for detecting hidden enemies, in per mille of the native thresholds.</summary>
        public static readonly EffectKey DetectionRange = new EffectKey("APIShared", "detection-range");

        /// <summary>Retained share of eligible ground fire spread attempts for the recorded source player, in per mille.</summary>
        public static readonly EffectKey FireSpread = new EffectKey("APIShared", "fire-spread");
        /// <summary>Active cloud lifetime threshold by recorded source player, before fading.</summary>
        public static readonly EffectKey DiseaseDuration = new EffectKey("APIShared", "disease-duration");
        /// <summary>Building cooldown ticks assigned by a successful water throw.</summary>
        public static readonly EffectKey FireProtection = new EffectKey("APIShared", "fire-protection");

        /// <summary>Scale positive run bonuses during movement. Does not initiate running.</summary>
        public static readonly EffectKey RunSpeedBonus = new EffectKey("APIShared", "run-speed-bonus");

        /// <summary>Multiplier in per mille for the native non-deviation window on eligible shots.</summary>
        public static readonly EffectKey RangedAccuracy = new EffectKey("APIShared", "ranged-accuracy");

        /// <summary>Remaining ground aim deviation in per mille. Zero removes this stage, maximum 1000.</summary>
        public static readonly EffectKey GroundAimScatter = new EffectKey("APIShared", "ground-aim-scatter");

        internal static bool IsAim(EffectKey value) => value.Equals(RangedAccuracy) || value.Equals(GroundAimScatter);
        internal static bool IsRangedPhase(EffectKey value) => value.Equals(RangedAttackFrameInterval) ||
            value.Equals(RangedReloadFrameInterval) || value.Equals(RangedAimFrameInterval);
        internal static bool IsRangedTiming(EffectKey value) => value.Equals(RangedAttackCycleInterval) || IsRangedPhase(value);
        internal static bool ContributesTo(EffectKey contribution, EffectKey value) =>
            contribution.Equals(value) || (contribution.Equals(RangedAttackCycleInterval) && IsRangedPhase(value));

        internal static bool IsPositiveUnitValue(EffectKey value) =>
            value.Equals(MaximumShieldHealth) || IsRangedTiming(value) || value.Equals(MeleeAttackRate) || value.Equals(DetectionRange);
        internal static bool IsUnitOnly(EffectKey value) => value.Equals(RunSpeedBonus) || IsAim(value) || IsAmmo(value) || IsHealing(value) || IsPositiveUnitValue(value);

        /// <summary>Maximum shield HP of a Bedouin demolisher. Independent of body HP.</summary>
        public static readonly EffectKey MaximumShieldHealth = new EffectKey("APIShared", "max-shield-health");

        /// <summary>Multiplier for health restored by a Bedouin healer. Target the healer.</summary>
        public static readonly EffectKey HealingGiven = new EffectKey("APIShared", "healing-given");
        /// <summary>Multiplier for health restored to a unit by a Bedouin healer. Target the patient.</summary>
        public static readonly EffectKey HealingReceived = new EffectKey("APIShared", "healing-received");

        internal static bool IsHealing(EffectKey value) => value.Equals(HealingGiven) || value.Equals(HealingReceived);
        internal static bool IsAmmo(EffectKey value) => value.Equals(SiegeAmmoCost) || value.Equals(SiegeAmmoAmount);
        internal static bool Supports(EffectKey value, EffectContext conditions)
        {
            if (conditions == null) return true;
            if (IsUnitOnly(value) || value.Equals(DiseaseDuration) || value.Equals(FireSpread) || value.Equals(FireProtection) || value.Equals(ProductionSpeed)) return false;
            if (value.Equals(ConstructionCost)) return conditions.Only(EffectAxis.Material);
            if (value.Equals(RecruitmentGoods)) return conditions.Only(EffectAxis.Good);
            if (value.Equals(MarketPrice)) return conditions.IsMarketFilter();
            if (IsIncoming(value) || value.Equals(DamageFor(HitKind.Trap, true)))
                return conditions.Only(EffectAxis.Opponent);
            if (value.Equals(Production)) return conditions.Only(EffectAxis.Output);
            if (value.Equals(RecruitmentGold)) return conditions.Only(EffectAxis.RecruitmentSite);
            return !value.Equals(MaximumHealth) && !value.Equals(MovementSpeed) && !value.Equals(TaxIncome) &&
                !value.Equals(Outgoing) && !IsDamageKey(value);
        }
        internal static bool IsDamageKey(EffectKey key) => Array.IndexOf(DamageKeys, key) >= 0;
        /// <summary>Creates a separate registry with the three built-in values.</summary>
        public EffectCatalog()
        {
            TryRegisterValue(MaximumHealth, 1, 1, int.MaxValue);
            TryRegisterValue(Outgoing, 1, 0, int.MaxValue);
            TryRegisterValue(Incoming, 1, 0, int.MaxValue);
        }
        /// <summary>The provider owns the application point. Exact ratios are also available for fractional outputs.</summary>
        public bool TryRegisterValue(EffectKey value, int version, int minimum, int maximum)
        {
            if (Frozen || !value.Valid || version <= 0 || minimum > maximum || Values.ContainsKey(value)) return false;
            Values.Add(value, new EffectValue(version, minimum, maximum));
            try { Changed?.Invoke(); } catch { Values.Remove(value); throw; }
            return true;
        }
        /// <summary>Registers a definition once before freeze. Lower order runs first.</summary>
        public bool TryRegisterEffect(EffectKey definition, int order = 0)
        {
            if (Frozen || !definition.Valid || Definitions.ContainsKey(definition)) return false;
            Definitions.Add(definition, order);
            try { Changed?.Invoke(); } catch { Definitions.Remove(definition); throw; }
            return true;
        }
        /// <summary>Registers a unique category. Shared categories accept assignments from other providers.</summary>
        public bool TryRegisterCategory(EffectKey key, bool shared)
        {
            if (Frozen || !key.Valid || categories.ContainsKey(key)) return false;
            categories.Add(key, shared);
            try { Changed?.Invoke(); } catch { categories.Remove(key); throw; }
            return true;
        }
        /// <summary>Last by order then writer GUID and registration ID wins, independent of call order.</summary>
        public bool TryAssign(EffectKey writer, EffectKey category, EffectKey type, bool included, int order = 0)
        {
            if (Frozen || !writer.Valid || !type.Valid || !categories.TryGetValue(category, out bool shared) ||
                (!shared && writer.Owner != category.Owner)) return false;
            var pair = (category, type);
            bool exists = members.TryGetValue(pair, out var prior);
            if (exists)
            {
                if (order == prior.order && writer.Equals(prior.writer)) return prior.included == included;
                if (order < prior.order || (order == prior.order && writer.CompareTo(prior.writer) < 0)) return true;
            }
            members[pair] = (order, writer, included);
            try { Changed?.Invoke(); }
            catch
            {
                if (exists) members[pair] = prior;
                else members.Remove(pair);
                throw;
            }
            return true;
        }
        /// <summary>Returns the winning membership for a logical type.</summary>
        public bool Contains(EffectKey category, EffectKey type) =>
            members.TryGetValue((category, type), out var member) && member.included;
        internal bool Known(EffectTarget target) => target.Categories.All(categories.ContainsKey) &&
            (target.Conditions == null || target.Conditions.Known(categories));
        /// <summary>Creates isolated state. Consumers sharing a simulation must share the same session.</summary>
        public EffectSession Start() { Frozen = true; return new EffectSession(this); }
    }

    internal sealed class EffectValue
    {
        internal readonly int Version, Minimum, Maximum;
        internal EffectValue(int version, int min, int max) { Version = version; Minimum = min; Maximum = max; }
    }
}
