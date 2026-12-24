using System;
using System.Collections.Generic;
using APIShared.Internal;
using APIShared.Simulation;
using APIShared.Units;
using BepInEx.Logging;
using R3;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using NativePathing = SHCDESE.API.GamePathingManagerAPI;
using ValidatedTables = APIShared.ScriptExtenderReplacements.GamePathingManagerAPI;

namespace APIShared.Pathfinding
{
    /// <summary>Lets further foot soldiers use ladders and keeps their climb and fall valid.</summary>
    /// <remarks>The game permits only archers, spearmen, macemen and Bedouin skirmishers. Other types have no climbing
    /// pictures, and some have no state for a fall from a removed ladder. For the audited types below this service shows
    /// the walking cycle on the ladder, or a mod's own pictures through <see cref="GetClimbPicture"/>, and redirects the missing fall state. Ladder ownership rules stay the game's.</remarks>
    public static unsafe class LadderClimbers
    {
        internal const ushort Climbing = 0x68, LadderPushed = 0x6C, Dying = 0x6E, FallenFromLadder = 0x70, Falling = 0x72;
        internal const int WalkingGroup = 1, WalkingFrames = 16, TicksPerRung = 96,
            ClimbFrames = 12, Directions = 8;

        private static readonly HashSet<eChimps> Audited = new HashSet<eChimps>
        {
            eChimps.CHIMP_TYPE_XBOWMAN, eChimps.CHIMP_TYPE_PIKEMAN, eChimps.CHIMP_TYPE_SWORDSMAN,
            eChimps.CHIMP_TYPE_ENGINEER, eChimps.CHIMP_TYPE_MONK, eChimps.CHIMP_TYPE_ARAB_BOW,
            eChimps.CHIMP_TYPE_ARAB_SLAVE, eChimps.CHIMP_TYPE_ARAB_SLINGER, eChimps.CHIMP_TYPE_ARAB_SWORDSMAN,
            eChimps.CHIMP_TYPE_ARAB_GRENADIER, eChimps.CHIMP_TYPE_BEDOUIN_HEALER, eChimps.CHIMP_TYPE_BEDOUIN_EUNUCH,
            eChimps.CHIMP_TYPE_BEDOUIN_AMBUSHER, eChimps.CHIMP_TYPE_BEDOUIN_SAPPER, eChimps.CHIMP_TYPE_BEDOUIN_DEMOLISHER,
            eChimps.CHIMP_TYPE_LADDERMAN
        };
        private static readonly HashSet<eChimps> Native = new HashSet<eChimps>
        {
            eChimps.CHIMP_TYPE_ARCHER, eChimps.CHIMP_TYPE_SPEARMAN, eChimps.CHIMP_TYPE_MACEMAN, eChimps.CHIMP_TYPE_BEDOUIN_SKIRMISHER
        };

        private static readonly HashSet<eChimps> allowed = new HashSet<eChimps>();
        private static NativeCallRegistration<LadderClimbTick, NativeCommandResult> climb;
        private static IDisposable missionStarts;
        private static ManualLogSource log;
        private static long module;
        private static string unavailable = "Additional ladder climbers are not initialised.";
        private static volatile bool active;
        private static bool ticksRegistered;
        private static volatile bool reconcile = true;

        /// <summary>Permits a type to use ladders for the rest of the process. There is no withdrawal.</summary>
        /// <remarks>Call on Unity after APIShared's native startup and before the first mission, with the same types on
        /// every multiplayer peer. Accepts crossbowmen, pikemen, swordsmen, engineers, monks, Arabian archers, slaves,
        /// slingers, Arabian swordsmen, fire throwers, healers, eunuchs, ambushers, sappers, demolishers and laddermen.
        /// Laddermen may otherwise not enter walls at all, so their permission also opens walls and towers to them.
        /// Pathfinding extends the ladder order to walls behind other ladders; the game alone finds no place there.
        /// Other types are refused with a reason. Units already present on a loaded map or save are updated on the
        /// mission's first simulation tick. AI players use the permission too.</remarks>
        /// <param name="ownerGuid">Your stable mod GUID, for diagnostics.</param>
        /// <param name="type">The native unit type.</param>
        /// <param name="reason">Empty on success; otherwise why the type was refused.</param>
        public static bool TryAllowType(string ownerGuid, eChimps type, out string reason)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid)) { reason = "An owner GUID is required."; return false; }
            if (!Audited.Contains(type)) { reason = type + " has no audited ladder presentation."; return false; }
            if (!UnityMainThreadDispatch.IsMainThread || !NativeInlinePatchWindow.IsOpen)
            { reason = "Permit ladder climbers on Unity before the first mission."; return false; }
            if (!TryActivate(out reason) || !TryObserveMissions(out reason)) return false;

            var tables = ValidatedTables.Instance;
            if (type == eChimps.CHIMP_TYPE_LADDERMAN && !TryOpenWalls(tables, type))
            { reason = "Walls could not be opened to " + type + "."; return false; }
            if (!tables.SetUnitTypeCanUsePathConnectionClass(type, PathConnectionClass.LadderClimb, true) ||
                !UnitPathTraits.CanTypeUseConnection(type, PathConnectionClass.LadderClimb))
            { reason = "The ladder permission of " + type + " could not be written."; return false; }
            // The component search leaves ladders out for units whose own mode is zero. New units copy this table.
            *ModeOf(type) = (int)PathConnectionQueryMode.IncludeAll;
            if (allowed.Add(type)) NativeApiLog.Info(log, "Ladders permitted for " + type + " by " + ownerGuid + ".");
            reason = string.Empty;
            return true;
        }

        // The Large search avoids walls, and 0xDCD60 rejects each step onto one.
        private static bool TryOpenWalls(ValidatedTables tables, eChimps type) =>
            NativePathing.Instance?.SetUnitTypeNextTileSurfaceValidationBypass(type, true) == true &&
            tables.SetUnitTypePathfindingProfile(type, PathfindingProfile.Default);

        internal static bool HasClimbPresentation(eChimps type) => Native.Contains(type) || Audited.Contains(type);

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase) ||
                context.Memory.Length < UnitVariantPathNative.LadderModeRva + UnitVariantPathNative.Types * sizeof(int))
            { unavailable = "Additional ladder climbers need the audited native image."; throw new InvalidOperationException(unavailable); }
            // Before every other participant: a replacement such as a ladder without a native slot completes the
            // tick itself, and the result needs correcting in both cases.
            if (!NativeLadderLifecycle.ClimbTick.TryRegister(APISharedPlugin.PluginGuid, "ladder-climbers", Tick,
                    out climb, out string reason, -1000))
            { unavailable = "Additional ladder climbers are unavailable: " + reason; throw new InvalidOperationException(unavailable); }
            module = context.ModuleHandle.ToInt64();
            unavailable = null;
        }

        /// <summary>Starts correcting climbs. Idempotent; the first call must come from Unity.</summary>
        internal static bool TryActivate(out string reason)
        {
            reason = unavailable;
            if (reason != null) return false;
            if (!active) { climb.SetEnabled(true); active = true; }
            reason = string.Empty;
            return true;
        }

        private static bool TryObserveMissions(out string reason)
        {
            reason = string.Empty;
            if (missionStarts == null) missionStarts = MissionEvents.Initialization.Subscribe(_ => reconcile = true);
            if (ticksRegistered) return true;
            // Before the variant table (-989), which remembers the carrier's own mode.
            ticksRegistered = SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid, "ladder-climbers/modes",
                _ => ReconcileModes(), out reason, -995);
            return ticksRegistered;
        }

        // Maps and saves store each unit's mode, so theirs can predate the permission.
        private static void ReconcileModes()
        {
            if (!reconcile) return;
            reconcile = false;
            foreach (int id in UnitAccess.GetAllReallyAliveUnits())
                if (UnitAccess.TryGetById(id, out GameUnit* unit, out _) && allowed.Contains(unit->r_UnitChimp) &&
                    unit->r_PathConnectionMode == (ushort)PathConnectionQueryMode.ExcludeLadderClimb)
                    unit->r_PathConnectionMode = (ushort)PathConnectionQueryMode.IncludeAll;
        }

        private static int* ModeOf(eChimps type) =>
            (int*)(module + UnitVariantPathNative.LadderModeRva + (int)type * sizeof(int));

        private static NativeCommandResult Tick(LadderClimbTick request,
            NativeCallRegistration<LadderClimbTick, NativeCommandResult> next)
        {
            bool climbed = UnitAccess.TryGetById(request.UnitId, out GameUnit* unit, out _) && IsClimbing(unit);
            var result = next.Continue(request);
            if (UnitAccess.TryGetById(request.UnitId, out unit, out _)) Correct(unit, climbed);
            return result;
        }

        private static bool IsClimbing(GameUnit* unit) => unit->r_AIState == Climbing && unit->r_InterestingTodo1 == 1;

        /// <param name="unit">The unit after its climb tick.</param>
        /// <param name="climbed">Whether it was on the ladder before this tick.</param>
        internal static void Correct(GameUnit* unit, bool climbed = false)
        {
            eChimps type = unit->r_UnitChimp;
            if (unit->r_AIState == FallenFromLadder)
            {
                // These handlers have no branch for 0x70 and would leave a dead unit standing.
                if (type == eChimps.CHIMP_TYPE_ARAB_BOW || type == eChimps.CHIMP_TYPE_ARAB_SLAVE ||
                    type == eChimps.CHIMP_TYPE_ARAB_ASSASIN)
                    unit->r_AIState = Falling;
                return;
            }
            if (!Audited.Contains(type)) return;
            // The tick that leaves the ladder still shows the picture its handler chose for state 0x68.
            bool leaving = climbed && unit->N000000FE == 0 && unit->r_AIState != Falling && unit->r_AIState != Dying &&
                unit->r_AIState != LadderPushed;
            if (!IsClimbing(unit) && !leaving) return;

            // Image mode 0 keeps this frame; the walking states restore their own mode and group afterwards.
            unit->N000000FE = 0;
            unit->r_SpriteAnimationGroup = WalkingGroup;
            unit->r_AnimationFrame = WalkingImage((short)unit->r_Direction, unchecked((short)unit->N000000BE),
                unchecked((short)(unit->N000000BE >> 16)) == 1);
        }

        // One walking cycle per rung in the game's twelve climbing steps, played backwards on the way down.
        internal static uint WalkingImage(int direction, int progress, bool descending)
        {
            int step = Math.Max(0, Math.Min(TicksPerRung - 1, progress)) * ClimbFrames / TicksPerRung;
            if (descending) step = ClimbFrames - 1 - step;
            return (uint)(direction + WalkingGroup + step * WalkingFrames / ClimbFrames * Directions);
        }

        /// <summary>Finds the climbing picture that belongs to a drawn unit, for own climbing graphics.</summary>
        /// <remarks>Use it as the selector of <see cref="APIShared.Presentation.UnitPictures"/>. Number the pictures like
        /// the game's: eight directions for each of twelve steps up a rung, so number = step * 8 + direction + 1 with both
        /// counted from 0. The way down plays the same pictures backwards. Unity main thread.</remarks>
        /// <param name="unitId">The unit's one-based game ID.</param>
        /// <param name="image">The one-based image the game drew for it.</param>
        /// <returns>1 to 96, or 0 when the unit is not on a ladder or already has the game's climbing pictures.</returns>
        public static int GetClimbPicture(int unitId, int image) =>
            UnitAccess.TryGetById(unitId, out GameUnit* unit, out _) && Audited.Contains(unit->r_UnitChimp) && IsClimbing(unit)
                ? ClimbPictureOf(image) : 0;

        internal static int ClimbPictureOf(int image)
        {
            int index = image - WalkingGroup, frame = index / Directions;
            if (index < 0 || frame >= WalkingFrames) return 0;
            for (int step = 0; step < ClimbFrames; step++)
                if (step * WalkingFrames / ClimbFrames == frame) return step * Directions + index % Directions + 1;
            return 0;
        }
    }
}
