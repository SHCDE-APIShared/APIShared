using APIShared.Modifiers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public class SiegeAmmoTests
    {
        [TestMethod]
        public void PartialGroupAndWholeSingleRespectInventoryAndSignedAmmo()
        {
            void Check(int cost, int shots, int current, int stock, bool group, int add, int debit)
            {
                Assert.AreEqual(add, SiegeAmmo.Portion(cost, shots, current, stock, group, out int actual));
                Assert.AreEqual(debit, actual);
            }
            Check(10, 20, 0, 9, false, 0, 0);
            Check(10, 20, 0, 9, true, 18, 9);
            Check(8, 40, 0, 9, false, 40, 8);
            Check(8, 40, 39, 1, true, 1, 1);
            Check(8, 40, 32766, 1, false, 1, 1);
            Check(0, 40, 0, 0, false, 40, 0);
            Check(0, 40, 32768, 0, false, 0, 0);
            Check(10, 0, 0, 10, true, 0, 0);
            Check(int.MaxValue, int.MaxValue, 0, int.MaxValue, true, short.MaxValue, short.MaxValue);
        }

        [TestMethod]
        public void OnlyUnitTargetsAndNoExtraAxes()
        {
            var catalog = new EffectCatalog();
            var key = new EffectKey("test", "ammo");
            Assert.IsTrue(catalog.TryRegisterEffect(key));
            Assert.IsTrue(catalog.TryRegisterValue(EffectCatalog.SiegeAmmoCost, 1, 0, int.MaxValue));
            var handle = catalog.Start().For(key);
            Assert.IsFalse(handle.TryApply("p", EffectCatalog.SiegeAmmoCost, new EffectTarget(EffectSubject.Player(1)), 2m));
            Assert.IsFalse(handle.TryApply("b", EffectCatalog.SiegeAmmoCost, new EffectTarget(domain: EffectDomain.Building), 2m));
            var target = new EffectTarget(domain: EffectDomain.Unit, owner: 1);
            Assert.IsFalse(handle.TryApply("axis", EffectCatalog.SiegeAmmoCost,
                target.WithContext(new EffectContext(EffectAxis.Trade, EffectContext.Buy)), 2m));
            Assert.IsTrue(handle.TryApply("u", EffectCatalog.SiegeAmmoCost, target, 0m));
        }
    }
}
