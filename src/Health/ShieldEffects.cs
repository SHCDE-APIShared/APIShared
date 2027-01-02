using System;
using System.IO;
using System.Linq;
using APIShared.Modifiers;
using APIShared.Units;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Health
{
    internal static unsafe partial class HealthRuntime
    {
        private const int ShieldSection = 0x31444853; // SHD1
        private static bool ShieldsEnabled => GameEffects.Catalog.Readers.ContainsKey(EffectCatalog.MaximumShieldHealth);

        internal static EffectBasis? ReadShield(EffectSubject subject, EffectContext context)
        {
            if (subject.Domain != EffectDomain.Unit || !TryGetSubject(subject.Domain, subject.Id, out var live) ||
                !subject.SameLife(live) || subject.Owner != live.Owner ||
                !UnitAccess.TryGetById(subject.Id, out GameUnit* unit, out _) ||
                unit->r_UnitChimp != eChimps.CHIMP_TYPE_BEDOUIN_DEMOLISHER) return null;
            int basis = GameUnitManagerAPI.Instance.GetDefaultShieldHealth();
            if (basis == 0) return null;
            int maximum = world.Shields.TryGetValue(Key(subject), out var life) && life.Subject.SameLife(subject)
                ? life.Fraction.Maximum : basis;
            return new EffectBasis(basis, observed: maximum);
        }

        private static void RefreshShield(World state, HealthRecord record, EffectSubject subject)
        {
            if (subject.Domain != EffectDomain.Unit || (state.Shields.Count == 0 &&
                record.Type != (int)eChimps.CHIMP_TYPE_BEDOUIN_DEMOLISHER)) return;
            state.Shields.TryGetValue(record.Key, out var life);
            if (life != null && (life.Subject.GlobalId != subject.GlobalId || life.Subject.Generation != subject.Generation ||
                record.Type != (int)eChimps.CHIMP_TYPE_BEDOUIN_DEMOLISHER))
            {
                ShieldNative.Publish(subject.Id, 0, 0);
                state.Shields.Remove(record.Key);
                life = null;
            }
            bool enabledHere = ShieldsEnabled;
            if (record.Type != (int)eChimps.CHIMP_TYPE_BEDOUIN_DEMOLISHER || (life == null && !enabledHere) ||
                !UnitAccess.TryGetById(subject.Id, out GameUnit* u, out _)) return;
            int basis = enabledHere ? GameUnitManagerAPI.Instance.GetDefaultShieldHealth() : life.Baseline;
            if (basis == 0)
            {
                state.Shields.Remove(record.Key);
                ShieldNative.Publish(subject.Id, 0, 0);
                return;
            }
            int observed = u->r_DemolisherShieldHealth;
            if (life == null)
            {
                // A legacy or externally overfilled pool has no recoverable denominator.
                if (observed > basis) return;
                life = new Life { Fraction = new EffectHealth(observed, basis) };
                state.Shields.Add(record.Key, life);
            }
            else if (life.Restore)
            {
                observed = life.Fraction.Last;
                life.Restore = false;
            }
            life.Subject = subject;
            life.Baseline = basis;
            int maximum = enabledHere ? state.Session.Evaluate(subject, EffectCatalog.MaximumShieldHealth, basis) : basis;
            int next = life.Fraction.Scale(Math.Min(observed, life.Fraction.Maximum), maximum);
            u->r_DemolisherShieldHealth = (ushort)next;
            ShieldNative.Publish(subject.Id, subject.GlobalId, maximum);
            if (!enabledHere) state.Shields.Remove(record.Key);
        }

        // Include unmodified carriers as well. A client-only modifier may have
        // projected a different pool even when the host has no active factors.
        private static void WriteShields(World state, BinaryWriter w)
        {
            if (state.Shields.Count == 0) return;
            int count = 0;
            long start = w.BaseStream.Position;
            w.Write(ShieldSection);
            w.Write(0);
            foreach (var pair in state.Shields.OrderBy(x => x.Key))
            {
                var life = pair.Value;
                if (!TryGetSubject(EffectDomain.Unit, life.Subject.Id, out var live) ||
                    live.GlobalId != life.Subject.GlobalId || live.Generation != life.Subject.Generation ||
                    !UnitAccess.TryGetById(live.Id, out GameUnit* u, out _) ||
                    u->r_UnitChimp != eChimps.CHIMP_TYPE_BEDOUIN_DEMOLISHER) continue;
                var hp = life.Fraction;
                if (!life.Restore && u->r_DemolisherShieldHealth != hp.Last)
                {
                    hp = new EffectHealth(hp.Last, hp.Maximum) { Numerator = hp.Numerator, Denominator = hp.Denominator };
                    hp.Scale(Math.Min((int)u->r_DemolisherShieldHealth, hp.Maximum), hp.Maximum);
                }
                EffectSession.WriteSubject(w, live);
                w.Write(life.Baseline); w.Write(hp.Last); w.Write(hp.Maximum);
                foreach (var n in new[] { hp.Numerator, hp.Denominator })
                { var bytes = n.ToByteArray(); w.Write(bytes.Length); w.Write(bytes); }
                count++;
            }
            long end = w.BaseStream.Position;
            w.BaseStream.Position = start + sizeof(int);
            w.Write(count);
            w.BaseStream.Position = end;
        }

        private static void ReadShields(World state, BinaryReader r)
        {
            if (r.ReadInt32() != ShieldSection) throw new InvalidDataException();
            int count = r.ReadInt32();
            if (count < 0 || count > HealthSaveState.MaximumRecords) throw new InvalidDataException();
            for (int i = 0; i < count; i++)
            {
                var subject = EffectSession.ReadSubject(r) ?? throw new InvalidDataException();
                int basis = r.ReadInt32(), last = r.ReadInt32(), maximum = r.ReadInt32();
                if (subject.Domain != EffectDomain.Unit || basis < 1 || basis > ushort.MaxValue ||
                    maximum < 1 || maximum > ushort.MaxValue || last < 0 || last > maximum) throw new InvalidDataException();
                var hp = new EffectHealth(last, maximum) { Numerator = ReadNumber(r), Denominator = ReadNumber(r) };
                if (hp.Numerator < 0 || hp.Denominator < 1 || hp.Numerator > hp.Denominator ||
                    hp.Numerator.IsZero != (last == 0) || hp.Scale(last, maximum) != last) throw new InvalidDataException();
                state.Shields.Add(Key(subject), new Life { Subject = subject, Fraction = hp, Baseline = basis, Restore = true });
            }
        }
    }
}
