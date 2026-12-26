using System;
using System.Runtime.InteropServices;
using APIShared.Economy;
using APIShared.Modifiers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.X64.Assembly;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass]
    public sealed unsafe class ProductionSpeedTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Advance(int slot, int elapsed, byte* building);

        [TestMethod]
        public void NativeRatePreservesIdentityAndDistributesFractionalIntervals()
        {
            var rows = stackalloc ProductionSpeedNative.Row[2];
            ulong table = (ulong)rows;
            byte* b = stackalloc byte[0x340];
            new Span<byte>(b, 0x340).Clear();
            *(uint*)(b + 0x134) = 77;
            *(ushort*)(b + 0x132) = 2;
            *(eStructs*)(b + 0x12E) = eStructs.STRUCT_BAKERS_WORKSHOP;
            rows[1] = new ProductionSpeedNative.Row { Global = 77, Type = eStructs.STRUCT_BAKERS_WORKSHOP, Owner = 2 };
            using (var probe = ExecutableFunction.Create(a =>
            {
                a.mov(eax, ecx);
                ProductionSpeedNative.Compare(a, table);
                a.setge(al); a.movzx(eax, al); a.ret();
            }))
            {
                var advance = Marshal.GetDelegateForFunctionPointer<Advance>(probe.EntryPoint);
                foreach (int interval in new[] { 0, 1, 3, 4, 6, 40, int.MaxValue })
                foreach (int rate in new[] { 1, 500, 1000, 1100, 1500, 2000, 65535 })
                {
                    *(int*)(b + 0x6C) = interval;
                    rows[1].Rate = rate;
                    for (int f = 0; f < 128; f++)
                    {
                        *(ushort*)(b + 0x7C) = (ushort)f;
                        long Deadline(long frame) => (frame * Math.Max(1, interval) * 1000 + rate / 2) / rate;
                        int step = (int)Math.Max(1L, Math.Min(int.MaxValue, Deadline(f + 1) - Deadline(f)));
                        Assert.AreEqual(0, advance(1, step - 1, b), $"interval={interval}, rate={rate}, frame={f}");
                        Assert.AreEqual(1, advance(1, step, b));
                    }
                }
                *(int*)(b + 0x6C) = 4;
                rows[1].Rate = 2000;
                Assert.AreEqual(0, advance(4000, 2, b));
                Assert.AreEqual(1, advance(1, 2, b));
                rows[1].Owner = 1;
                Assert.AreEqual(0, advance(1, 2, b));
                rows[1].Owner = 2;
                rows[1].Global++;
                Assert.AreEqual(0, advance(1, 2, b));
                rows[1].Global--;
                rows[1].Type = eStructs.STRUCT_HUNTERS_HUT;
                Assert.AreEqual(0, advance(1, 2, b));
            }
        }

        [TestMethod]
        public void NativeChecksumDistinguishesElapsedTimeOnlyForLivingWorkshops()
        {
            using (var probe = ExecutableFunction.Create(a =>
            {
                a.push(rsi); a.mov(rsi, r8);
                ProductionSpeedNative.FoldElapsed(a);
                a.mov(eax, edx); a.pop(rsi); a.ret();
            }))
            {
                var checksum = Marshal.GetDelegateForFunctionPointer<Advance>(probe.EntryPoint);
                GameBuilding b = default;
                byte* cursor = (byte*)&b + 0x10;
                b.r_BuildingType = eStructs.STRUCT_HUNTERS_HUT;
                b.r_TimeSpentInProductionTotal2 = 4;
                Assert.AreEqual(7, checksum(0, 7, cursor));
                b.r_AliveState = AliveState.IsAlive;
                int first = checksum(0, 7, cursor);
                Assert.AreNotEqual(7, first);
                b.r_TimeSpentInProductionTotal1++;
                Assert.AreNotEqual(first, checksum(0, 7, cursor));
                b.r_TimeSpentInProductionTotal2++;
                Assert.AreEqual(first, checksum(0, 7, cursor));
                b.r_BuildingType = eStructs.STRUCT_HOVEL;
                Assert.AreEqual(7, checksum(0, 7, cursor));
            }
        }

        [TestMethod]
        public void ProductionSpeedComposesIndependentlyOfOutput()
        {
            var key = EffectCatalog.ProductionSpeed;
            var catalog = new EffectCatalog();
            var provider = new EffectKey("test", "work");
            var variant = new EffectKey("test", "variant");
            var category = new EffectKey("test", "workshops");
            Assert.IsTrue(catalog.TryRegisterCategory(category, true));
            Assert.IsTrue(catalog.TryAssign(provider, category, variant, true));
            Assert.IsTrue(catalog.TryRegisterEffect(provider));
            Assert.IsTrue(catalog.TryRegisterValue(key, 1, 1, ushort.MaxValue));
            Assert.IsTrue(catalog.TryRegisterValue(EffectCatalog.Production, 1, 0, int.MaxValue));
            var s = catalog.Start();
            var h = s.For(provider);
            var b = new EffectSubject(EffectDomain.Building, 1, 1, 1, variant, 1);
            Assert.IsFalse(h.TryApply("pause", key, new EffectTarget(b), 0m));
            Assert.IsFalse(h.TryApply("bad", key, new EffectTarget(domain: EffectDomain.Unit), 2m));
            Assert.IsTrue(h.TryApply("one", key, new EffectTarget(owner: 1), 2m));
            Assert.IsTrue(h.TryApply("two", key, new EffectTarget(categories: new[] { category }), .75m));
            Assert.AreEqual(1500, s.Evaluate(b, key, 1000));
            Assert.AreEqual(8, s.Evaluate(b, EffectCatalog.Production, 8));
            var restored = EffectSession.Prepare(catalog, s.Capture(), true);
            Assert.AreEqual(1500, restored.Evaluate(b, key, 1000));
            Assert.IsTrue(restored.For(provider).TryRemove("one"));
            Assert.AreEqual(750, restored.Evaluate(b, key, 1000));
        }
    }
}
