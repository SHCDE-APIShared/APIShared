using System;
using System.Runtime.InteropServices;
using APIShared.Health;
using APIShared.Modifiers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.X64.Assembly;
using SHCDESE.API;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass]
    public sealed class FireProtectionTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Attempt(int player);

        [TestMethod]
        public void OnlyWaterCallsReplaceSavedAx()
        {
            Attempt duration = id => id + 3000;
            ulong callback = (ulong)Marshal.GetFunctionPointerForDelegate(duration).ToInt64();
            using (var probe = ExecutableFunction.Create(a =>
            {
                a.push(rcx); a.sub(rsp, 0x58);
                a.mov(edx, 17); a.mov(eax, 2000);
                FireProtectionNative.EmitDuration(a, 0, callback);
                a.add(rsp, 0x60); a.ret();
            }))
            {
                var attempt = Marshal.GetDelegateForFunctionPointer<Attempt>(probe.EntryPoint);
                Assert.AreEqual(3017, attempt(FireProtectionNative.Direct + 5));
                Assert.AreEqual(3017, attempt(FireProtectionNative.Linked + 5));
                Assert.AreEqual(2000, attempt(0xC6611));
                Assert.AreEqual(2000, attempt(0));
            }
            GC.KeepAlive(duration);
        }

        [TestMethod]
        public void ProtectionTargetsBuildingsAndClampsAfterStacking()
        {
            var key = EffectCatalog.FireProtection;
            var c = new EffectCatalog();
            var provider = new EffectKey("test", "water");
            Assert.IsTrue(c.TryRegisterEffect(provider));
            Assert.IsTrue(c.TryRegisterValue(key, 1, 0, ushort.MaxValue));
            var s = c.Start();
            var h = s.For(provider);
            var b = new EffectSubject(EffectDomain.Building, 1, 1, 1, provider, 1);
            Assert.IsFalse(h.TryApply("bad", key, new EffectTarget(EffectSubject.Player(1)), 0m));
            Assert.IsFalse(h.TryApply("bad", key, new EffectTarget(domain: EffectDomain.Unit), 1m));
            Assert.IsTrue(h.TryApply("long", key, new EffectTarget(owner: 1), 40m));
            Assert.IsTrue(h.TryApply("short", key, new EffectTarget(b), .25m));
            Assert.AreEqual(20000, s.Evaluate(b, key, 2000));
            var restored = EffectSession.Prepare(c, s.Capture(), true);
            Assert.AreEqual(20000, restored.Evaluate(b, key, 2000));
            Assert.IsTrue(restored.For(provider).TryRemove("short"));
            Assert.AreEqual(65535, restored.Evaluate(b, key, 2000));
            Assert.IsTrue(restored.For(provider).TryUpdate("long", 0m));
            Assert.AreEqual(0, restored.Evaluate(b, key, 2000));
        }
    }
}
