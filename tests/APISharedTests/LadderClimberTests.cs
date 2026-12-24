using System.Linq;
using APIShared.Pathfinding;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APISharedTests
{
    [TestClass]
    public sealed unsafe class LadderClimberTests
    {
        private static GameUnit Climber(eChimps type, bool descending = false, int progress = 0) => new GameUnit
        {
            r_UnitChimp = type, r_AIState = LadderClimbers.Climbing, r_InterestingTodo1 = 1, r_Direction = (Dircs)3,
            N000000FE = 0x10, r_SpriteAnimationGroup = 0x379, r_AnimationFrame = 5000,
            N000000BE = (uint)progress | (descending ? 0x10000u : 0)
        };

        [TestMethod]
        public void ClimbShowsOneWalkingCyclePerRung()
        {
            uint[] up = Enumerable.Range(0, 96).Select(i => LadderClimbers.WalkingImage(3, i, false)).ToArray();
            Assert.AreEqual(4u, up[0]);
            Assert.AreEqual(4u + 14 * 8, up[95]);
            // The game changes its own climbing picture every eighth update.
            CollectionAssert.AreEqual(Enumerable.Range(0, 96).Select(i => i / 8 * 8 + 3 + 1).ToArray(),
                up.Select(image => LadderClimbers.ClimbPictureOf((int)image)).ToArray());
            CollectionAssert.AreEqual(up.Reverse().ToArray(), Enumerable.Range(0, 96).Select(i => LadderClimbers.WalkingImage(3, i, true)).ToArray());
            // Values outside a rung never leave the 16 pictures of the direction.
            Assert.AreEqual(4u, LadderClimbers.WalkingImage(3, -1, false));
            Assert.AreEqual(4u + 14 * 8, LadderClimbers.WalkingImage(3, 200, false));
            foreach (int other in new[] { -5, 0, 4 + 3 * 8, 129, 900 }) Assert.AreEqual(0, LadderClimbers.ClimbPictureOf(other), other.ToString());
        }

        [TestMethod]
        public void OnlyAuditedClimbersAreRedrawn()
        {
            GameUnit pikeman = Climber(eChimps.CHIMP_TYPE_PIKEMAN, true, 6);
            LadderClimbers.Correct(&pikeman);
            Assert.AreEqual(0u, pikeman.N000000FE);
            Assert.AreEqual(1u, pikeman.r_SpriteAnimationGroup);
            Assert.AreEqual(3u + 1 + 14 * 8, pikeman.r_AnimationFrame);

            foreach (eChimps type in new[] { eChimps.CHIMP_TYPE_ARCHER, eChimps.CHIMP_TYPE_BEDOUIN_SKIRMISHER, eChimps.CHIMP_TYPE_KNIGHT })
            {
                GameUnit unit = Climber(type);
                LadderClimbers.Correct(&unit);
                Assert.AreEqual(5000u, unit.r_AnimationFrame, type.ToString());
                Assert.AreEqual(0x379u, unit.r_SpriteAnimationGroup, type.ToString());
            }

            GameUnit finished = Climber(eChimps.CHIMP_TYPE_PIKEMAN);
            finished.r_InterestingTodo1 = 0;
            LadderClimbers.Correct(&finished);
            Assert.AreEqual(5000u, finished.r_AnimationFrame);

            // The tick that steps off the ladder keeps its handler's picture for one frame unless it is redrawn.
            finished.N000000FE = 0;
            LadderClimbers.Correct(&finished, climbed: true);
            Assert.AreEqual(1u, finished.r_SpriteAnimationGroup);
            GameUnit pushed = Climber(eChimps.CHIMP_TYPE_PIKEMAN);
            pushed.N000000FE = 0;
            pushed.r_AIState = LadderClimbers.Falling;
            LadderClimbers.Correct(&pushed, climbed: true);
            Assert.AreEqual(5000u, pushed.r_AnimationFrame);
        }

        [TestMethod]
        public void AnInstalledLadderKeepsItsPicture()
        {
            GameUnit ladder = Climber(eChimps.CHIMP_TYPE_LADDERMAN);
            LadderClimbers.Correct(&ladder);
            Assert.AreEqual(4u, ladder.r_AnimationFrame);

            ladder = Climber(eChimps.CHIMP_TYPE_LADDERMAN);
            ladder.r_AIState = 3;
            LadderClimbers.Correct(&ladder);
            Assert.AreEqual(5000u, ladder.r_AnimationFrame);
        }

        [TestMethod]
        public void FallIsRedirectedOnlyWhereTheHandlerLacksIt()
        {
            foreach (var (type, expected) in new[]
            {
                (eChimps.CHIMP_TYPE_ARAB_BOW, LadderClimbers.Falling), (eChimps.CHIMP_TYPE_ARAB_SLAVE, LadderClimbers.Falling),
                (eChimps.CHIMP_TYPE_ARAB_ASSASIN, LadderClimbers.Falling), (eChimps.CHIMP_TYPE_PIKEMAN, LadderClimbers.FallenFromLadder),
                (eChimps.CHIMP_TYPE_ARCHER, LadderClimbers.FallenFromLadder)
            })
            {
                GameUnit unit = Climber(type);
                unit.r_AIState = LadderClimbers.FallenFromLadder;
                LadderClimbers.Correct(&unit);
                Assert.AreEqual(expected, unit.r_AIState, type.ToString());
                Assert.AreEqual(5000u, unit.r_AnimationFrame, type.ToString());
            }
        }

        [TestMethod]
        public void AssassinsMountedUnitsAndTheLordAreRefused()
        {
            foreach (eChimps type in new[] { eChimps.CHIMP_TYPE_ARAB_ASSASIN, eChimps.CHIMP_TYPE_KNIGHT, eChimps.CHIMP_TYPE_ARAB_HORSEMAN,
                eChimps.CHIMP_TYPE_BEDOUIN_CAMEL_LANCER, eChimps.CHIMP_TYPE_BEDOUIN_HEAVY_CAMEL, eChimps.CHIMP_TYPE_LORD, eChimps.CHIMP_TYPE_SIEGE_TOWER })
            {
                Assert.IsFalse(LadderClimbers.TryAllowType("Test", type, out string reason));
                StringAssert.Contains(reason, "no audited ladder presentation");
                Assert.IsFalse(LadderClimbers.HasClimbPresentation(type));
            }
        }
    }
}
