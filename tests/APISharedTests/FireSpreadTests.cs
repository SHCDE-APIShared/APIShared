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
    public sealed class FireSpreadTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Attempt(int player);

        [TestMethod]
        public unsafe void SpreadSamplesHighBitsAndLeavesNeutralPlayersAlone()
        {
            int* retained = stackalloc int[GamePlayerManagerAPI.MAX_PLAYERS + 1];
            ushort* stream = stackalloc ushort[2];
            ulong table = (ulong)retained, random = (ulong)stream;
            using (var probe = ExecutableFunction.Create(a =>
            {
                var allow = a.CreateLabel();
                FireSpreadNative.Gate(a, table, random, allow);
                a.xor(eax, eax); a.ret();
                a.Label(ref allow); a.mov(eax, 1); a.ret();
            }))
            {
                var attempt = Marshal.GetDelegateForFunctionPointer<Attempt>(probe.EntryPoint);
                retained[2] = FireSpreadNative.Buckets;
                foreach (int limit in new[] { 0, 1, 128, 256, 511, 512 })
                {
                    retained[1] = limit;
                    int count = 0;
                    for (int seed = 0; seed <= 32767; seed++)
                    {
                        stream[1] = (ushort)seed;
                        int result = attempt(1);
                        Assert.AreEqual(seed / 64 < limit ? 1 : 0, result);
                        count += result;
                    }
                    Assert.AreEqual(limit * 64, count);
                    foreach (int owner in new[] { -1, 0, 2, GamePlayerManagerAPI.MAX_PLAYERS + 1 })
                        Assert.AreEqual(1, attempt(owner));
                }
            }
        }

        [TestMethod]
        public void SpreadOnlySelectsPlayersAndCapsTheCombinedProduct()
        {
            var key = EffectCatalog.FireSpread;
            var c = new EffectCatalog();
            var provider = new EffectKey("test", "spread");
            Assert.IsTrue(c.TryRegisterEffect(provider));
            Assert.IsTrue(c.TryRegisterValue(key, 1, 0, FireSpreadNative.Basis));
            var s = c.Start();
            var h = s.For(provider);
            var p = EffectSubject.Player(1);
            Assert.IsFalse(h.TryApply("bad", key, new EffectTarget(domain: EffectDomain.Unit), 0m));
            Assert.IsFalse(h.TryApply("bad", key, new EffectTarget(p).WithContext(
                new EffectContext(EffectAxis.Opponent, provider)), 0m));
            Assert.IsTrue(h.TryApply("rain", key, new EffectTarget(p), .25m));
            Assert.IsTrue(h.TryApply("wind", key, new EffectTarget(owner: 1), 2m));
            Assert.AreEqual(500, s.Evaluate(p, key, 1000));
            Assert.AreEqual(1000, s.Evaluate(EffectSubject.Player(2), key, 1000));
            var restored = EffectSession.Prepare(c, s.Capture(), true);
            Assert.AreEqual(500, restored.Evaluate(p, key, 1000));
            Assert.IsTrue(restored.For(provider).TryRemove("rain"));
            Assert.AreEqual(1000, restored.Evaluate(p, key, 1000));
        }
    }
}
