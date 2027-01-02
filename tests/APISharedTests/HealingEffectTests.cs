using APIShared.Modifiers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class HealingEffectTests
    {
        [TestMethod]
        public void HealingCombinesBothOwnersBeforeRoundingAndCapsAtMissingHealth()
        {
            var catalog = new EffectCatalog();
            var provider = new EffectKey("test", "heal");
            var variant = new EffectKey("test", "special-healer");
            var source = new EffectSubject(EffectDomain.Unit, 10, 10, 1, variant, 2);
            var target = new EffectSubject(EffectDomain.Unit, 11, 11, 1, new EffectKey("test", "patient"), 3);
            Assert.IsTrue(catalog.TryRegisterEffect(provider));
            Assert.IsTrue(catalog.TryRegisterValue(EffectCatalog.HealingGiven, 1, 0, int.MaxValue));
            Assert.IsTrue(catalog.TryRegisterValue(EffectCatalog.HealingReceived, 1, 0, int.MaxValue));
            var session = catalog.Start();
            var handle = session.For(provider);
            Assert.IsFalse(handle.TryApply("wrong", EffectCatalog.HealingGiven, new EffectTarget(EffectSubject.Player(2)), 2m));
            Assert.IsTrue(handle.TryApply("giver", EffectCatalog.HealingGiven,
                new EffectTarget(domain: EffectDomain.Unit, owner: 2, type: variant), .5m));
            Assert.IsTrue(handle.TryApply("patient", EffectCatalog.HealingReceived, new EffectTarget(target), 2m));
            Assert.AreEqual(3, HealingEffects.Resolve(session, source, target, 3, 10));
            Assert.AreEqual(1, HealingEffects.Resolve(session, source, target, 3, 1));
            Assert.AreEqual(3, HealingEffects.Resolve(session, target, source, 3, 10));
            Assert.IsTrue(handle.TryRemove("giver"));
            Assert.AreEqual(6, HealingEffects.Resolve(session, source, target, 3, 10));
            Assert.IsTrue(handle.TryUpdate("patient", 0m));
            Assert.AreEqual(0, HealingEffects.Resolve(session, source, target, 3, 10));
            Assert.IsTrue(handle.TryRemove("patient"));
            Assert.AreEqual(3, HealingEffects.Resolve(session, source, target, 3, 10));
        }
    }
}
