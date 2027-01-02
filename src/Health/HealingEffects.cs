using System;
using System.Collections.Generic;
using APIShared.Health;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Units;

namespace APIShared.Modifiers
{
    internal static class HealingEffects
    {
        internal static unsafe void Pulse(UnitHealByBedouinHealerEventArgs pulse)
        {
            if (pulse.Phase != EventHookPhase.Pre || pulse.Heal <= 0) return;
            try
            {
                var session = GameEffects.Current;
                if (session == null || (!session.Has(EffectCatalog.HealingGiven) &&
                    !session.Has(EffectCatalog.HealingReceived))) return;

                if (!GameEffects.TryGet(EffectDomain.Unit, pulse.HealedUnitId, out var patient) ||
                    !GameEffects.TryGet(EffectDomain.Unit, pulse.HealerUnitId, out var healer) ||
                    !UnitAccess.TryGetById(patient.Id, out var unit, out _)) return;
                int maximum = checked((int)unit->r_MaxHealth);
                int current = checked((int)unit->r_CurrentHealth);
                if (current <= 0 || current >= maximum) return;
                pulse.Heal = Resolve(session, healer, patient, pulse.Heal, maximum - current);
            }
            catch (Exception error) { HealthRuntime.Report("healing pulse", error); }
        }

        // Compose both sides at the same instant, rounding only the final amount.
        internal static int Resolve(EffectSession session, EffectSubject healer, EffectSubject patient,
            int baseline, int missing)
        {
            if (baseline <= 0 || missing <= 0) return 0;
            if (!session.Applies(healer, EffectCatalog.HealingGiven) &&
                !session.Applies(patient, EffectCatalog.HealingReceived)) return baseline;
            return (int)ValueModifierCalculator.Calculate(baseline, Both(), 0, missing);

            IEnumerable<ValueModifierContribution> Both()
            {
                foreach (var factor in session.Factors(healer, EffectCatalog.HealingGiven)) yield return factor;
                foreach (var factor in session.Factors(patient, EffectCatalog.HealingReceived)) yield return factor;
            }
        }
    }
}
