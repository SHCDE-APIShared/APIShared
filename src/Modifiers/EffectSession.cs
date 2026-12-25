using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace APIShared.Modifiers
{
    /// <summary>Reason reported after a change. Removed entries no longer participate when observers run.</summary>
    public enum EffectChange
    {
        /// <summary>New contribution.</summary>
        Applied,
        /// <summary>Replacement contribution.</summary>
        Updated,
        /// <summary>Explicit removal.</summary>
        Removed,
        /// <summary>Target changed logical type.</summary>
        TypeChanged,
        /// <summary>Ownership condition expired.</summary>
        OwnerChanged,
        /// <summary>Object removed or replaced.</summary>
        Retired,
        /// <summary>Inactive pending provider confirmation.</summary>
        Suspended,
        /// <summary>Provider confirmed restoration.</summary>
        Restored,
    }

    /// <summary>Immutable instance. State is private to the supplying mod through the owning handle.</summary>
    public sealed class EffectInstance
    {
        /// <summary>Registration owning this instance.</summary>
        public EffectKey Definition { get; }
        /// <summary>Unique within the definition.</summary>
        public string Instance { get; }
        /// <summary>Immutable selection.</summary>
        public EffectTarget Target { get; }
        /// <summary>Optional source binding.</summary>
        public EffectSubject? Source { get; }
        /// <summary>Lifetime conditions.</summary>
        public EffectBinding Binding { get; }
        /// <summary>Affected scalar.</summary>
        public EffectKey Value { get; }
        /// <summary>Nonnegative multiplier.</summary>
        public decimal Factor { get; }
        /// <summary>Effective order after instance override.</summary>
        public int Order { get; }
        /// <summary>True while kept without contributing.</summary>
        public bool Suspended { get; }
        /// <summary>Accumulated absent simulation ticks at restore, or minus one if unknown.</summary>
        public long InactiveTicks { get; }
        internal readonly byte[] Data;
        internal readonly int Version;
        internal EffectInstance(EffectKey definition, string instance, EffectKey value, int version,
            EffectTarget target, decimal factor, int order, EffectSubject? source, EffectBinding binding,
            byte[] data, bool suspended = false, long elapsed = 0)
        {
            Definition = definition; Instance = EffectKey.Check(instance); Value = value; Version = version;
            Target = target; Factor = factor; Order = order; Source = source; Binding = binding;
            Data = data; Suspended = suspended; InactiveTicks = elapsed;
        }
        internal bool Matches(EffectCatalog catalog, EffectSubject subject) =>
            !Suspended && Target.Matches(catalog, subject) &&
            ((Binding & EffectBinding.SameOwner) == 0 || Source.Value.Owner == subject.Owner);
    }

    /// <summary>Write access to one registered definition. Calls must be serialized on the simulation thread.</summary>
    public sealed class EffectHandle
    {
        private readonly EffectSession session;
        private readonly EffectKey key;
        internal EffectHandle(EffectSession session, EffectKey key) { this.session = session; this.key = key; }

        /// <summary>Installs once. Caller owns duration. An explicit order replaces this definition's default.</summary>
        public bool TryApply(string id, EffectKey value, EffectTarget target, decimal factor, int? order = null,
            EffectSubject? source = null, EffectBinding binding = EffectBinding.None, byte[] state = null)
        {
            if (!EffectKey.IsIdentifier(id) ||
                !session.Catalog.Values.TryGetValue(value, out var schema) || target == null || !session.Catalog.Known(target) ||
                !EffectSession.Valid(value, target, factor, source, binding, state) || session.Find(key, id) != null) return false;
            return session.Change(null, new EffectInstance(key, id, value, schema.Version, target, factor,
                order ?? session.Catalog.Definitions[key], source, binding, Copy(state)), EffectChange.Applied);
        }
        private static byte[] Copy(byte[] data) => data == null ? Array.Empty<byte>() : (byte[])data.Clone();
        /// <summary>Updates only a live instance. Omitted state and priority are preserved.</summary>
        public bool TryUpdate(string id, decimal factor, int? order = null, byte[] state = null)
        {
            var e = session.Find(key, id);
            if (e == null || e.Suspended || !EffectSession.Valid(e.Value, e.Target, factor, e.Source, e.Binding, state)) return false;
            return session.Change(e, new EffectInstance(key, id, e.Value, e.Version, e.Target, factor, order ?? e.Order,
                e.Source, e.Binding, state == null ? e.Data : Copy(state)), EffectChange.Updated);
        }
        /// <summary>Remove one instance. A repeated request returns false.</summary>
        public bool TryRemove(string id)
        {
            var e = session.Find(key, id);
            return e != null && session.Change(e, null, EffectChange.Removed);
        }
        /// <summary>Copy of opaque provider state, or null if absent.</summary>
        public byte[] GetState(string id)
        {
            var e = session.Find(key, id);
            return e == null ? null : Copy(e.Data);
        }
        /// <summary>All retained instances awaiting this definition.</summary>
        public EffectInstance[] GetSuspended() => session.Instances.Where(e => e.Suspended && key.Equals(e.Definition)).ToArray();
        /// <summary>Confirm once after checking conditions and time. A stale snapshot cannot reactivate a replacement.</summary>
        public bool TryResume(EffectInstance e, byte[] state = null)
        {
            if (e == null || !e.Suspended || !key.Equals(e.Definition) || session.Find(key, e.Instance) != e ||
                !session.Compatible(e) || state?.Length > EffectSession.MaximumState) return false;
            return session.Change(e, new EffectInstance(key, e.Instance, e.Value, e.Version, e.Target, e.Factor, e.Order,
                e.Source, e.Binding, state == null ? e.Data : Copy(state)), EffectChange.Restored);
        }
    }

    /// <summary>Per-mission deterministic modifier store. Use only from the simulation thread.
    /// Event handlers receive immutable snapshots after publication. Observers cannot veto a change.</summary>
    public sealed partial class EffectSession
    {
        internal readonly EffectCatalog Catalog;
        internal const int MaximumState = 1024 * 1024;
        internal EffectInstance[] Instances = Array.Empty<EffectInstance>();
        private bool notifying;
        internal Action<EffectInstance> Dirty;
        internal Func<EffectSubject, bool> IsCurrent;
        internal bool Managed;
        internal bool Retired;
        internal EffectSession(EffectCatalog catalog) { Catalog = catalog; }
        /// <summary>Raised after a successful change. Nested writes are refused.</summary>
        public event Action<EffectChange, EffectInstance> Changed;
        /// <summary>Confirmed change of a tracked lifetime, logical type or actual owner after invalidation.
        /// A null replacement indicates removal. Call GameEffects.Refresh for external ownership writes.</summary>
        public event Action<EffectSubject, EffectSubject?> SubjectChanged;
        /// <summary>Replayable notification of a suspended instance with an available provider.</summary>
        public event Action<EffectInstance> SuspendedRestored;
        /// <summary>Isolated observer failure on the simulation thread.</summary>
        public event Action<Exception> ObserverFailed;
        /// <summary>Returns a handle scoped to a registered definition. Unknown keys throw.</summary>
        public EffectHandle For(EffectKey definition)
        {
            if (!Catalog.Definitions.ContainsKey(definition)) throw new ArgumentException("Unregistered definition.");
            return new EffectHandle(this, definition);
        }
        internal static bool Valid(EffectKey value, EffectTarget target, decimal factor, EffectSubject? source,
            EffectBinding binding, byte[] data) =>
            target != null && (!value.Equals(EffectCatalog.RecruitmentGold) || !target.Individual.HasValue) && factor >= 0 && (!value.Equals(EffectCatalog.MaximumHealth) || factor > 0) &&
            !(data?.Length > MaximumState) && ((int)binding & ~15) == 0 &&
            ((binding & EffectBinding.TargetOwner) == 0 || target.Individual.HasValue) &&
            ((binding & ~EffectBinding.TargetOwner) == 0 || source.HasValue) &&
            (!source.HasValue || source.Value.Type.Valid);
        internal bool Compatible(EffectInstance e) => Catalog.Definitions.ContainsKey(e.Definition) &&
            Catalog.Values.TryGetValue(e.Value, out var schema) && schema.Version == e.Version && Catalog.Known(e.Target);
        internal EffectInstance Find(EffectKey definition, string id)
        {
            foreach (var e in Instances) if (e.Definition.Equals(definition) && e.Instance == id) return e;
            return null;
        }
        internal static int Compare(EffectInstance a, EffectInstance b)
        {
            int c = a.Order.CompareTo(b.Order);
            if (c == 0) c = a.Definition.CompareTo(b.Definition);
            return c != 0 ? c : string.CompareOrdinal(a.Instance, b.Instance);
        }
        internal bool Change(EffectInstance before, EffectInstance after, EffectChange reason)
        {
            if (notifying || Retired) return false;
            if (after != null && IsCurrent != null &&
                ((after.Target.Individual is EffectSubject target && !IsCurrent(target)) ||
                 (after.Source is EffectSubject source && (after.Binding & ~EffectBinding.TargetOwner) != 0 && !IsCurrent(source))))
                return false;
            var next = new List<EffectInstance>(Instances);
            if (before != null && !next.Remove(before)) return false;
            if (after != null) next.Add(after);
            next.Sort(Compare);
            Instances = next.ToArray();
            Dirty?.Invoke(after ?? before);
            Notify(reason, after ?? before);
            return true;
        }
        private void Notify(EffectChange reason, EffectInstance e)
        {
            var handlers = Changed;
            if (handlers == null) return;
            notifying = true;
            try
            {
                foreach (Action<EffectChange, EffectInstance> h in handlers.GetInvocationList())
                    try { h(reason, e); } catch (Exception ex) { Report(ex); }
            }
            finally { notifying = false; }
        }
        internal void Report(Exception ex) { try { ObserverFailed?.Invoke(ex); } catch { } }
        /// <summary>Reconcile a verified transition before evaluation. Pass null for death or removal.</summary>
        public void Transition(EffectSubject previous, EffectSubject? current)
        {
            if (Retired || notifying) throw new InvalidOperationException("Nested transition.");
            if (current.HasValue && !previous.SameSlot(current.Value)) throw new ArgumentException("Slot mismatch.");
            bool retired = !current.HasValue || !previous.SameLife(current.Value);
            if (!retired && previous.Owner == current.Value.Owner) return;
            var removed = new List<EffectInstance>();
            var keep = new List<EffectInstance>();
            foreach (var e in Instances)
            {
                bool target = e.Target.Individual?.SameLife(previous) == true;
                bool source = e.Source?.SameLife(previous) == true;
                if ((target && (retired || (e.Binding & EffectBinding.TargetOwner) != 0)) ||
                    (source && (retired ? (e.Binding & ~EffectBinding.TargetOwner) != 0 :
                        (e.Binding & EffectBinding.SourceOwner) != 0)))
                    removed.Add(e);
                else if ((target || source) && !retired)
                    keep.Add(new EffectInstance(e.Definition, e.Instance, e.Value, e.Version,
                        target ? new EffectTarget(current, e.Target.Domain, e.Target.Owner, e.Target.Type, e.Target.Categories.ToArray()) : e.Target,
                        e.Factor, e.Order, source ? current : e.Source, e.Binding, e.Data, e.Suspended, e.InactiveTicks));
                else keep.Add(e);
            }
            Instances = keep.ToArray();
            Dirty?.Invoke(null);
            foreach (var e in removed) Notify(!retired ? EffectChange.OwnerChanged :
                current.HasValue && !previous.Type.Equals(current.Value.Type) ? EffectChange.TypeChanged : EffectChange.Retired, e);
            var observers = SubjectChanged;
            if (observers == null) return;
            notifying = true;
            try
            {
                foreach (Action<EffectSubject, EffectSubject?> observer in observers.GetInvocationList())
                    try { observer(previous, current); } catch (Exception ex) { Report(ex); }
            }
            finally { notifying = false; }
        }
        /// <summary>Returns a detached, ordered array including all applying group effects.</summary>
        public EffectInstance[] GetActive(EffectSubject subject) => Instances.Where(e => e.Matches(Catalog, subject)).ToArray();

        // Instance arrays are replaced on every write, including owner invalidation and restore.
        private EffectInstance[] demandSnapshot;
        private bool moving, producing, recruiting;
        internal bool Has(EffectKey value)
        {
            if (Instances != demandSnapshot)
            {
                moving = producing = recruiting = false;
                foreach (var e in Instances)
                {
                    if (e.Suspended) continue;
                    moving |= e.Value.Equals(EffectCatalog.MovementSpeed);
                    producing |= e.Value.Equals(EffectCatalog.Production);
                    recruiting |= e.Value.Equals(EffectCatalog.RecruitmentGold);
                }
                demandSnapshot = Instances;
            }
            if (value.Equals(EffectCatalog.MovementSpeed)) return moving;
            if (value.Equals(EffectCatalog.Production)) return producing;
            if (value.Equals(EffectCatalog.RecruitmentGold)) return recruiting;
            foreach (var e in Instances) if (!e.Suspended && e.Value.Equals(value)) return true;
            return false;
        }

        internal bool Applies(EffectSubject subject, EffectKey value)
        {
            foreach (var e in Instances)
                if (e.Value.Equals(value) && e.Matches(Catalog, subject)) return true;
            return false;
        }

        /// <summary>Simulation-thread quote before a unit exists. Uses unit group filters only.
        /// Supply the actual payer and original or variant key. Returns the permanent price without demand.</summary>
        public int RecruitmentPrice(int player, EffectKey type, int permanentGold)
        {
            if (player <= 0 || !type.Valid || permanentGold < 0) throw new ArgumentException("Invalid recruitment quote.");
            if (!Has(EffectCatalog.RecruitmentGold)) return permanentGold;
            var subject = new EffectSubject(EffectDomain.Unit, 1, 1, 1, type, player);
            return Evaluate(subject, EffectCatalog.RecruitmentGold, permanentGold);
        }

        private readonly Dictionary<int, (EffectSubject Subject, ushort Base, ushort Result)> movement =
            new Dictionary<int, (EffectSubject, ushort, ushort)>();
        private EffectInstance[] movementSnapshot;
        internal ushort StepDelay(EffectSubject subject, ushort delay)
        {
            if (movementSnapshot != Instances)
            {
                movement.Clear();
                movementSnapshot = Instances;
            }
            if (movement.TryGetValue(subject.Id, out var saved) && saved.Base == delay &&
                saved.Subject.SameLife(subject) && saved.Subject.Owner == subject.Owner) return saved.Result;
            ushort result = ComputeDelay(subject, delay);
            movement[subject.Id] = (subject, delay, result);
            return result;
        }

        private ushort ComputeDelay(EffectSubject subject, ushort delay)
        {
            if (!Applies(subject, EffectCatalog.MovementSpeed)) return delay;
            GetRatio(subject, EffectCatalog.MovementSpeed, 1, out var n, out var d);
            if (n == d) return delay;
            // Leave room for signed terrain, marching and task adjustments. A rate is not a stop order.
            const ushort slowest = 30;
            if (n.IsZero) return slowest;
            var period = ((delay + 1) * d + n / 2) / n;
            return (ushort)BigInteger.Max(0, BigInteger.Min(slowest, period - 1));
        }

        internal IEnumerable<ValueModifierContribution> Factors(EffectSubject subject, EffectKey value)
        {
            foreach (var e in Instances)
                if (e.Value.Equals(value) && e.Matches(Catalog, subject)) yield return ValueModifierContribution.Factor(e.Factor);
        }
        /// <summary>Compose once from the provider's permanent baseline.</summary>
        public int Evaluate(EffectSubject subject, EffectKey value, int baseline)
        {
            var schema = Catalog.Values[value];
            return (int)ValueModifierCalculator.Calculate(baseline, Factors(subject, value), schema.Minimum, schema.Maximum);
        }
        /// <summary>Exact output before clipping or rounding. The provider owns any fractional credit.</summary>
        public void GetRatio(EffectSubject subject, EffectKey value, int baseline, out BigInteger numerator, out BigInteger denominator)
        {
            if (!Catalog.Values.ContainsKey(value)) throw new ArgumentException("Unknown value.");
            ValueModifierPlan.Create(Factors(subject, value)).GetExactRatio(baseline, out numerator, out denominator);
        }
    }
}
