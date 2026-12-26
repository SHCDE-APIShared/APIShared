using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace APIShared.Modifiers
{
    /// <summary>One read of the value before temporary effects and optional measured data.
    /// Never feed the already modified result back into Permanent.</summary>
    public readonly struct EffectBasis
    {
        /// <summary>Initial input if available, before permanent rules.</summary>
        public int? Original { get; }
        /// <summary>Resolved permanent input to temporary multiplication.</summary>
        public int Permanent { get; }
        /// <summary>Last observed game value, possibly awaiting the next simulation tick.</summary>
        public int? Observed { get; }
        /// <summary>Supply only known values. Null denotes unavailable evidence.</summary>
        public EffectBasis(int permanent, int? original = null, int? observed = null)
        { Permanent = permanent; Original = original; Observed = observed; }
    }

    /// <summary>Detached scalar explanation at a single simulation instant. No provider state is exposed.</summary>
    public sealed class EffectBreakdown
    {
        /// <summary>Inspected subject.</summary>
        public EffectSubject Subject { get; }
        /// <summary>Value key.</summary>
        public EffectKey Value { get; }
        /// <summary>Concrete transaction facts, if any.</summary>
        public EffectContext Context { get; }
        /// <summary>Inputs and optional observed result.</summary>
        public EffectBasis Basis { get; }
        /// <summary>Active contributions in deterministic application order.</summary>
        public IReadOnlyList<EffectInstance> Contributions { get; }
        /// <summary>Numerator of the exact combined multiplier.</summary>
        public BigInteger Numerator { get; }
        /// <summary>Positive denominator of the exact combined multiplier.</summary>
        public BigInteger Denominator { get; }
        /// <summary>Rounded scalar within schema bounds. Native projection may differ.</summary>
        public int Calculated { get; }

        internal EffectBreakdown(EffectSubject subject, EffectKey value, EffectContext context,
            EffectBasis basis, EffectValue schema, EffectInstance[] matches)
        {
            Subject = subject; Value = value; Context = context; Basis = basis;
            Contributions = Array.AsReadOnly(matches);
            var plan = ValueModifierPlan.Create(matches.Select(e => ValueModifierContribution.Factor(e.Factor)));
            plan.GetExactRatio(1, out var n, out var d);
            Numerator = n; Denominator = d;
            Calculated = (int)plan.Calculate(basis.Permanent, schema.Minimum, schema.Maximum);
        }
    }

    public sealed partial class EffectCatalog
    {
        internal readonly Dictionary<EffectKey, Func<EffectSubject, EffectContext, EffectBasis?>> Readers =
            new Dictionary<EffectKey, Func<EffectSubject, EffectContext, EffectBasis?>>();

        /// <summary>Value owner registers one optional, side-effect-free inspection reader before
        /// freeze. Called synchronously on the simulation thread. Return null if primary data
        /// is unavailable. Readers are diagnostic only and never run when applying effects.</summary>
        public bool TryRegisterReader(EffectKey value, Func<EffectSubject, EffectContext, EffectBasis?> read)
        {
            if (Frozen || !Values.ContainsKey(value) || read == null || Readers.ContainsKey(value)) return false;
            Readers.Add(value, read);
            return true;
        }
    }

    public sealed partial class EffectSession
    {
        private bool reading;

        // Native preview fields are signed shorts. A large purchase contains five lots.
        // A sale divides first, then multiplies by up to 200 goods.
        private static readonly EffectValue BuyLot = new EffectValue(1, 0, short.MaxValue / 5);
        private static readonly EffectValue SellLot = new EffectValue(1, 0, short.MaxValue / 200 * 5 + 4);

        private EffectValue Bounds(EffectKey value, EffectContext context, bool matched)
        {
            var schema = Catalog.Values[value];
            if (matched && value.Equals(EffectCatalog.MarketPrice) && context != null &&
                context.TryGet(EffectAxis.Trade, out var direction, out _))
                return direction.Equals(EffectContext.Sell) ? SellLot : BuyLot;
            return schema;
        }

        /// <summary>Simulation thread. False if stale, recursive, unsupported or unavailable.
        /// Reader errors are forwarded to ObserverFailed. No baseline is guessed.</summary>
        public bool TryInspect(EffectSubject subject, EffectKey value, out EffectBreakdown result, EffectContext context = null)
        {
            result = null;
            if (Retired || reading || !subject.Type.Valid || !Catalog.Readers.TryGetValue(value, out var read) ||
                (IsCurrent != null && !IsCurrent(subject))) return false;
            context?.ValidateActual();
            reading = true;
            try
            {
                var basis = read(subject, context);
                if (!basis.HasValue) return false;
                result = Explain(subject, value, basis.Value, context);
                return true;
            }
            catch (Exception error) { Report(error); return false; }
            finally { reading = false; }
        }

        /// <summary>Explain one scalar using a known permanent input, for example at tax
        /// collection. Does not spend credits, execute hit rules or change the game.</summary>
        public EffectBreakdown Explain(EffectSubject subject, EffectKey value, EffectBasis basis, EffectContext context = null)
        {
            if (!subject.Type.Valid) throw new ArgumentException("Expected a subject.");
            context?.ValidateActual();
            var matches = Instances.Where(e => EffectCatalog.ContributesTo(e.Value, value) && e.Matches(Catalog, subject, context)).ToArray();
            return new EffectBreakdown(subject, value, context, basis, Bounds(value, context, matches.Length != 0), matches);
        }

        /// <summary>Only contributions whose required coordinates are supplied and match.</summary>
        public EffectInstance[] GetActive(EffectSubject subject, EffectContext context)
        {
            context?.ValidateActual();
            return Instances.Where(e => e.Matches(Catalog, subject, context)).ToArray();
        }

        /// <summary>Compose one transaction using concrete keys. Omitted coordinates do not match restrictions.</summary>
        public int Evaluate(EffectSubject subject, EffectKey value, int baseline, EffectContext context)
        {
            context?.ValidateActual();
            var schema = Bounds(value, context, value.Equals(EffectCatalog.MarketPrice) && Applies(subject, value, context));
            return (int)ValueModifierCalculator.Calculate(baseline, Factors(subject, value, context), schema.Minimum, schema.Maximum);
        }

        /// <summary>Unrounded output of a transaction with concrete coordinates.</summary>
        public void GetRatio(EffectSubject subject, EffectKey value, int baseline, EffectContext context,
            out BigInteger numerator, out BigInteger denominator)
        {
            context?.ValidateActual();
            if (!Catalog.Values.ContainsKey(value)) throw new ArgumentException("Unknown value.");
            ValueModifierPlan.Create(Factors(subject, value, context)).GetExactRatio(baseline, out numerator, out denominator);
        }
    }
}
