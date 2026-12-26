using System;
using System.Collections.Generic;
using APIShared.Economy;
using APIShared.Health;
using APIShared.Internal;
using APIShared.Units;
using R3;
using SHCDESE.API;
using SHCDESE.EventAPI;

namespace APIShared.Modifiers
{
    /// <summary>Opt-in live value adapters. Registrations last for the process. Effects live in GameEffects.Current.</summary>
    public static class GameplayEffects
    {
        private static readonly HashSet<EffectKey> Enabled = new HashSet<EffectKey>();
        private static IDisposable income;
        private static IDisposable healing;

        /// <summary>Register the single permanent disease lifetime provider before play.
        /// Return ticks and identify projectiles by global ID that must retain vanilla duration.
        /// Both callbacks must be deterministic and safe on the simulation thread.</summary>
        public static bool TryRegisterDiseaseDuration(Func<int> lifetime, Func<uint, bool> exempt, out string reason) =>
            DiseaseDurationNative.Register(lifetime, exempt, out reason);

        /// <summary>Enable one built-in value on Unity during LibraryLoaded before the first lobby.
        /// Repeat on every peer. Returns false with a diagnostic for unsupported values or missing services.
        /// Production also requests the extended production save and network contract.</summary>
        public static bool TryEnable(EffectKey value, out string reason)
        {
            reason = string.Empty;
            if (!UnityMainThreadDispatch.IsMainThread || !NativeInlinePatchWindow.IsOpen || GameEffects.Catalog.Frozen)
            { reason = "Register gameplay effects on Unity before the first mission."; return false; }
            if (Enabled.Contains(value)) return true;
            if (!HealthRuntime.IsAvailable) { reason = HealthRuntime.UnavailableReason; return false; }
            if (GameEffects.Catalog.Values.ContainsKey(value)) { reason = "Value already claimed."; return false; }
            if (value.Equals(EffectCatalog.MovementSpeed))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(UnitVariantSpeedNative.Install, out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.RecruitmentGold))
            {
                if (!Recruitment.RecruitmentGold.Enable(out reason)) return false;
            }
            else if (EffectCatalog.IsDamageKey(value))
            {
                if (!DamageModifiers.TryEnable(out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.TaxIncome))
            {
                if (income == null) income = PlayerR3EventHooks.OnPlayerTaxIncome.Observable.Subscribe(e =>
                {
                    if (e.Phase != EventHookPhase.Pre || e.Income <= 0) return;
                    try { e.Income = Settlement(e.PlayerId, e.Income); }
                    catch (Exception error) { HealthRuntime.Report("tax settlement", error); }
                });
            }
            else if (value.Equals(EffectCatalog.ConstructionCost) || value.Equals(EffectCatalog.RecruitmentGoods))
            {
                if (!Costs.PurchaseCosts.Enable(value.Equals(EffectCatalog.ConstructionCost), out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.FireProtection))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(FireProtectionNative.Install, out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.DiseaseDuration))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(DiseaseDurationNative.Install, out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.FireSpread))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(FireSpreadNative.Install, out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.RunSpeedBonus))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(RunBonusNative.Install, out reason)) return false;
            }
            else if (EffectCatalog.IsAim(value))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(AimNative.Install, out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.DetectionRange))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(DetectionRangeNative.Install, out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.MeleeAttackRate))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(MeleeTimingNative.Install, out reason)) return false;
            }
            else if (EffectCatalog.IsRangedTiming(value))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(RangedTimingNative.Install, out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.MaximumShieldHealth))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(ShieldNative.Install, out reason)) return false;
            }
            else if (EffectCatalog.IsHealing(value))
            {
                if (healing == null)
                    healing = UnitR3EventHooks.OnUnitHealByBedouinHealer.Observable.Subscribe(HealingEffects.Pulse);
            }
            else if (EffectCatalog.IsAmmo(value))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(SiegeAmmoNative.Install, out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.MarketPrice))
            {
                if (!MarketPriceNativeRuntime.EnableMarketEffects(out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.ProductionSpeed))
            {
                if (!UnitVariantValuesRuntime.EnsureInstalled(ProductionSpeedNative.Install, out reason)) return false;
            }
            else if (value.Equals(EffectCatalog.Production))
            {
                if (!WorkerOutputEffects.Enable(out reason)) return false;
            }
            else { reason = "Unknown gameplay value."; return false; }
            bool positive = value.Equals(EffectCatalog.ProductionSpeed) || EffectCatalog.IsPositiveUnitValue(value) || value.Equals(EffectCatalog.DiseaseDuration);
            bool melee = value.Equals(EffectCatalog.MeleeAttackRate);
            int maximum = melee ? MeleeTimingNative.Maximum :
                value.Equals(EffectCatalog.DiseaseDuration) ? DiseaseDurationNative.Maximum :
                value.Equals(EffectCatalog.FireSpread) ? FireSpreadNative.Basis :
                value.Equals(EffectCatalog.RunSpeedBonus) ? 4 * RunBonusNative.Basis :
                value.Equals(EffectCatalog.GroundAimScatter) ? AimNative.Basis :
                positive || value.Equals(EffectCatalog.FireProtection) || value.Equals(EffectCatalog.RangedAccuracy) ? ushort.MaxValue : int.MaxValue;
            if (!GameEffects.Catalog.TryRegisterValue(value, 1, positive ? 1 : 0, maximum) ||
                (value.Equals(EffectCatalog.ProductionSpeed) && !GameEffects.Catalog.TryRegisterReader(value, ProductionSpeedNative.Read)) ||
                (value.Equals(EffectCatalog.FireProtection) && !GameEffects.Catalog.TryRegisterReader(value, (subject, context) =>
                    subject.Domain == EffectDomain.Building && subject.Owner > 0 && subject.Owner <= GamePlayerManagerAPI.MAX_PLAYERS
                        ? new EffectBasis(FireProtectionNative.Basis) : (EffectBasis?)null)) ||
                (value.Equals(EffectCatalog.DiseaseDuration) && !GameEffects.Catalog.TryRegisterReader(value, (subject, context) =>
                    subject.Domain == EffectDomain.Player && subject.Id <= GamePlayerManagerAPI.MAX_PLAYERS
                        ? new EffectBasis(DiseaseDurationNative.Permanent) : (EffectBasis?)null)) ||
                (value.Equals(EffectCatalog.FireSpread) && !GameEffects.Catalog.TryRegisterReader(value, (subject, context) =>
                    subject.Domain == EffectDomain.Player && subject.Id <= GamePlayerManagerAPI.MAX_PLAYERS
                        ? new EffectBasis(FireSpreadNative.Basis) : (EffectBasis?)null)) ||
                (value.Equals(EffectCatalog.RunSpeedBonus) && !GameEffects.Catalog.TryRegisterReader(value, (subject, context) =>
                    subject.Domain == EffectDomain.Unit ? new EffectBasis(RunBonusNative.Basis) : (EffectBasis?)null)) ||
                (EffectCatalog.IsAim(value) && !GameEffects.Catalog.TryRegisterReader(value, (subject, context) =>
                    subject.Domain == EffectDomain.Unit ? new EffectBasis(AimNative.Basis) : (EffectBasis?)null)) ||
                (value.Equals(EffectCatalog.DetectionRange) && !GameEffects.Catalog.TryRegisterReader(value, (subject, context) =>
                    subject.Domain == EffectDomain.Unit ? new EffectBasis(DetectionRangeNative.Basis) : (EffectBasis?)null)) ||
                (melee && !GameEffects.Catalog.TryRegisterReader(value, (subject, context) =>
                    subject.Domain == EffectDomain.Unit ? new EffectBasis(MeleeTimingNative.Basis) : (EffectBasis?)null)) ||
                (value.Equals(EffectCatalog.MaximumShieldHealth) && !GameEffects.Catalog.TryRegisterReader(value, HealthRuntime.ReadShield)) ||
                (EffectCatalog.IsRangedTiming(value) && !GameEffects.Catalog.TryRegisterReader(value,
                    (subject, context) => RangedTimingNative.Read(subject, value))))
            { reason = "Value registration failed."; return false; }
            Enabled.Add(value);
            return true;
        }

        private static unsafe int Settlement(int player, int amount)
        {
            var session = GameEffects.Current;
            if (session == null || !session.Has(EffectCatalog.TaxIncome) ||
                !GoodsWalletNative.Instance.TryGetGoldCell(player, out int* balance)) return amount;
            return Credit(session, player, amount, *balance);
        }

        internal static int Credit(EffectSession session, int player, int amount, int balance)
        {
            if (amount <= 0) return amount;
            int result = session.Evaluate(EffectSubject.Player(player), EffectCatalog.TaxIncome, amount);
            return result <= amount ? result : Math.Min(result, int.MaxValue - Math.Max(0, balance));
        }
    }
}
