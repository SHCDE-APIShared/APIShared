using APIShared.Health;
using APIShared.Modifiers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class DiseaseDurationTests
    {
        [TestMethod]
        public void SourceOnlyUsesPermanentDurationAndInvalidatesAcrossEdits()
        {
            var key = EffectCatalog.DiseaseDuration;
            var catalog = new EffectCatalog();
            var provider = new EffectKey("test", "plague");
            Assert.IsTrue(catalog.TryRegisterEffect(provider));
            Assert.IsTrue(catalog.TryRegisterValue(key, 1, 1, DiseaseDurationNative.Maximum));
            var s = catalog.Start();
            var h = s.For(provider);
            var p = new EffectTarget(EffectSubject.Player(1));
            Assert.IsFalse(h.TryApply("bad", key, new EffectTarget(domain: EffectDomain.Unit), 1m));
            Assert.IsFalse(h.TryApply("bad", key, p.WithContext(new EffectContext(EffectAxis.Opponent, provider)), 1m));
            Assert.IsTrue(h.TryApply("one", key, p, .5m));
            Assert.AreEqual(800, DiseaseDurationNative.Evaluate(s, 1, 1600));
            Assert.AreEqual(400, DiseaseDurationNative.Evaluate(s, 1, 800));
            Assert.AreEqual(800, DiseaseDurationNative.Evaluate(s, 0, 800));
            Assert.AreEqual(800, DiseaseDurationNative.Evaluate(s, 2, 800));
            Assert.IsTrue(h.TryApply("two", key, new EffectTarget(owner: 1), 100m));
            Assert.AreEqual(32764, DiseaseDurationNative.Evaluate(s, 1, 800));
            Assert.IsTrue(h.TryUpdate("two", 3m));
            var restored = EffectSession.Prepare(catalog, s.Capture(), true);
            Assert.AreEqual(1200, DiseaseDurationNative.Evaluate(restored, 1, 800));
            Assert.IsTrue(restored.For(provider).TryRemove("one"));
            Assert.AreEqual(2400, DiseaseDurationNative.Evaluate(restored, 1, 800));
            Assert.IsTrue(restored.For(provider).TryUpdate("two", 0m));
            Assert.AreEqual(1, DiseaseDurationNative.Evaluate(restored, 1, 800));
            Assert.IsTrue(restored.For(provider).TryRemove("two"));
            Assert.AreEqual(800, DiseaseDurationNative.Evaluate(restored, 1, 800));
        }
    }
}
