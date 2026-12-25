using System;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.Modifiers;
using APIShared.Units;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.X64.Assembly;
using SHCDESE.Interop;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass]
    public sealed class RangedTimingTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Deadline(long slot, long sentinel, IntPtr unit);

        [TestMethod]
        public unsafe void NativeDeadlineRequiresTheSameFiringGenerationOwnerAndUnmodifiedBase()
        {
            byte* data = stackalloc byte[0xA00];
            var unit = (IntPtr)data;
            byte* rows = stackalloc byte[32];
            ulong table = (ulong)rows;
            var code = NativeInlineStub.Decode(RangedTimingNative.Bytes, RangedTimingNative.Rva, "Animation deadline");
            using (var probe = ExecutableFunction.Create(a =>
            {
                a.mov(rax, rcx);
                RangedTimingNative.EmitBody(a, code, table);
                a.cmp(rdx, 71);
                var done = a.CreateLabel();
                a.je(done);
                a.mov(eax, -1);
                a.Label(ref done);
                a.ret();
            }))
            {
                var get = Marshal.GetDelegateForFunctionPointer<Deadline>(probe.EntryPoint);
                *(int*)(data + 0x694) = 127;
                *(int*)(data + 0x69C) = 2;
                *(ushort*)(data + 0x918) = *(ushort*)(data + 0x91C) = 6;
                *(int*)(data + 0x6F0) = *(int*)(rows + 16) = 999;
                *(ushort*)(data + 0x6E6) = *(ushort*)(rows + 20) = (ushort)eChimps.CHIMP_TYPE_ARCHER;
                *(ushort*)(data + 0x6EE) = *(ushort*)(rows + 22) = 1;
                *(int*)(rows + 24) = 5;
                Assert.AreEqual(132, get(1, 71, unit));
                *(int*)(rows + 24) = 0;
                Assert.AreEqual(127, get(1, 71, unit));
                Assert.AreEqual(129, get(10000, 71, unit));
                foreach (int offset in new[] { 0x918, 0x91C, 0x6F0, 0x6E6, 0x6EE })
                {
                    data[offset]++;
                    Assert.AreEqual(129, get(1, 71, unit), offset.ToString("X"));
                    data[offset]--;
                }
                *(int*)(data + 0x69C) = 4;
                Assert.AreEqual(131, get(1, 71, unit));
            }
        }

        [TestMethod]
        public void FrameIntervalsComposeBeforeRoundingAndRejectZeroOrForeignDomains()
        {
            var catalog = new EffectCatalog();
            var provider = new EffectKey("test", "archery");
            var key = EffectCatalog.RangedAttackFrameInterval;
            var type = new EffectKey("test", "variant");
            var archer = new EffectSubject(EffectDomain.Unit, 1, 7, 2, type, 3);
            var other = new EffectSubject(EffectDomain.Unit, 2, 8, 3, type, 4);
            Assert.IsTrue(catalog.TryRegisterEffect(provider));
            Assert.IsTrue(catalog.TryRegisterValue(key, 1, 1, ushort.MaxValue));
            var session = catalog.Start();
            var handle = session.For(provider);
            Assert.IsFalse(handle.TryApply("zero", key, new EffectTarget(archer), 0m));
            Assert.IsFalse(handle.TryApply("foreign", key, new EffectTarget(EffectSubject.Player(3)), 2m));
            Assert.IsTrue(handle.TryApply("unit", key, new EffectTarget(archer), .5m));
            Assert.IsTrue(handle.TryApply("group", key, new EffectTarget(domain: EffectDomain.Unit, type: type, owner: 3), 2m));
            Assert.AreEqual(3, session.Evaluate(archer, key, 3));
            Assert.AreEqual(3, session.Evaluate(other, key, 3));
            Assert.IsTrue(handle.TryRemove("group"));
            Assert.AreEqual(2, session.Evaluate(archer, key, 3));
            Assert.IsTrue(handle.TryUpdate("unit", .01m));
            Assert.AreEqual(1, session.Evaluate(archer, key, 3));
            Assert.IsTrue(handle.TryRemove("unit"));
            Assert.AreEqual(3, session.Evaluate(archer, key, 3));
            Assert.IsFalse(RangedTimingNative.Supports(eChimps.CHIMP_TYPE_SWORDSMAN));
            Assert.IsFalse(RangedTimingNative.Supports(eChimps.CHIMP_TYPE_ARAB_SLINGER));
        }
    }
}
