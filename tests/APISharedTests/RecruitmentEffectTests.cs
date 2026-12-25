using System;
using APIShared.Units;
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
        public void AdjustedAdmissionRestoresGoldEvenOnRefusalOrException()
        {
            int* wallet = stackalloc int[1];
            IntPtr address = (IntPtr)wallet;
            int Execute(IntPtr manager, int type, int building, int player, int check)
            {
                int* balance = (int*)address;
                if (*balance < 20) return 0;
                if (check == 0) *balance -= 20;
                return 1;
            }
            int Call(int check, int shift) => UnitVariantRecruitment.WithPriceAdjustment(
                Execute, IntPtr.Zero, 0, 0, 2, check, (int*)address, shift);
            *wallet = 10;
            Assert.AreEqual(1, Call(1, 10));
            Assert.AreEqual(10, *wallet);
            Assert.AreEqual(1, Call(0, 10));
            Assert.AreEqual(0, *wallet);
            *wallet = 29;
            Assert.AreEqual(0, Call(0, -10));
            Assert.AreEqual(29, *wallet);
            *wallet = 30;
            Assert.AreEqual(1, Call(0, -10));
            Assert.AreEqual(0, *wallet);
            *wallet = 29;
            try
            {
                UnitVariantRecruitment.WithPriceAdjustment((m,t,b,p,c) => throw new InvalidOperationException(),
                    IntPtr.Zero, 0, 0, 2, 0, wallet, 10);
                Assert.Fail();
            }
            catch (InvalidOperationException) { }
            Assert.AreEqual(29, *wallet);
        }
    }
}
