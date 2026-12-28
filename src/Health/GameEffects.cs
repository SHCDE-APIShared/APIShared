using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using APIShared.Buildings.Variants;
using APIShared.Health;
using APIShared.Modifiers;
using APIShared.Multiplayer;
using APIShared.Savegames;
using APIShared.Simulation;
using APIShared.Units;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Modifiers
{
    /// <summary>Shared catalog and live session. Register on the Unity thread after LibraryLoaded,
    /// before the first lobby. Mutate Current only from synchronized simulation callbacks.
    /// No implicit packet transport. Never retain a handle across missions.</summary>
    public static class GameEffects
    {
        /// <summary>Process registry shared by participating mods.</summary>
        public static EffectCatalog Catalog { get; } = new EffectCatalog();
        /// <summary>Current reconciled session or null when unavailable.</summary>
        public static EffectSession Current => HealthRuntime.CurrentEffects;
        /// <summary>Public ranged category.</summary>
        public static EffectKey Ranged { get; } = new EffectKey("APIShared", "ranged");
        /// <summary>Public heavy armor category.</summary>
        public static EffectKey HeavyArmor { get; } = new EffectKey("APIShared", "heavy-armor");
        /// <summary>Public gatehouse category.</summary>
        public static EffectKey Gatehouses { get; } = new EffectKey("APIShared", "gatehouses");
        private static readonly Dictionary<eChimps, EffectKey> Units = Enum.GetValues(typeof(eChimps)).Cast<eChimps>()
            .Distinct().ToDictionary(x => x, x => new EffectKey("APIShared", "unit/" + x));
        private static readonly Dictionary<eStructs, EffectKey> Buildings = Enum.GetValues(typeof(eStructs)).Cast<eStructs>()
            .Distinct().ToDictionary(x => x, x => new EffectKey("APIShared", "building/" + x));
        /// <summary>Stable stored good identity for transaction filters. Rejects sentinels.</summary>
        public static EffectKey Good(eGoods good) => good > eGoods.STORED_NULL && good < eGoods.Count
            ? new EffectKey("APIShared", "good/" + good) : throw new ArgumentOutOfRangeException(nameof(good));

        /// <summary>Stable original unit type distinct from any variant.</summary>
        public static EffectKey Unit(eChimps type) => Units.TryGetValue(type, out var key) ? key : new EffectKey("APIShared", "unit/" + type);
        /// <summary>Stable original structure type distinct from any variant.</summary>
        public static EffectKey Building(eStructs type) => Buildings.TryGetValue(type, out var key) ? key : new EffectKey("APIShared", "building/" + type);
        /// <summary>Stable name for an entry in UnitCatalog. Each variant is distinct from its carrier.</summary>
        public static EffectKey UnitVariant(string provider, string id) =>
            new EffectKey(provider, "unit-variant/" + EffectKey.Check(id));
        /// <summary>Stable name for a registered building variant in its own domain.</summary>
        public static EffectKey BuildingVariant(string provider, string id) =>
            new EffectKey(provider, "building-variant/" + EffectKey.Check(id));
        /// <summary>Notify after changing an underlying owner or variant in a synchronized simulation action.
        /// Re-evaluates filters even when a group did not previously match.</summary>
        public static void Refresh(EffectSubject previous) => HealthRuntime.RefreshSubject(previous);
        /// <summary>Resolve an initialized living object under the simulation lock. Use EffectSubject.Player for players.</summary>
        public static bool TryGet(EffectDomain domain, int id, out EffectSubject subject) =>
            HealthRuntime.TryGetSubject(domain, id, out subject);
        /// <summary>Raised after initial HP reconciliation, on the simulation thread. Query Current for late registration.</summary>
        public static event Action<EffectSession> Ready;
        internal static void Publish(EffectSession session)
        {
            var observers = Ready;
            if (observers != null) foreach (Action<EffectSession> handler in observers.GetInvocationList())
                try { handler(session); } catch (Exception ex) { session.Report(ex); }
            session.NotifySuspended();
        }
    }
}

namespace APIShared.Health
{
    internal static unsafe partial class HealthRuntime
    {
        private sealed class Life
        {
            internal EffectSubject Subject;
            internal EffectHealth Fraction;
            internal int Baseline;
            internal bool Restore;
        }

        private sealed class World
        {
            internal EffectSession Session;
            internal readonly Dictionary<long, Life> Health = new Dictionary<long, Life>();
            internal readonly Dictionary<long, Life> Shields = new Dictionary<long, Life>();
            internal readonly Dictionary<int, Shot> Shots = new Dictionary<int, Shot>();
            internal readonly SortedSet<long> Pending = new SortedSet<long>();
            internal bool BindingsChanged = true;
            internal EffectSubject[] Bindings = Array.Empty<EffectSubject>();
            internal int? Anchor;
            internal bool Dirty = true, SpreadDirty = true, Ready;
        }

        private static readonly VersionedSaveDataRegistry.AtomicCompanion HealthCompanion =
            new VersionedSaveDataRegistry.AtomicCompanion(ArchiveId, CaptureHealth);

        static partial void DeliverPairedHealth(ref bool paired, ref byte[] data)
        {
            paired = HealthCompanion.Active;
            if (paired) data = HealthCompanion.Deliver();
        }

        private static World world;
        private static readonly Dictionary<long, World> PendingLoads = new Dictionary<long, World>();
        private static bool enabled, failed;
        private const int EffectBytes = 7 * 1024 * 1024;
        private static readonly string[] Parts = { "part0", "part1", "part2", "part3", "part4", "part5", "part6" };
        internal static EffectSession CurrentEffects => world?.Ready == true ? world.Session : null;

        internal static void InitializeEffects()
        {
            if (!IsAvailable) throw new InvalidOperationException(UnavailableReason);
            var catalog = GameEffects.Catalog;
            catalog.TryRegisterReader(EffectCatalog.MaximumHealth, ReadMaximum);
            var defaults = new EffectKey("APIShared", "defaults");
            foreach (var category in new[] { GameEffects.Ranged, GameEffects.HeavyArmor, GameEffects.Gatehouses })
                catalog.TryRegisterCategory(category, true);
            foreach (var type in new[] { eChimps.CHIMP_TYPE_ARCHER, eChimps.CHIMP_TYPE_XBOWMAN, eChimps.CHIMP_TYPE_ARAB_SLINGER })
                catalog.TryAssign(defaults, GameEffects.Ranged, GameEffects.Unit(type), true, int.MinValue);
            foreach (var type in new[]{eChimps.CHIMP_TYPE_KNIGHT,eChimps.CHIMP_TYPE_PIKEMAN,eChimps.CHIMP_TYPE_SWORDSMAN,
                eChimps.CHIMP_TYPE_ARAB_SWORDSMAN,eChimps.CHIMP_TYPE_BEDOUIN_HEAVY_CAMEL})
                catalog.TryAssign(defaults, GameEffects.HeavyArmor, GameEffects.Unit(type), true, int.MinValue);
            foreach (var type in new[] { eStructs.STRUCT_GATE_MAIN, eStructs.STRUCT_GATE_INNER, eStructs.STRUCT_GATE_WOOD })
                catalog.TryAssign(defaults, GameEffects.Gatehouses, GameEffects.Building(type), true, int.MinValue);
            EffectCategories.Register(catalog, defaults);
            var registration = new VersionedSaveDataRegistration(APISharedPlugin.PluginGuid, "APIShared.Effects", 1, 1,
                Parts, WriteEffects, ReadEffects)
            { SimulationRelevant = true, RequireAtomicWrite = true, Companion = HealthCompanion };
            if (!VersionedSaveData.TryRegister(registration, out _, out var reason)) throw new InvalidOperationException(reason);
            if (!missions.TryRegisterObserver("effects/lifecycle", StartEffects, n => { PendingLoads.Remove(n.Context.SessionId); EndEffects(); }, n =>
            {
                if (n.Phase == MissionInitializationPhase.BeforeLoad) EndEffects();
            }, out var diagnostic)) throw new InvalidOperationException(diagnostic.ToString());
            catalog.Changed = RegisterEffects;
            if (catalog.Definitions.Count != 0) RegisterEffects();
        }

        private static EffectBasis? ReadMaximum(EffectSubject subject, EffectContext context)
        {
            if (world == null || subject.Domain == EffectDomain.Player ||
                !TryGetSubject(subject.Domain, subject.Id, out var live) || !subject.SameLife(live) ||
                subject.Owner != live.Owner || !ledger.Records.TryGetValue(Key(subject), out var record)) return null;
            int observed;
            if (subject.Domain == EffectDomain.Unit)
            {
                if (!UnitAccess.TryGetById(subject.Id, out GameUnit* unit, out _)) return null;
                observed = checked((int)unit->r_MaxHealth);
            }
            else
            {
                if (!TryBuilding(subject.Id, out var building)) return null;
                observed = building->r_MaxHealth;
            }
            if (observed <= 0) return null;
            int permanent = world.Health.TryGetValue(record.Key, out var life) && life.Subject.SameLife(subject)
                ? life.Baseline : observed;
            return new EffectBasis(permanent, checked((int)record.Basis), observed);
        }

        private static void RegisterEffects()
        {
            if (failed) throw new InvalidOperationException("Effects registration unavailable.");
            try
            {
                if (!enabled)
                {
                    if (!TryEnableMultiplayerResync(out string reason) ||
                        !MultiplayerResync.TryRegister<World>(APISharedPlugin.PluginGuid, "effect-session", 1, EffectBytes,
                            CaptureWorld, bytes => DecodeWorld(bytes.ToArray(), true), CommitWorld, out reason,
                            completed: AfterRepair, checkpoint: CaptureWorld, automatic: true))
                        throw new InvalidOperationException(reason);
                }
                SimulationAgreement.RegisterCatalog(APISharedPlugin.PluginGuid, "effects-",
                    Sha256Hex.Of(GameEffects.Catalog.Manifest()), () => enabled && !failed);
                enabled = true;
            }
            catch { failed = true; throw; }
        }

        private static void CommitWorld(World next)
        {
            EndEffects();
            world = next;
            if (next != null && ShieldsEnabled) ShieldNative.Reset(true);
            HealthCompanion.Active = next != null;
        }
        private static void AfterRepair()
        {
            if (world == null) return;
            world.Anchor = Now();
            world.Ready = false;
            Economy.ProductionSpeedNative.Clear();
            DiseaseDurationNative.Invalidate();
            FireSpreadNative.Clear();
            world.SpreadDirty = true;
            world.Dirty = true;
        }
        private static int? Now() => SimulationTickEvents.TryGetCurrentTick(out int tick) ? tick : (int?)null;
        private static void EndEffects()
        {
            DamageNative.SetDemand(false);
            if (world != null) world.Session.Retired = true;
            HealthCompanion.Active = false;
            ShieldNative.Reset(false);
            RangedTimingNative.Clear();
            MeleeTimingNative.Clear();
            DetectionRangeNative.Clear();
            Economy.ProductionSpeedNative.Clear();
            DiseaseDurationNative.Invalidate();
            FireSpreadNative.Clear();
            RunBonusNative.Clear();
            AimNative.Clear();
            world = null; pendingShield = null; pitHit = null; pendingHit = null; redirected = null;
        }
        private static World Attach(EffectSession session)
        {
            var state = new World { Session = session };
            session.Managed = true;
            session.IsCurrent = s => s.Domain == EffectDomain.Player ||
                (TryGetSubject(s.Domain, s.Id, out var live) && live.SameLife(s) && live.Owner == s.Owner);
            session.Dirty = e =>
            {
                state.BindingsChanged = true;
                if (e == null || e.Value.Equals(EffectCatalog.FireSpread)) state.SpreadDirty = true;
                if (e != null && !e.Value.Equals(EffectCatalog.MaximumHealth) &&
                    !EffectCatalog.IsPositiveUnitValue(e.Value) && !EffectCatalog.IsAim(e.Value) &&
                    !e.Value.Equals(EffectCatalog.RunSpeedBonus) && !e.Value.Equals(EffectCatalog.ProductionSpeed)) return;
                if (e?.Target.Individual is EffectSubject target) state.Pending.Add(Key(target));
                else state.Dirty = true;
            };
            session.ObserverFailed += ex => Report("effect observer", ex);
            return state;
        }
        private static void StartEffects(MissionLifecycleNotification n)
        {
            if (n.IsReplay || failed) return;
            DamageNative.SetDemand(false);
            DamageNative.Recheck();
            PendingLoads.TryGetValue(n.Context.SessionId, out var staged);
            PendingLoads.Remove(n.Context.SessionId);
            if (!enabled && staged == null) return;
            world = staged ?? Attach(GameEffects.Catalog.Start());
            if (ShieldsEnabled) ShieldNative.Reset(true);
            HealthCompanion.Active = true;
            world.Anchor = Now();
        }
        static partial void SetFireScale(bool enabled) => DamageNative.SetFireScale(enabled);
        static partial void DemandEffects(ref bool demand) => demand = world != null;
        static partial void TrackInitialized(HealthRecord record)
        {
            if (world != null && world.Ready) world.Pending.Add(record.Key);
        }
        internal static bool TryGetSubject(EffectDomain domain, int id, out EffectSubject subject)
        {
            subject = default;
            if (world == null || id < 1 || (domain != EffectDomain.Unit && domain != EffectDomain.Building)) return false;
            var kind = domain == EffectDomain.Unit ? HealthObjectKind.Unit : HealthObjectKind.Building;
            if (!ledger.Records.TryGetValue(HealthRecord.KeyFor(kind, id), out var record) ||
                !ledger.IsApplied(record.Key, record.GlobalId))
            {
                // A live killing pit has 0/0 HP and never enters the HP initialization ledger.
                // Its native global ID identifies this construction across saves and slot reuse.
                if (domain != EffectDomain.Building || !TryBuilding(id, out var pit) ||
                    pit->r_BuildingType != eStructs.STRUCT_KILLING_PIT || pit->r_AliveState != AliveState.IsAlive ||
                    pit->r_GlobalId == 0 || pit->r_MaxHealth != 0 || pit->r_CurrentHealth != 0) return false;
                var type = BuildingVariants.Current.TryGet(id, pit->r_GlobalId, out var variant) ?
                    GameEffects.BuildingVariant(variant.Variant.OwnerGuid, variant.Variant.VariantId) :
                    GameEffects.Building(pit->r_BuildingType);
                subject = new EffectSubject(domain, id, pit->r_GlobalId, pit->r_GlobalId, type, pit->r_PlayerIdOwner);
                return true;
            }
            if (domain == EffectDomain.Unit)
            {
                if (!UnitAccess.TryGetById(id, out GameUnit* unit, out _) || unit->r_GlobalId != record.GlobalId ||
                    (int)unit->r_UnitChimp != record.Type || !UnitAccess.IsReallyAlive(unit)) return false;
                var type = UnitCatalog.TryGetLive(id, record.GlobalId, out var mark) ?
                    GameEffects.UnitVariant(mark.OwnerGuid, mark.VariantId) : GameEffects.Unit(unit->r_UnitChimp);
                subject = new EffectSubject(domain, id, record.GlobalId, record.Generation, type, unit->r_ControllableForPlayerId);
            }
            else
            {
                if (!TryBuilding(id, out var b) || b->r_GlobalId != record.GlobalId || b->r_AliveState != AliveState.IsAlive ||
                    b->r_CurrentHealth <= 0 || (int)b->r_BuildingType != record.Type) return false;
                var type = BuildingVariants.Current.TryGet(id, record.GlobalId, out var mark) ?
                    GameEffects.BuildingVariant(mark.Variant.OwnerGuid, mark.Variant.VariantId) : GameEffects.Building(b->r_BuildingType);
                subject = new EffectSubject(domain, id, record.GlobalId, record.Generation, type, b->r_PlayerIdOwner);
            }
            return true;
        }

        private static long Key(EffectSubject s) => HealthRecord.KeyFor(
            s.Domain == EffectDomain.Unit ? HealthObjectKind.Unit : HealthObjectKind.Building, s.Id);

        internal static void RefreshSubject(EffectSubject previous)
        {
            if (CurrentEffects == null || !previous.Type.Valid || previous.Domain == EffectDomain.Player) return;
            CheckBinding(world, previous);
            world.Pending.Add(Key(previous));
        }

        private static void CheckBinding(World state, EffectSubject old)
        {
            if (old.Domain == EffectDomain.Player) return;
            if (TryGetSubject(old.Domain, old.Id, out var live))
            {
                if (!live.SameLife(old) || live.Owner != old.Owner)
                {
                    if (state.Health.TryGetValue(Key(old), out var life) && life.Subject.SameLife(old))
                    {
                        if (live.Generation == old.Generation && live.GlobalId == old.GlobalId) life.Subject = live;
                        else state.Health.Remove(Key(old));
                    }
                    state.Session.Transition(old, live);
                }
                return;
            }
            if (old.Domain == EffectDomain.Unit ? ledger.Units.ContainsKey(old.Id) : ledger.Buildings.ContainsKey(old.Id)) return;
            if (state.Health.TryGetValue(Key(old), out var previous) && previous.Subject.SameLife(old))
                state.Health.Remove(Key(old));
            state.Session.Transition(old, null);
        }

        // Runs after the HP initializer has released its lock. Only reconcile changed contributions
        // and newly applied generations, never sample the world on every simulation tick.
        static partial void EffectsReady()
        {
            var state = world;
            if (state == null) return;
            if (state.BindingsChanged)
            {
                var bound = new List<EffectSubject>();
                foreach (var e in state.Session.Instances)
                {
                    if (e.Target.Individual is EffectSubject target) bound.Add(target);
                    if (e.Source is EffectSubject source && (e.Binding & ~EffectBinding.TargetOwner) != 0) bound.Add(source);
                }
                state.Bindings = bound.Distinct().OrderBy(Key).ToArray();
                state.BindingsChanged = false;
            }
            foreach (var subject in state.Bindings) CheckBinding(state, subject);
            if (state.SpreadDirty)
            {
                FireSpreadNative.Refresh(state.Session);
                state.SpreadDirty = false;
            }
            if (!state.Dirty && state.Pending.Count == 0) return;
            bool all = state.Dirty;
            long[] keys = all ? ledger.Records.Keys.OrderBy(k => k).ToArray() : state.Pending.ToArray();
            state.Pending.Clear();
            state.Dirty = false;
            if (!state.Anchor.HasValue) state.Anchor = Now();
            foreach (var entry in state.Health.ToArray())
            {
                if (all || Array.BinarySearch(keys, entry.Key) >= 0) CheckBinding(state, entry.Value.Subject);
            }
            if (all && state.Shields.Count != 0)
                foreach (var pair in state.Shields.ToArray())
                    if (!ledger.Units.ContainsKey(pair.Value.Subject.Id) &&
                        !TryGetSubject(EffectDomain.Unit, pair.Value.Subject.Id, out _))
                    {
                        ShieldNative.Publish(pair.Value.Subject.Id, 0, 0);
                        state.Shields.Remove(pair.Key);
                    }
            foreach (var key in keys)
            {
                if (!ledger.Records.TryGetValue(key, out var record)) continue;
                var domain = record.Kind == HealthObjectKind.Unit ? EffectDomain.Unit : EffectDomain.Building;
                if (!TryGetSubject(domain, record.Id, out var subject)) continue;
                if (domain == EffectDomain.Unit)
                {
                    RangedTimingNative.Refresh(state.Session, subject, (eChimps)record.Type);
                    MeleeTimingNative.Refresh(state.Session, subject, (eChimps)record.Type);
                    DetectionRangeNative.Refresh(state.Session, subject, (eChimps)record.Type);
                    RunBonusNative.Refresh(state.Session, subject, (eChimps)record.Type);
                    AimNative.Refresh(state.Session, subject, (eChimps)record.Type);
                }
                else Economy.ProductionSpeedNative.Refresh(state.Session, subject, (eStructs)record.Type);
                RefreshShield(state, record, subject);
                RefreshHealth(state, record, subject);
            }
            if (!state.Ready)
            {
                state.Ready = true;
                DamageNative.SetDemand(damageEnabled);
                GameEffects.Publish(state.Session);
            }
        }

        private static void RefreshHealth(World state, HealthRecord record, EffectSubject subject)
        {
            GameUnit* u = null; GameBuilding* b = null;
            int current, maximum;
            if (subject.Domain == EffectDomain.Unit)
            {
                if (!UnitAccess.TryGetById(subject.Id, out u, out _)) return;
                current = checked((int)u->r_CurrentHealth); maximum = checked((int)u->r_MaxHealth);
            }
            else
            {
                if (!TryBuilding(subject.Id, out b)) return;
                current = b->r_CurrentHealth; maximum = b->r_MaxHealth;
            }
            if (current <= 0 || current > maximum) return;
            bool tracked = state.Health.TryGetValue(record.Key, out var life);
            int baseline = tracked ? life.Baseline : maximum;
            if (tracked && maximum != life.Fraction.Maximum && maximum != record.AppliedMaximum) return;
            if (tracked && !state.Ready && record.PolicyApplied && maximum == record.AppliedMaximum) baseline = maximum;
            int desired = state.Session.Evaluate(subject, EffectCatalog.MaximumHealth, baseline);
            if (!tracked && desired == maximum) return;
            int limit = u != null ? (int)HealthArithmetic.UnitMaximum : (int)BuildingLimit(b->r_BuildingType);
            desired = Math.Min(limit, desired);
            if (desired <= 0) return;
            if (u != null && u->r_UnitChimp == eChimps.CHIMP_TYPE_SIEGE_TOWER)
            {
                if (record.ProxyBasis == 0) return;
                desired = (int)HealthArithmetic.SiegeTowerMaximum((uint)desired, record.Basis, record.ProxyBasis,
                    BuildingLimit(eStructs.STRUCT_SIEGE_TOWER), out uint proxy);
                int linked = u->r_LinkedProductionBuildingId;
                if (linked != 0)
                {
                    if (!TryBuilding(linked, out var tower) || !TowerLinksMatch(u, subject.Id, tower, linked) ||
                        tower->r_AliveState != AliveState.IsAlive ||
                        tower->r_CurrentHealth <= 0 || tower->r_MaxHealth == 0)
                    { state.Pending.Add(record.Key); return; }
                    tower->r_CurrentHealth = (short)HealthArithmetic.ScaleCurrent((uint)tower->r_CurrentHealth, tower->r_MaxHealth, proxy);
                    tower->r_MaxHealth = (ushort)proxy;
                }
                // Late deployment schedules another projection through TrackInitialized.
                // Keep the initialization ledger's own proxy target unchanged.
            }
            if (!tracked)
            {
                life = new Life { Subject = subject, Fraction = new EffectHealth(current, maximum), Baseline = baseline };
                state.Health.Add(record.Key, life);
            }
            life.Baseline = baseline;
            if (maximum != life.Fraction.Maximum)
            {
                // Initialization already projected the saved HP. Preserve the exact saved remainder.
                current = life.Fraction.Last;
            }
            int next = life.Fraction.Scale(current, desired);
            if (u != null)
            {
                u->r_CurrentHealth = (uint)next; u->r_MaxHealth = (uint)desired;
                u->r_CurrentHealthPercentage = HealthArithmetic.Percentage((uint)next, (uint)desired);
                u->r_HealthBarBlocks = (uint)(u->r_CurrentHealthPercentage / 10);
            }
            else { b->r_CurrentHealth = (short)next; b->r_MaxHealth = (ushort)desired; }
            if (desired == baseline && !state.Session.Instances.Any(e => e.Value.Equals(EffectCatalog.MaximumHealth) &&
                e.Matches(state.Session.Catalog, subject))) state.Health.Remove(record.Key);
        }

        private static void ReadEffects(VersionedSaveLoad load)
        {
            PendingLoads.Remove(load.MissionSessionId);
            if (load.Status != VersionedSaveLoadStatus.Restored) return;
            using (var buffer = new MemoryStream())
            {
                foreach (var part in Parts)
                    if (load.Entries.TryGetValue(part, out var data)) buffer.Write(data, 0, data.Length);
                if (buffer.Length != 0)
                {
                    if (load.MissionSessionId == 0) throw new InvalidDataException("No owned effect load.");
                    PendingLoads.Add(load.MissionSessionId, DecodeWorld(buffer.ToArray(),
                        load.Source == VersionedSaveLoadSource.MultiplayerSave));
                }
            }
        }
        private static bool WriteEffects(VersionedSaveWriter writer)
        {
            if (world == null) return true;
            var bytes = CaptureWorld();
            for (int i = 0, offset = 0; offset < bytes.Length; i++)
            {
                int length = Math.Min(1024 * 1024, bytes.Length - offset);
                var part = new byte[length];
                Buffer.BlockCopy(bytes, offset, part, 0, length);
                writer.Write(Parts[i], part); offset += length;
            }
            return true;
        }
        private static byte[] CaptureWorld()
        {
            var state = world;
            if (state == null) return Array.Empty<byte>();
            long elapsed = state.Anchor.HasValue && Now() is int tick &&
                SimulationClock.TryGetElapsedTicks(state.Anchor.Value, tick, out int delta) ? delta : -1;
            var effects = state.Session.Capture(elapsed);
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream))
            {
                w.Write(effects.Length); w.Write(effects); w.Write(state.Health.Count);
                foreach (var entry in state.Health.OrderBy(p => p.Key))
                {
                    var life = entry.Value;
                    EffectSession.WriteSubject(w, life.Subject); w.Write(life.Baseline);
                    var hp = life.Fraction;
                    if (TryGetSubject(life.Subject.Domain, life.Subject.Id, out var actual) && life.Subject.SameLife(actual))
                    {
                        int observed = -1;
                        if (actual.Domain == EffectDomain.Unit && UnitAccess.TryGetById(actual.Id, out var unit, out _) &&
                            unit->r_MaxHealth == hp.Maximum) observed = (int)unit->r_CurrentHealth;
                        if (actual.Domain == EffectDomain.Building && TryBuilding(actual.Id, out var building) &&
                            building->r_MaxHealth == hp.Maximum) observed = building->r_CurrentHealth;
                        if (observed >= 0 && observed <= hp.Maximum && observed != hp.Last)
                        {
                            hp = new EffectHealth(hp.Last, hp.Maximum) { Numerator = hp.Numerator, Denominator = hp.Denominator };
                            hp.Scale(observed, hp.Maximum);
                        }
                    }
                    w.Write(hp.Last); w.Write(hp.Maximum);
                    foreach (var number in new[] { hp.Numerator, hp.Denominator })
                    { var data = number.ToByteArray(); w.Write(data.Length); w.Write(data); }
                }
                var shots = state.Shots.Where(x => LiveShot(x.Key, x.Value)).OrderBy(x => x.Key).ToArray();
                w.Write(shots.Length);
                foreach (var pair in shots)
                {
                    var attack = pair.Value.Attack;
                    w.Write(pair.Key); w.Write(pair.Value.Serial); w.Write(attack.ProjectileType.Value);
                    EffectSession.WriteSubject(w, attack.Source);
                    foreach (var number in new[] { attack.Numerator, attack.Denominator })
                    { var data = number.ToByteArray(); w.Write(data.Length); w.Write(data); }
                }
                WriteShields(state, w);
                if (stream.Length > EffectBytes) throw new InvalidDataException("Effects exceed save capacity.");
                return stream.ToArray();
            }
        }
        private static bool LiveShot(int id, Shot shot) =>
            SHCDESE.API.GameProjectileManagerAPI.Instance.TryGetProjectileById(id, out var p) && p != null &&
            p->r_GlobalId == shot.Serial && (int)p->r_ProjectileType == shot.Attack.ProjectileType &&
            (p->r_AliveState == AliveState.IsAlive || p->r_AliveState == AliveState.NeedsInit);

        private static World DecodeWorld(byte[] bytes, bool strict)
        {
            if (bytes.Length == 0)
            {
                if (strict && world != null) throw new InvalidDataException("Missing effect session.");
                return null;
            }
            using (var stream = new MemoryStream(bytes, false))
            using (var r = new BinaryReader(stream))
            {
                int length = r.ReadInt32();
                if (length < 0 || length > EffectBytes || length > stream.Length - stream.Position) throw new InvalidDataException();
                var result = Attach(EffectSession.Prepare(GameEffects.Catalog, r.ReadBytes(length), strict));
                int count = r.ReadInt32();
                if (count < 0 || count > HealthSaveState.MaximumRecords) throw new InvalidDataException();
                for (int i = 0; i < count; i++)
                {
                    var subject = EffectSession.ReadSubject(r) ?? throw new InvalidDataException();
                    var kind = subject.Domain == EffectDomain.Unit ? HealthObjectKind.Unit : HealthObjectKind.Building;
                    int baseline = r.ReadInt32();
                    var hp = new EffectHealth(r.ReadInt32(), r.ReadInt32());
                    hp.Numerator = ReadNumber(r); hp.Denominator = ReadNumber(r);
                    if (baseline < 1 || hp.Numerator < 0 || hp.Denominator < 1 || hp.Numerator > hp.Denominator ||
                        subject.Domain == EffectDomain.Player) throw new InvalidDataException();
                    result.Health.Add(HealthRecord.KeyFor(kind, subject.Id), new Life { Subject = subject, Baseline = baseline, Fraction = hp });
                }
                int shots = r.ReadInt32();
                if (shots < 0 || shots > stream.Length / 20) throw new InvalidDataException();
                for (int i = 0; i < shots; i++)
                {
                    int slot = r.ReadInt32();
                    uint serial = r.ReadUInt32();
                    int type = r.ReadInt32();
                    var source = EffectSession.ReadSubject(r);
                    var n = ReadNumber(r); var d = ReadNumber(r);
                    if (slot <= 0 || serial == 0 || n < 0 || d <= 0 || (source.HasValue && source.Value.Domain != EffectDomain.Unit) ||
                        !SHCDESE.API.GameProjectileManagerAPI.Instance.IsValidId(slot)) throw new InvalidDataException();
                    result.Shots.Add(slot, new Shot { Serial = serial, Attack = new AttackSnapshot(source, HitKind.Projectile, type, n, d) });
                }
                if (stream.Position < stream.Length) ReadShields(result, r);
                if (stream.Position != stream.Length) throw new InvalidDataException();
                return result;
            }
        }
        private static BigInteger ReadNumber(BinaryReader r)
        {
            int length = r.ReadInt32();
            if (length <= 0 || length > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException();
            return new BigInteger(r.ReadBytes(length));
        }
    }
}
