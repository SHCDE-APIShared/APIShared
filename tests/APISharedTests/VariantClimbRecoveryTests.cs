using System.Linq;
using APIShared.Pathfinding;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APISharedTests
{
    [TestClass]
    public sealed unsafe class VariantClimbRecoveryTests
    {
        private static GameUnit Climber(eChimps type, bool descending = false, int progress = 0) => new GameUnit
        {
            r_UnitChimp = type, r_AIState = VariantClimbRecovery.Climbing, r_InterestingTodo1 = 1, r_Direction = (Dircs)3,
            N000000FE = 0x10, r_SpriteAnimationGroup = 0x379, r_AnimationFrame = 5000,
            N000000BE = (uint)progress | (descending ? 0x10000u : 0)
        };

        [TestMethod]
        public void ClimbShowsOneWalkingCyclePerRung()
        {
            uint[] up = Enumerable.Range(0, 96).Select(i => VariantClimbRecovery.WalkingImage(3, i, false)).ToArray();
            Assert.AreEqual(4u, up[0]);
            Assert.AreEqual(4u + 14 * 8, up[95]);
            CollectionAssert.AreEqual(up.Reverse().ToArray(), Enumerable.Range(0, 96).Select(i => VariantClimbRecovery.WalkingImage(3, i, true)).ToArray());
            // Values outside a rung never leave the 16 pictures of the direction.
            Assert.AreEqual(4u, VariantClimbRecovery.WalkingImage(3, -1, false));
            Assert.AreEqual(4u + 14 * 8, VariantClimbRecovery.WalkingImage(3, 200, false));
        }

        [TestMethod]
        public void OnlyAuditedClimbersAreRedrawn()
        {
            GameUnit pikeman = Climber(eChimps.CHIMP_TYPE_PIKEMAN, true, 6);
            VariantClimbRecovery.Correct(&pikeman);
            Assert.AreEqual(0u, pikeman.N000000FE);
            Assert.AreEqual(1u, pikeman.r_SpriteAnimationGroup);
            Assert.AreEqual(3u + 1 + 14 * 8, pikeman.r_AnimationFrame);

            foreach (eChimps type in new[] { eChimps.CHIMP_TYPE_ARCHER, eChimps.CHIMP_TYPE_BEDOUIN_SKIRMISHER, eChimps.CHIMP_TYPE_KNIGHT })
            {
                GameUnit unit = Climber(type);
                VariantClimbRecovery.Correct(&unit);
                Assert.AreEqual(5000u, unit.r_AnimationFrame, type.ToString());
                Assert.AreEqual(0x379u, unit.r_SpriteAnimationGroup, type.ToString());
            }

            GameUnit finished = Climber(eChimps.CHIMP_TYPE_PIKEMAN);
            finished.r_InterestingTodo1 = 0;
            VariantClimbRecovery.Correct(&finished);
            Assert.AreEqual(5000u, finished.r_AnimationFrame);

            // The tick that steps off the ladder keeps its handler's picture for one frame unless it is redrawn.
            finished.N000000FE = 0;
            VariantClimbRecovery.Correct(&finished, climbed: true);
            Assert.AreEqual(1u, finished.r_SpriteAnimationGroup);
            GameUnit pushed = Climber(eChimps.CHIMP_TYPE_PIKEMAN);
            pushed.N000000FE = 0;
            pushed.r_AIState = VariantClimbRecovery.Falling;
            VariantClimbRecovery.Correct(&pushed, climbed: true);
            Assert.AreEqual(5000u, pushed.r_AnimationFrame);
        }

        [TestMethod]
        public void AnInstalledLadderKeepsItsPicture()
        {
            GameUnit ladder = Climber(eChimps.CHIMP_TYPE_LADDERMAN);
            VariantClimbRecovery.Correct(&ladder);
            Assert.AreEqual(4u, ladder.r_AnimationFrame);

            ladder = Climber(eChimps.CHIMP_TYPE_LADDERMAN);
            ladder.r_AIState = 3;
            VariantClimbRecovery.Correct(&ladder);
            Assert.AreEqual(5000u, ladder.r_AnimationFrame);
        }

        [TestMethod]
        public void FallIsRedirectedOnlyWhereTheHandlerLacksIt()
        {
            foreach (var (type, expected) in new[]
            {
                (eChimps.CHIMP_TYPE_ARAB_BOW, VariantClimbRecovery.Falling), (eChimps.CHIMP_TYPE_ARAB_SLAVE, VariantClimbRecovery.Falling),
                (eChimps.CHIMP_TYPE_ARAB_ASSASIN, VariantClimbRecovery.Falling), (eChimps.CHIMP_TYPE_PIKEMAN, VariantClimbRecovery.FallenFromLadder),
                (eChimps.CHIMP_TYPE_ARCHER, VariantClimbRecovery.FallenFromLadder)
            })
            {
                GameUnit unit = Climber(type);
                unit.r_AIState = VariantClimbRecovery.FallenFromLadder;
                VariantClimbRecovery.Correct(&unit);
                Assert.AreEqual(expected, unit.r_AIState, type.ToString());
                Assert.AreEqual(5000u, unit.r_AnimationFrame, type.ToString());
            }
        }

    }
}
