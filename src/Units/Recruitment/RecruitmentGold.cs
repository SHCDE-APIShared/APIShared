using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Internal;
using APIShared.Modifiers;
using APIShared.Units;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Recruitment
{
    /// <summary>One price per recruit. Rules are process registrations, evaluated again for each
    /// payer on every peer. Reconstruct their inputs from synchronized settings or saved state.</summary>
    public static class RecruitmentGold
    {
        /// <summary>Return the new permanent gold price, or current to pass through. Variant is null
        /// for originals. Runs on the requesting GUI or simulation thread. Read only deterministic,
        /// safely published data. Never send commands, change balances or call back into pricing.</summary>
        public delegate int Rule(int player, eChimps carrier, VariantOrder variant, int current);

        private static readonly SortedDictionary<string, Rule> Rules = new SortedDictionary<string, Rule>(StringComparer.Ordinal);
        private static Rule[] snapshot = Array.Empty<Rule>();
        [ThreadStatic] private static bool evaluating;
        private static long failures;

        /// <summary>Register once per owner on Unity at LibraryLoaded before the first lobby.
        /// Ordinal owner order, then RecruitmentGold factors. Duplicate or unavailable registrations
        /// fail with a reason. Negative results and exceptions leave the preceding price intact.</summary>
        public static bool TryRegister(string ownerGuid, Rule rule, out string reason)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid) || rule == null)
            { reason = "Owner and price rule required."; return false; }
            if (!Enable(out reason)) return false;
            lock (Rules)
            {
                if (Rules.ContainsKey(ownerGuid)) { reason = "Duplicate recruitment price owner."; return false; }
                Rules.Add(ownerGuid, rule);
                var next = new Rule[Rules.Count];
                Rules.Values.CopyTo(next, 0);
                Volatile.Write(ref snapshot, next);
            }
            return true;
        }

        internal static bool Enable(out string reason) =>
            UnitVariantValuesRuntime.EnsureInstalled(UnitVariantRecruitNative.Install, out reason) &&
            RecruitmentGoldUi.Install(out reason);

        /// <summary>Quote a single original or an explicitly selected registered variant for the
        /// actual payer. Call after registration, on the GUI or synchronized simulation thread.
        /// Invalid arguments or recursive requests throw. Do not retain across simulation steps.</summary>
        public static int Quote(int player, eChimps carrier, VariantOrder variant = null)
        {
            if (player <= 0 || player > GamePlayerManagerAPI.MAX_PLAYERS || (int)carrier <= 0 ||
                (int)carrier >= UnitVariantValuesRuntime.Rows ||
                (variant != null && (variant.IsBuilding || variant.NativeType != (int)carrier)))
                throw new ArgumentException("Invalid recruitment identity.");
            if (evaluating) throw new InvalidOperationException("Recursive recruitment price.");
            return Resolve(player, carrier, variant, UnitVariantRecruitment.NativeGold((int)carrier), GameEffects.Current);
        }

        internal static int Resolve(int player, eChimps carrier, VariantOrder variant, int baseline, EffectSession session)
        {
            int price = variant == null ? baseline :
                UnitVariantValuesRuntime.Row(variant.OwnerGuid, variant.VariantId)?.RecruitGold ?? baseline;
            var rules = Volatile.Read(ref snapshot);
            if (rules.Length != 0)
            {
                evaluating = true;
                try
                {
                    foreach (var rule in rules)
                    {
                        try
                        {
                            int next = rule(player, carrier, variant, price);
                            if (next >= 0) price = next;
                        }
                        catch (Exception error)
                        {
                            if (FailureThrottle.ShouldReport(ref failures))
                                Health.HealthRuntime.Report("recruitment price rule", error);
                        }
                    }
                }
                finally { evaluating = false; }
            }
            if (session == null || !session.Has(EffectCatalog.RecruitmentGold)) return price;
            return session.RecruitmentPrice(player, variant == null ? GameEffects.Unit(carrier) :
                GameEffects.UnitVariant(variant.OwnerGuid, variant.VariantId), price);
        }
    }
}
