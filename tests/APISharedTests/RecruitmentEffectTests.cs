using System;
using APIShared;
using APIShared.Recruitment;
using SHCDESE.Interop;
using APIShared.Modifiers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public unsafe class RecruitmentEffectTests
    {
        [TestMethod]
        public void MonthlyCreditKeepsDonationsAndOtherPlayersAndBoundsIncreases()
        {
            var catalog = new EffectCatalog();
            var key = new EffectKey("test", "tax");
            Assert.IsTrue(catalog.TryRegisterEffect(key));
            Assert.IsTrue(catalog.TryRegisterValue(EffectCatalog.TaxIncome, 1, 0, int.MaxValue));
            var session = catalog.Start();
            Assert.IsTrue(session.For(key).TryApply("a", EffectCatalog.TaxIncome,
                new EffectTarget(EffectSubject.Player(2)), 1.5m));
            Assert.AreEqual(15, GameplayEffects.Credit(session, 2, 10, 0));
            Assert.AreEqual(10, GameplayEffects.Credit(session, 1, 10, 0));
            Assert.AreEqual(-10, GameplayEffects.Credit(session, 2, -10, 100));
            Assert.AreEqual(12, GameplayEffects.Credit(session, 2, 10, int.MaxValue - 12));
        }

        [TestMethod]
        public void HudDoesNotWrapAnExpensiveNeighbourIntoAnAffordablePrice()
        {
            Assert.IsFalse(RecruitmentGoldUi.Affordable(int.MaxValue, 2, int.MaxValue));
            Assert.IsTrue(RecruitmentGoldUi.Affordable(6, 3, 18));
            Assert.IsFalse(RecruitmentGoldUi.Affordable(6, 3, 17));
        }

        [TestMethod]
        public void NativeVariantScopeMatchesPayerCarrierAndClearsAfterThrow()
        {
            var order = new VariantOrder("test", "archer", false, (int)eChimps.CHIMP_TYPE_ARCHER);
            Assert.IsTrue(VariantOrders.TryPurchase(order, 2, q => !q.UsesRecruitmentGold &&
                VariantOrders.RecruitmentFor(2, order.NativeType) == null));
            try
            {
                VariantOrders.TryPurchaseRecruitment(order, 2, q =>
                {
                    Assert.IsTrue(q.UsesRecruitmentGold);
                    Assert.AreSame(order, VariantOrders.RecruitmentFor(2, order.NativeType));
                    Assert.IsNull(VariantOrders.RecruitmentFor(1, order.NativeType));
                    Assert.IsNull(VariantOrders.RecruitmentFor(2, (int)eChimps.CHIMP_TYPE_KNIGHT));
                    throw new InvalidOperationException();
                });
                Assert.Fail();
            }
            catch (InvalidOperationException) { }
            Assert.IsNull(VariantOrders.RecruitmentFor(2, order.NativeType));
        }
    }
}
