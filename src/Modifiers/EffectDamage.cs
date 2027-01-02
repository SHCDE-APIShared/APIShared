using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace APIShared.Modifiers
{
    /// <summary>Adapter-supplied damage family. Distinct from the projectile's own type.</summary>
    public enum HitKind
    {
        /// <summary>Direct close combat.</summary>
        Melee,
        /// <summary>Projectile contact.</summary>
        Projectile,
        /// <summary>Fire pulse.</summary>
        Fire,
        /// <summary>Disease pulse.</summary>
        Disease,
        /// <summary>Trap activation.</summary>
        Trap,
        /// <summary>Extreme power.</summary>
        Extreme,
        /// <summary>Structure splash.</summary>
        BuildingArea,
        /// <summary>Direct structure contact.</summary>
        BuildingDirect,
        /// <summary>Secondary damage to occupants.</summary>
        Collapse,
    }

    /// <summary>Immutable offensive state captured before flight. Reusable across all victims of a shot.</summary>
    public sealed class AttackSnapshot
    {
        /// <summary>Original attacker if known.</summary>
        public EffectSubject? Source { get; }
        /// <summary>Damage family supplied by the adapter.</summary>
        public HitKind Kind { get; }
        /// <summary>Projectile type if present.</summary>
        public int? ProjectileType { get; }
        internal readonly BigInteger Numerator, Denominator;
        internal AttackSnapshot(EffectSubject? source, HitKind kind, int? projectile, BigInteger n, BigInteger d)
        { Source = source; Kind = kind; ProjectileType = projectile; Numerator = n; Denominator = d; }
    }

    /// <summary>One rule per hit. Fractions use the effective maximum, e.g. 0.2 means 20 percent.
    /// Rescue leaves one HP and only applies after limits to confirmed lethal body damage.</summary>
    public sealed class HitRule
    {
        /// <summary>Unique rule identifier for this contact.</summary>
        public EffectKey Key { get; }
        /// <summary>Lower values take precedence.</summary>
        public int Order { get; }
        /// <summary>Nonnegative multiplier.</summary>
        public decimal Factor { get; }
        /// <summary>Optional floor relative to maximum HP.</summary>
        public decimal? Minimum { get; }
        /// <summary>Optional cap relative to maximum HP.</summary>
        public decimal? Maximum { get; }
        /// <summary>Block damage regardless of limits.</summary>
        public bool Prevent { get; }
        /// <summary>Offer a final survival intervention.</summary>
        public bool Rescue { get; }
        /// <summary>Declare one deterministic contribution. Invalid fractions or an inverted range throw.</summary>
        public HitRule(EffectKey key, int order = 0, decimal factor = 1, decimal? minimum = null,
            decimal? maximum = null, bool prevent = false, bool rescue = false)
        {
            if (!key.Valid || factor < 0 || minimum < 0 || maximum < 0 || minimum > maximum)
                throw new ArgumentException("Invalid hit rule.");
            Key = key; Order = order; Factor = factor; Minimum = minimum; Maximum = maximum; Prevent = prevent; Rescue = rescue;
        }
    }

    /// <summary>Only delivered after resolution. The skipped rule remains registered for later hits.</summary>
    public readonly struct ModifierConflict
    {
        /// <summary>Rule whose limits could not apply.</summary>
        public HitRule Skipped { get; }
        /// <summary>Earlier winning rule or null for a self-conflict after rounding.</summary>
        public HitRule Accepted { get; }
        /// <summary>Accepted lower bound at conflict time.</summary>
        public int Minimum { get; }
        /// <summary>Accepted upper bound at conflict time.</summary>
        public int Maximum { get; }
        internal ModifierConflict(HitRule skipped, HitRule accepted, int min, int max)
        { Skipped = skipped; Accepted = accepted; Minimum = min; Maximum = max; }
    }

    /// <summary>Decision for one hit, separate from actual loss. Confirm exactly once against the same target.</summary>
    public sealed class HitDecision
    {
        /// <summary>Actual recipient at contact.</summary>
        public EffectSubject Target { get; }
        /// <summary>Captured offensive inputs.</summary>
        public AttackSnapshot Attack { get; }
        /// <summary>Resolved native baseline.</summary>
        public int Original { get; }
        /// <summary>Body HP immediately before the hit.</summary>
        public int CurrentHealth { get; }
        /// <summary>Effective body capacity.</summary>
        public int MaximumHealth { get; }
        /// <summary>Rounded result before limit and rescue rules.</summary>
        public int BeforeLimits { get; }
        /// <summary>Requested loss after all rules.</summary>
        public int Damage { get; }
        /// <summary>Whether damage was explicitly blocked or multiplied to zero.</summary>
        public bool Prevented { get; }
        /// <summary>Winning intervention, pending confirmation.</summary>
        public HitRule Rescue { get; }
        /// <summary>Observed body loss after completion, otherwise unknown.</summary>
        public int? HealthLost { get; private set; }
        /// <summary>Reported shield loss after completion, otherwise unknown.</summary>
        public int? ShieldLost { get; private set; }
        private bool completed;
        internal HitDecision(AttackSnapshot attack, EffectSubject target, int original, int hp, int max,
            int beforeLimits, int damage, bool prevented, HitRule rescue)
        {
            Attack = attack; Target = target; Original = original; CurrentHealth = hp; MaximumHealth = max;
            BeforeLimits = beforeLimits; Damage = damage; Prevented = prevented; Rescue = rescue;
        }
        /// <summary>Returns the single authorized debit, if any. Pass false when the adapter cannot
        /// prove attribution, including on cancellation. Shield-only hits never authorize a debit.</summary>
        public bool TryComplete(EffectSubject actual, int remaining, int shieldLost, bool applied, out EffectKey? debit)
        {
            debit = null;
            if (completed || !Target.SameLife(actual) || remaining < 0 || remaining > MaximumHealth || shieldLost < 0) return false;
            completed = true;
            HealthLost = Math.Max(0, CurrentHealth - remaining);
            ShieldLost = shieldLost;
            if (Rescue != null && applied && !Prevented && shieldLost == 0 && remaining == 1 && HealthLost == Damage)
                debit = Rescue.Key;
            return true;
        }
    }

    public sealed partial class EffectSession
    {
        /// <summary>Simulation thread. Changes made by observers can affect only subsequent calculations.</summary>
        public event Action<HitDecision, ModifierConflict> ModifierConflictDetected;

        // A slot can only retain its latest generation. The immutable contribution array
        // changes on every mutation and restore, invalidating both sides together.
        private EffectInstance[] cachedInstances;
        private readonly Dictionary<(EffectDomain, int, bool, HitKind), (EffectSubject subject, EffectKey opponent, BigInteger n, BigInteger d)> ratios =
            new Dictionary<(EffectDomain, int, bool, HitKind), (EffectSubject, EffectKey, BigInteger, BigInteger)>();
        private bool contextualDefense;
        private void CombatRatio(EffectSubject subject, bool outgoing, HitKind kind, out BigInteger n, out BigInteger d,
            EffectSubject? attacker = null)
        {
            if (cachedInstances != Instances)
            {
                ratios.Clear();
                cachedInstances = Instances;
                contextualDefense = false;
                foreach (var e in Instances)
                    if (!e.Suspended && e.Target.Conditions != null && EffectCatalog.IsIncoming(e.Value))
                    { contextualDefense = true; break; }
            }
            if (Instances.Length == 0) { n = d = BigInteger.One; return; }
            var key = (subject.Domain, subject.Id, outgoing, kind);
            var opponent = contextualDefense && attacker.HasValue ? attacker.Value.Type : default;
            if (ratios.TryGetValue(key, out var cached) && cached.subject.SameLife(subject) && cached.subject.Owner == subject.Owner && cached.opponent.Equals(opponent))
            {
                n = cached.n; d = cached.d;
                return;
            }
            var value = outgoing ? EffectCatalog.Outgoing : EffectCatalog.Incoming;
            var context = opponent.Valid ? new EffectContext(EffectAxis.Opponent, opponent) : null;
            ValueModifierPlan.Create(Factors(subject, value, context)).GetExactRatio(1, out n, out d);
            if ((uint)kind <= (uint)HitKind.Collapse)
            {
                var family = EffectCatalog.DamageFor(kind, outgoing);
                if (Catalog.Values.ContainsKey(family) && Applies(subject, family, context))
                {
                    GetRatio(subject, family, 1, context, out var fn, out var fd);
                    n *= fn; d *= fd;
                }
            }
            ratios[key] = (subject, opponent, n, d);
        }

        /// <summary>Freeze attack-side factors at launch or at contact for a nonprojectile attack.</summary>
        public AttackSnapshot CaptureAttack(EffectSubject? source, HitKind kind, int? projectileType = null,
            decimal factor = 1)
        {
            BigInteger n = 1, d = 1;
            if (source.HasValue) CombatRatio(source.Value, true, kind, out n, out d);
            if (factor != 1)
            {
                ValueModifierPlan.Create(new[] { ValueModifierContribution.Factor(factor) }).GetExactRatio(1, out var fn, out var fd);
                n *= fn; d *= fd;
            }
            return new AttackSnapshot(source, kind, projectileType, n, d);
        }
        private static int Limit(decimal ratio, int maximum, bool lower)
        {
            if (ratio >= (decimal)int.MaxValue / maximum) return int.MaxValue;
            decimal raw = ratio * maximum;
            return (int)(lower ? decimal.Ceiling(raw) : decimal.Floor(raw));
        }
        /// <summary>Evaluate one eligible contact after native preprocessing. Do not pass an unresolved
        /// matrix sentinel. Outgoing trap filters on the victim are evaluated here.
        /// Rules are sampled by the adapter, with no side effects until completion.</summary>
        public HitDecision ResolveHit(AttackSnapshot attack, EffectSubject target, int baseline, int current, int maximum,
            IEnumerable<HitRule> rules = null, bool bodyDamage = true) =>
            ResolveContactHit(attack, target, baseline, current, maximum, rules, bodyDamage, int.MaxValue);

        internal HitDecision ResolveContactHit(AttackSnapshot attack, EffectSubject target, int baseline, int current, int maximum,
            IEnumerable<HitRule> rules, bool bodyDamage, int forcedDeathAbove)
        {
            if (attack == null || !target.Type.Valid || baseline < 0 || current < 1 || current > maximum)
                throw new ArgumentException("Invalid hit.");
            var ordered = rules == null ? Array.Empty<HitRule>() : rules.OrderBy(x => x.Order).ThenBy(x => x.Key).ToArray();
            if (ordered.Length > 1 && ordered.Select(x => x.Key).Distinct().Count() != ordered.Length)
                throw new ArgumentException("Duplicate hit rule.");
            CombatRatio(target, false, attack.Kind, out var n, out var d, attack.Source);
            // CaptureAttack already includes every unconditional attack factor.
            // Only a trap has an outgoing filter evaluated against the contact victim.
            // Never cache these factors under the source alone or apply them to flights.
            if (attack.Kind == HitKind.Trap && attack.Source is EffectSubject pit &&
                pit.Domain == EffectDomain.Building && target.Domain == EffectDomain.Unit)
            {
                var trap = EffectCatalog.DamageFor(HitKind.Trap, true);
                var victim = new EffectContext(EffectAxis.Opponent, target.Type);
                ValueModifierPlan.Create(Factors(pit, trap, victim, conditionalOnly: true))
                    .GetExactRatio(1, out var tn, out var td);
                n *= tn; d *= td;
            }
            if (ordered.Length != 0)
            {
                var factors = ordered.Select(x => ValueModifierContribution.Factor(x.Factor));
                ValueModifierPlan.Create(factors).GetExactRatio(1, out var fn, out var fd);
                n *= fn; d *= fd;
            }
            n *= attack.Numerator * baseline; d *= attack.Denominator;
            int rounded = (int)BigInteger.Min(int.MaxValue, (2 * n + d) / (2 * d));
            bool prevented = n.IsZero || (ordered.Length != 0 && ordered.Any(x => x.Prevent));
            int lower = 0, upper = int.MaxValue;
            HitRule minRule = null, maxRule = null, rescue = null;
            List<ModifierConflict> conflicts = null;
            if (!prevented) foreach (var rule in ordered)
            {
                int lo = rule.Minimum.HasValue ? Limit(rule.Minimum.Value, maximum, true) : 0;
                int hi = rule.Maximum.HasValue ? Limit(rule.Maximum.Value, maximum, false) : int.MaxValue;
                if (lo > upper || hi < lower || lo > hi)
                {
                    if (conflicts == null) conflicts = new List<ModifierConflict>();
                    conflicts.Add(new ModifierConflict(rule, lo > upper ? maxRule : hi < lower ? minRule : null, lower, upper));
                    continue;
                }
                if (lo > lower) { lower = lo; minRule = rule; }
                if (hi < upper) { upper = hi; maxRule = rule; }
            }
            int damage = prevented ? 0 : Math.Max(lower, Math.Min(upper, rounded));
            if (bodyDamage && (damage >= current || damage > forcedDeathAbove))
                foreach (var rule in ordered)
                    if (rule.Rescue) { rescue = rule; damage = current - 1; break; }
            var result = new HitDecision(attack, target, baseline, current, maximum, rounded, damage, prevented, rescue);
            var observers = ModifierConflictDetected;
            if (observers != null && conflicts != null)
                foreach (var conflict in conflicts)
                    foreach (Action<HitDecision, ModifierConflict> observer in observers.GetInvocationList())
                        try { observer(result, conflict); } catch (Exception ex) { Report(ex); }
            return result;
        }
    }
}
