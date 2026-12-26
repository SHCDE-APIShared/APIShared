using System;
using System.Collections.Generic;
using APIShared.Units;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Pathfinding
{
    // PathfindingAs can put a carrier without native climb frames on a ladder.
    // This observer never grants a connection or changes a type's permissions.
    internal static unsafe class VariantClimbRecovery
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
        private static NativeCallRegistration<LadderClimbTick, NativeCommandResult> climb;

        internal static void Initialize()
        {
            if (!NativeLadderLifecycle.ClimbTick.TryRegister(APISharedPlugin.PluginGuid, "variant-climb", Tick,
                    out climb, out string reason, -1000))
                throw new InvalidOperationException(reason);
        }

        internal static void Enable() => climb?.SetEnabled(true);

        private static NativeCommandResult Tick(LadderClimbTick request,
            NativeCallRegistration<LadderClimbTick, NativeCommandResult> next)
        {
            if (!UnitAccess.TryGetById(request.UnitId, out GameUnit* unit, out _) || !IsClimbing(unit) ||
                !UnitVariantPathNative.TryGetEffectiveType(unit->r_GlobalId, out _, out _))
                return next.Continue(request);
            uint identity = unit->r_GlobalId;
            var result = next.Continue(request);
            if (UnitAccess.TryGetById(request.UnitId, out unit, out _) && unit->r_GlobalId == identity)
                Correct(unit, true);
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

    }
}
