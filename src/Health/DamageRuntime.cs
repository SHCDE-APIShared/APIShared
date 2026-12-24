using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using APIShared.Health;
using APIShared.Internal;
using APIShared.Modifiers;
using APIShared.Multiplayer;
using APIShared.Units;
using SHCDESE.API;
using SHCDESE.EventAPI.Units;
using SHCDESE.EventAPI;
using R3;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Modifiers
{
    /// <summary>Read-only contact on the simulation thread. Source can be absent, including environmental damage.</summary>
    public sealed class DamageContext
    {
        /// <summary>Frozen offensive factors and optional shooter identity.</summary>
        public AttackSnapshot Attack { get; internal set; }
        /// <summary>Actual recipient.</summary>
        public EffectSubject Target { get; internal set; }
        /// <summary>Projectile slot for the duration of this call only, zero if absent.</summary>
        public int ProjectileId { get; internal set; }
        /// <summary>Native amount before this service, after native preprocessing.</summary>
        public int Damage { get; internal set; }
        /// <summary>Body health before the hit.</summary>
        public int CurrentHealth { get; internal set; }
        /// <summary>Effective body capacity.</summary>
        public int MaximumHealth { get; internal set; }
        /// <summary>Separate shield contact, ineligible for body rescue.</summary>
        public bool Shield { get; internal set; }
        internal DamageContext() { }
    }

    /// <summary>Startup-only, opt-in adapter. Register before the first mission on the Unity thread.
    /// Rules must be deterministic and read-only. Complete is sent once for each confirmed winning rescue.</summary>
    public static class DamageModifiers
    {
        internal sealed class Provider
        {
            internal EffectKey Key;
            internal Func<DamageContext, HitRule> Resolve;
            internal Action<HitDecision> Complete;
        }
        internal static Provider[] Providers = Array.Empty<Provider>();
        /// <summary>Install the audited damage paths for ordinary outgoing and incoming factors. Returns false on an unavailable image.</summary>
        public static bool TryEnable(out string reason)
        {
            reason = "";
            try
            {
                if (!HealthRuntime.IsAvailable || GameEffects.Catalog.Frozen)
                    throw new InvalidOperationException("Damage requires an initialized health service before the first mission.");
                DamageNative.Install();
                HealthRuntime.EnableDamage();
                return true;
            }
            catch (Exception ex) { reason = ex.Message; return false; }
        }

        /// <summary>Return null to skip an unrelated hit. Result key must equal the registration key.
        /// Use the completion callback for spending supplies, never the rule callback.</summary>
        public static bool TryRegister(EffectKey key, Func<DamageContext, HitRule> rule, Action<HitDecision> complete, out string reason)
        {
            if (!key.Valid || rule == null || Providers.Any(p => p.Key.Equals(key)))
            { reason = "Invalid or duplicate damage registration."; return false; }
            if (!TryEnable(out reason)) return false;
            var next = Providers.Concat(new[] { new Provider { Key = key, Resolve = rule, Complete = complete } }).OrderBy(p => p.Key).ToArray();
            try
            {
                using (var buffer = new MemoryStream())
                using (var writer = new BinaryWriter(buffer))
                {
                    foreach (var item in next) EffectSession.WriteKey(writer, item.Key);
                    SimulationAgreement.RegisterCatalog(APISharedPlugin.PluginGuid, "hit-rules-", Sha256Hex.Of(buffer.ToArray()), () => DamageNative.Active);
                }
                Providers = next;
                return true;
            }
            catch (Exception ex) { reason = ex.Message; return false; }
        }
        /// <summary>Observed body or shield write. Death processing can still follow.</summary>
        public static event Action<HitDecision> Applied;
        internal static void Publish(HitDecision result, EffectKey? debit)
        {
            if (debit.HasValue) foreach (var provider in Providers)
                if (provider.Key.Equals(debit.Value))
                    try { provider.Complete?.Invoke(result); } catch (Exception ex) { HealthRuntime.Report("rescue", ex); }
            var observers = Applied;
            if (observers != null) foreach (Action<HitDecision> h in observers.GetInvocationList())
                try { h(result); } catch (Exception ex) { HealthRuntime.Report("damage result", ex); }
        }
    }
}

namespace APIShared.Health
{
    internal static unsafe partial class HealthRuntime
    {
        private sealed class Shot
        {
            internal uint Serial;
            internal AttackSnapshot Attack;
        }
        private static bool damageEnabled;
        private static IDisposable pitListener;
        [ThreadStatic] private static HitDecision pitHit;

        private static void OnPit(UnitEnterKillingPitEventArgs args)
        {
            if (insideDamage || !damageEnabled || !DamageNative.Active || CurrentEffects == null) return;
            insideDamage = true;
            pitHit = null;
            try
            {
                if (args != null && args.Phase == EventHookPhase.Pre && args.Damage > 0)
                    ResolveContact(DamageNative.Pit, null, args);
            }
            catch (Exception ex) { Report("pit damage", ex); }
            finally { insideDamage = false; }
        }
        internal static bool HandlesVariant(int victim) => damageEnabled && DamageNative.Active && CurrentEffects != null &&
            !insideDamage && TryGetSubject(EffectDomain.Unit, victim, out _);
        [ThreadStatic] private static bool insideDamage;
        [ThreadStatic] private static HitDecision pendingHit;
        [ThreadStatic] private static HitDecision pendingShield;
        [ThreadStatic] private static int shieldBefore;
        [ThreadStatic] private static ulong shieldFrame;
        [ThreadStatic] private static HitDecision redirected;
        [ThreadStatic] private static ulong redirectedFrame, redirectedProjectile;
        internal static void EnableDamage()
        {
            if (!enabled) RegisterEffects();
            SimulationAgreement.RegisterCatalog(APISharedPlugin.PluginGuid, "damage-", "v1", () => DamageNative.Active && !failed);
            if (pitListener == null) pitListener = UnitR3EventHooks.OnUnitEnterKillingPit.Observable.Subscribe(OnPit);
            damageEnabled = true;
        }

        // See DamageNative.Phase for the saved frame. No game pointer escapes the callback.
        private const int R15 = 0, R14 = 1, R13 = 2, R12 = 3, R10 = 5, R9 = 6, R8 = 7, Rdi = 8, Rsi = 9, Rbp = 10, Rbx = 11, Rdx = 12, Rcx = 13, Rax = 14;
        internal static void DamageCallback(int site, int post, ulong* f)
        {
            if (insideDamage || CurrentEffects == null) return;
            insideDamage = true;
            try
            {
                if (post != 0)
                {
                    if (site == DamageNative.ShieldDone || site == DamageNative.FireShield)
                    {
                        var contact = pendingShield; pendingShield = null;
                        if (contact != null && shieldFrame == (ulong)f &&
                            UnitAccess.TryGetById(contact.Target.Id, out var u, out _) &&
                            u->r_GlobalId == contact.Target.GlobalId &&
                            contact.TryComplete(contact.Target, (int)u->r_CurrentHealth,
                                shieldBefore - u->r_DemolisherShieldHealth, false, out _))
                            DamageModifiers.Publish(contact, null);
                        return;
                    }
                    if (site == DamageNative.Pit)
                    {
                        var pit = pitHit; pitHit = null;
                        if (pit != null && pit.Target.Id == (int)f[Rbx]) Confirm(pit);
                        return;
                    }
                    var hit = pendingHit; pendingHit = null;
                    // The displaced CMP feeds JNE over demolition of a gate bridge.
                    // Clear only ZF on a blocked direct attack. Never alter the original mode register.
                    if (site == DamageNative.Direct && hit != null && hit.Damage == 0) f[15] &= ~0x40UL;
                    if (hit != null) Confirm(hit);
                    return;
                }
                pendingHit = null;
                if (site == DamageNative.Shield || site == DamageNative.FireShield) pendingShield = null;
                if (site == DamageNative.Body || site == DamageNative.Shield)
                {
                    var previous = redirected;
                    redirected = null;
                    if (previous != null && redirectedFrame == (ulong)f && redirectedProjectile == f[R13] &&
                        (ulong)previous.Target.Id * (ulong)sizeof(GameUnit) == f[Rsi])
                    {
                        if (site == DamageNative.Body) pendingHit = previous;
                        return;
                    }
                }
                if (site == DamageNative.Heavy) redirected = null;
                if (site == DamageNative.Launch)
                {
                    int slot = (int)f[Rbx];
                    if (slot <= 0) return;
                    world.Shots.Remove(slot);
                    var p = (GameProjectile*)f[Rsi];
                    if (p == null || p->r_GlobalId == 0) return;
                    EffectSubject? source = TryGetSubject(EffectDomain.Unit, p->r_SourceUnitId, out var owner) ? owner : (EffectSubject?)null;
                    world.Shots[slot] = new Shot
                    {
                        Serial = p->r_GlobalId,
                        Attack = CurrentEffects.CaptureAttack(source, HitKind.Projectile, (int)p->r_ProjectileType)
                    };
                    return;
                }
                ResolveContact(site, f);
            }
            catch (Exception ex) { pendingHit = null; Report("damage", ex); }
            finally { insideDamage = false; }
        }
        private static void ResolveContact(int site, ulong* f, UnitEnterKillingPitEventArgs pit = null)
        {
            int id, sourceId = 0, projectile = 0, amount, register;
            HitKind kind;
            bool building = false, shield = false;
            switch (site)
            {
                case DamageNative.Melee:
                    id = (int)f[Rbp]; sourceId = (int)f[R14]; register = R15; kind = HitKind.Melee; break;
                case DamageNative.Heavy:
                case DamageNative.Body:
                case DamageNative.Shield:
                case DamageNative.Disease:
                    projectile = (int)(f[R13] / (uint)sizeof(GameProjectile));
                    id = (int)(f[Rsi] / (uint)sizeof(GameUnit));
                    shield = site == DamageNative.Shield;
                    register = site == DamageNative.Disease ? Rdx : Rbx;
                    kind = site == DamageNative.Disease ? HitKind.Disease : HitKind.Projectile; break;
                case DamageNative.Fire:
                case DamageNative.FireShield:
                    id = (int)((f[Rbx] - DamageNative.UnitManager) / (uint)sizeof(GameUnit));
                    register = Rcx; kind = HitKind.Fire; shield = site == DamageNative.FireShield; break;
                case DamageNative.Pit:
                    id = pit.UnitId; register = Rax; kind = HitKind.Trap; break;
                case DamageNative.Volley:
                    id = (int)(f[Rdi] / (uint)sizeof(GameUnit)); register = Rdx; kind = HitKind.Extreme; break;
                case DamageNative.Collapse:
                    id = (int)(f[Rcx] / (uint)sizeof(GameUnit)); register = Rdx; kind = HitKind.Collapse; break;
                case DamageNative.BuildingFire:
                    building = true; id = (int)f[R8]; register = Rax; kind = HitKind.Fire; break;
                case DamageNative.Direct:
                case DamageNative.Area:
                    building = true; id = (int)f[R12];
                    if (site == DamageNative.Direct && f[R13] == 1) sourceId = *(int*)((byte*)(f + 16) + 0xE0);
                    register = site == DamageNative.Direct ? R9 : Rsi;
                    kind = site == DamageNative.Direct ? HitKind.BuildingDirect : HitKind.BuildingArea; break;
                default: return;
            }
            amount = site == DamageNative.Pit ? pit.Damage : site == DamageNative.FireShield ? 100 : (int)f[register];
            if (amount <= 0 || !TryGetSubject(building ? EffectDomain.Building : EffectDomain.Unit, id, out var subject)) return;
            int current, maximum;
            if (building)
            {
                if (!TryBuilding(id, out var b)) return;
                current = b->r_CurrentHealth; maximum = b->r_MaxHealth;
            }
            else
            {
                if (!UnitAccess.TryGetById(id, out var u, out _)) return;
                current = (int)u->r_CurrentHealth; maximum = (int)u->r_MaxHealth;
            }
            if (current <= 0 || current > maximum) return;
            AttackSnapshot attack = null;
            int? projectileType = null;
            if (projectile > 0 && GameProjectileManagerAPI.Instance.TryGetProjectileById(projectile, out var p) && p != null)
            {
                projectileType = (int)p->r_ProjectileType;
                if (world.Shots.TryGetValue(projectile, out var shot) && p->r_GlobalId == shot.Serial &&
                    projectileType == shot.Attack.ProjectileType)
                    attack = new AttackSnapshot(shot.Attack.Source, kind, projectileType, shot.Attack.Numerator, shot.Attack.Denominator);
            }
            if (attack == null)
            {
                EffectSubject? source = sourceId > 0 && TryGetSubject(EffectDomain.Unit, sourceId, out var attacker) ? attacker : (EffectSubject?)null;
                if (pit != null && UnitAccess.TryGetById(id, out var victim, out _) &&
                    victim->r_GlobalId == subject.GlobalId)
                {
                    // C70DA reads the victim's current tile. The Extender's building argument
                    // can instead be derived from the unit stride in R8 at C71C5.
                    var tiles = GameTileManagerAPI.Instance;
                    int tile = (int)victim->r_CurrentPositionTileId;
                    int pitId = tiles.IsValidTileId(tile) ? tiles.GetTileBuildingId(tile) : 0;
                    if (pitId > 0 && TryBuilding(pitId, out var buildingAtTile) &&
                        buildingAtTile->r_BuildingType == eStructs.STRUCT_KILLING_PIT &&
                        TryGetSubject(EffectDomain.Building, pitId, out var trap) &&
                        trap.GlobalId == buildingAtTile->r_GlobalId) source = trap;
                }
                attack = CurrentEffects.CaptureAttack(source, kind, projectileType);
            }
            if (kind == HitKind.Projectile && projectileType.HasValue &&
                UnitVariantValuesRuntime.TryDamageRatio(id, (ProjectileType)projectileType.Value, out int wanted, out int native))
            {
                if (native > 0) attack = new AttackSnapshot(attack.Source, kind, projectileType,
                    attack.Numerator * wanted, attack.Denominator * native);
                else amount = wanted;
            }
            List<HitRule> rules = null;
            if (DamageModifiers.Providers.Length != 0)
            {
                var ctx = new DamageContext
                {
                    Attack = attack,
                    Target = subject,
                    ProjectileId = projectile,
                    Damage = amount,
                    CurrentHealth = current,
                    MaximumHealth = maximum,
                    Shield = shield
                };
                foreach (var provider in DamageModifiers.Providers)
                {
                    try
                    {
                        var rule = provider.Resolve(ctx);
                        if (rule == null || !rule.Key.Equals(provider.Key)) continue;
                        if (rules == null) rules = new List<HitRule>();
                        rules.Add(rule);
                    }
                    catch (Exception ex) { Report("damage provider", ex); }
                }
            }
            var hit = CurrentEffects.ResolveContactHit(attack, subject, amount, current, maximum, rules, !shield,
                site == DamageNative.Heavy ? (int)f[R10] : int.MaxValue);
            if (site == DamageNative.Heavy)
            {
                // Values above the native threshold enter an irreversible kill sequence.
                // A redirected hit still traverses vanilla height scaling and the Extender.
                if (hit.Rescue == null && hit.Damage > (int)f[R10]) return;
                redirected = hit;
                redirectedFrame = (ulong)f;
                redirectedProjectile = f[R13];
                f[Rbx] = (uint)hit.Damage;
                f[15] |= 0x40UL; // ZF suppresses JG without changing the native threshold.
                return;
            }
            int loss = building ? Math.Min(short.MaxValue, hit.Damage) : hit.Damage;
            if (site == DamageNative.FireShield) f[Rax] = (uint)Math.Max(0, (ushort)f[Rdx] - loss);
            else if (site == DamageNative.Pit) { pit.Damage = loss; pitHit = hit; return; }
            else f[register] = (uint)loss;
            if (!shield) pendingHit = hit;
            else
            {
                pendingShield = hit;
                shieldBefore = (ushort)f[site == DamageNative.Shield ? Rcx : Rdx];
                shieldFrame = (ulong)f;
            }
        }
        private static void Confirm(HitDecision hit)
        {
            var target = hit.Target;
            int remaining;
            if (target.Domain == EffectDomain.Unit)
            {
                if (!UnitAccess.TryGetById(target.Id, out var u, out _) || target.GlobalId != u->r_GlobalId) return;
                remaining = Math.Max(0, (int)u->r_CurrentHealth);
            }
            else
            {
                if (!TryBuilding(target.Id, out var b) || target.GlobalId != b->r_GlobalId) return;
                remaining = Math.Max(0, (int)b->r_CurrentHealth);
            }
            if (hit.TryComplete(target, remaining, 0, true, out var debit)) DamageModifiers.Publish(hit, debit);
        }
    }
}
