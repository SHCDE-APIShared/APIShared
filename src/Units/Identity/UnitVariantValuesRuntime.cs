using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Internal;
using BepInEx.Logging;
using R3;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Units;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Units
{
    // Applies variant type rows to marked units. Projectile damage: the Script Extender's OnUnitTakeProjectileDamageEx (Pre)
    // carries the final damage (0x19307E, after every native modifier) with victim and projectile; the variant's value is applied
    // as a ratio against the carrier's native table entry, so native modifiers and other subscribers' multipliers still hold.
    // Speed, attack range (with projectile flight) and pathfinding type are applied by their native owners
    // (UnitVariantSpeedNative, UnitVariantRangeNative, UnitVariantPathNative).
    internal static unsafe class UnitVariantValuesRuntime
    {
        // Native per-victim-type damage tables (Int32[90]), read in 0x192750: arrow 0x192BDA, javelin 0x192C4E,
        // sling 0x192C8A, bolt (every other non-siege projectile) 0x192C94.
        internal const int ArrowRva = 0x322990, SlingRva = 0x322B00, BoltRva = 0x322C70, JavelinRva = 0x322DE0, Rows = 90;
        private static long module;
        private static string unavailable = "Unit variant values are not initialised.";
        private static readonly object Gate = new object();
        private static Dictionary<(string, string), UnitVariantValues> rows = new Dictionary<(string, string), UnitVariantValues>();
        private static readonly Dictionary<(string, string), UnitVariantDefinition> definitions = new Dictionary<(string, string), UnitVariantDefinition>();
        private static IDisposable projectiles;
        private static ManualLogSource log;
        private static CrusaderLibraryLoadContext loadContext;
        private static string nativeHash;
        private static readonly Dictionary<Action<CrusaderLibraryLoadContext, string, ManualLogSource>, string> installations =
            new Dictionary<Action<CrusaderLibraryLoadContext, string, ManualLogSource>, string>();
        internal static long Applied;

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            UnitVariantVoices.Configure(logger);
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
            { unavailable = "Unit variant values need the supported CrusaderDE.dll."; return; }
            if (context.Memory.Length < JavelinRva + Rows * sizeof(int)) { unavailable = "Native damage tables are outside the module view."; return; }
            module = context.ModuleHandle.ToInt64();
            loadContext = context;
            nativeHash = hash;
            unavailable = null;
        }

        internal static void EnableLordFiles()
        {
            bool recruitReady = EnsureInstalled(UnitVariantRecruitNative.Install, out _);
            bool lordFilesReady = EnsureInstalled(UnitVariantLordFiles.Initialize, out _);
            if (recruitReady && lordFilesReady)
                EnsureInstalled(AiMilitary.Native.AiRaidAdmissionNative.InstallVariantGuards, out _);
        }

        internal static bool EnsureInstalled(Action<CrusaderLibraryLoadContext, string, ManualLogSource> install, out string reason)
        {
            if (!UnityMainThreadDispatch.IsMainThread || !NativeInlinePatchWindow.IsOpen ||
                MissionLifecycleService.NativeWorld != null)
            { reason = "The first use of a native variant capability must be registered on Unity before the first mission."; return false; }
            if (loadContext == null) { reason = unavailable; return false; }
            if (installations.TryGetValue(install, out reason)) return reason.Length == 0;
            try { install(loadContext, nativeHash, log); reason = string.Empty; }
            catch (Exception error)
            {
                reason = "Variant initialization failed: " + error.Message;
                NativeApiLog.Error(log, reason);
            }
            installations.Add(install, reason);
            return reason.Length == 0;
        }

        internal static bool Set(UnitVariantDefinition definition, UnitVariantValues values, out string reason)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            if (!values.Validate(out reason)) return false;
            if (MissionLifecycleService.NativeWorld != null &&
                (EngineMonitor.Current == null || !Monitor.IsEntered(EngineMonitor.Current)))
            { reason = "Replacing active variant values requires the engine monitor."; return false; }
            lock (Gate)
            {
                if (unavailable != null) { reason = unavailable; return false; }
                if (values.Speed.HasValue && !UnitVariantSpeedNative.IsReady &&
                    !EnsureInstalled(UnitVariantSpeedNative.Install, out reason)) return false;
                if (values.HasRecruitment && !UnitVariantRecruitNative.IsReady)
                { reason = "AI variant recruitment executors are unavailable."; return false; }
                if (values.RecruitBuilding != null && definition.NativeType >= UnitVariantRecruitment.FirstEuropean &&
                    definition.NativeType <= UnitVariantRecruitment.LastEuropean && !UnitVariantRecruitSpawnNative.IsReady &&
                    !EnsureInstalled(UnitVariantRecruitSpawnNative.Install, out reason)) return false;
                if (values.AttackRange.HasValue && !UnitVariantRangeNative.IsReady &&
                    !EnsureInstalled(UnitVariantRangeNative.Install, out reason)) return false;
                if ((values.PathfindingAs.HasValue || values.CanClimbLadders.HasValue) && !UnitVariantPathNative.IsReady &&
                    !EnsureInstalled(UnitVariantPathNative.Install, out reason)) return false;
                if (values.CanClimbLadders == true &&
                    !UnitVariantPathNative.AdmitsLadders(definition.NativeType, values.PathfindingAs, out reason)) return false;
                var next = new Dictionary<(string, string), UnitVariantValues>(rows);
                if (values.IsEmpty) next.Remove((definition.Owner, definition.Id));
                else next[(definition.Owner, definition.Id)] = values.Copy();
                Volatile.Write(ref rows, next);
                bool anySpeed = false, anyVoice = false, anyBuilding = false;
                foreach (UnitVariantValues row in next.Values)
                {
                    if (row.Speed.HasValue) anySpeed = true;
                    if (row.VoiceBank != null) anyVoice = true;
                    if (row.RecruitBuilding != null) anyBuilding = true;
                }
                UnitVariantSpeedNative.AnySpeed = anySpeed;
                UnitVariantRecruitSpawnNative.AnyRecruitBuilding = anyBuilding;
                UnitVariantVoices.Publish(anyVoice);
                definitions[(definition.Owner, definition.Id)] = definition;
                var ranges = new List<(UnitVariantDefinition, int)>();
                foreach (var row in next)
                    if (row.Value.AttackRange.HasValue) ranges.Add((definitions[row.Key], row.Value.AttackRange.Value));
                UnitVariantRangeNative.Publish(ranges.ToArray());
                var paths = new List<(UnitVariantDefinition, UnitVariantValues)>();
                foreach (var row in next)
                    if (row.Value.PathfindingAs.HasValue || row.Value.CanClimbLadders.HasValue) paths.Add((definitions[row.Key], row.Value));
                UnitVariantPathNative.Publish(paths.ToArray());
                if (projectiles == null && next.Count > 0)
                    projectiles = UnitR3EventHooks.OnUnitTakeProjectileDamageEx.Observable.Subscribe(OnProjectile);
            }
            if (MissionLifecycleService.NativeWorld != null)
            {
                UnitVariantPathNative.Refresh();
                UnitVariantRangeNative.Refresh();
            }
            reason = string.Empty; return true;
        }

        internal static int? SpeedOf(string owner, string id) =>
            Volatile.Read(ref rows).TryGetValue((owner, id), out UnitVariantValues v) ? v.Speed : null;

        // The stored row itself (never mutated after publication); callers must not change it.
        internal static UnitVariantValues Row(string owner, string id) =>
            Volatile.Read(ref rows).TryGetValue((owner, id), out UnitVariantValues v) ? v : null;

        internal static UnitVariantValues Get(string owner, string id) =>
            Volatile.Read(ref rows).TryGetValue((owner, id), out UnitVariantValues v) ? v.Copy() : null;

        internal static bool TryDamageRatio(int victim, ProjectileType type, out int replacement, out int baseline)
        {
            replacement = baseline = 0;
            var map = Volatile.Read(ref rows);
            if (map.Count == 0) return false;
            if (!UnitAccess.TryGetById(victim, out GameUnit* unit, out _) || unit == null) return false;
            if (!UnitIdentityRuntime.Instance.TryGetAny(victim, unit->r_GlobalId, out UnitIdentitySnapshot identity)) return false;
            if (!map.TryGetValue((identity.OwnerGuid, identity.VariantId), out UnitVariantValues values)) return false;
            int rva; int? wanted;
            switch (type)
            {
                case ProjectileType.ArcherArrow: rva = ArrowRva; wanted = values.ArrowDamageTaken; break;
                case ProjectileType.SlingerStone: rva = SlingRva; wanted = values.SlingDamageTaken; break;
                case ProjectileType.BedouinLance: rva = JavelinRva; wanted = values.JavelinDamageTaken; break;
                case ProjectileType.CatapultRocks:
                case ProjectileType.TrebutchetRocks:
                case ProjectileType.MangongelRocks:
                case ProjectileType.BallistaBolt:
                case ProjectileType.Cow: return false; // siege: hard-coded native branch, not a table
                default: rva = BoltRva; wanted = values.BoltDamageTaken; break;
            }
            if (!wanted.HasValue) return false;
            int carrier = identity.NativeType;
            if (carrier < 0 || carrier >= Rows) return false;
            baseline = *(int*)(module + rva + carrier * sizeof(int));
            replacement = wanted.Value;
            return true;
        }

        private static void OnProjectile(UnitTakeDamageByProjectileExEventArgs args)
        {
            try
            {
                if (args == null || args.Phase != EventHookPhase.Pre || args.Damage <= 0) return;
                int victim = args.AttackedUnitId;
                if (Health.HealthRuntime.HandlesVariant(victim)) return;
                if (!GameProjectileManagerAPI.Instance.TryGetProjectileById(args.ProjectileId, out GameProjectile* projectile) || projectile == null) return;
                if (!TryDamageRatio(victim, projectile->r_ProjectileType, out int wanted, out int native)) return;
                long damage = native > 0 ? (long)args.Damage * wanted / native : wanted;
                args.Damage = (int)Math.Max(0, Math.Min(int.MaxValue, damage));
                Interlocked.Increment(ref Applied);
            }
            catch (Exception error)
            {
                RuntimeHealth.Failure(log, "unit-variant-values/projectile", false, "Variant projectile damage failed: " + error.Message);
            }
        }
    }
}
