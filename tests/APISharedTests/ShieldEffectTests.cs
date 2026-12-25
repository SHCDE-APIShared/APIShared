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
    public sealed class ShieldEffectTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Invoke(int input);

        [TestMethod]
        public unsafe void ConversionAndShieldSpriteUsePermanentValueAndLiveGeneration()
        {
            long* table = stackalloc long[2];
            table[0] = 1;
            table[1] = (17L << 32) | 20000;
            ushort permanent = 30000;
            uint global = 17;
            ulong image = (ulong)(&permanent) - 0x1801DD;
            ulong rows = (ulong)table, unit = (ulong)(&global) - 0x67E8AF0;
            var conversion = NativeInlineStub.Decode(ShieldNative.Bytes[0], 0x195DD9, "Conversion");
            var hud = NativeInlineStub.Decode(ShieldNative.Bytes[1], 0x1A1A72, "HUD");
            using (var convert = ExecutableFunction.Create(a =>
            {
                a.push(rsi); a.xor(esi, esi);
                ShieldNative.EmitBody(a, conversion, 0, image, rows);
                a.movzx(eax, ax); a.pop(rsi); a.ret();
            }))
            using (var draw = ExecutableFunction.Create(a =>
            {
                a.push(rdi); a.push(rbp); a.push(r13); a.sub(rsp, 128);
                a.mov(rdi, unit); a.xor(ebp, ebp); a.mov(r13d, 1); a.mov(eax, ecx);
                ShieldNative.EmitBody(a, hud, 1, image, rows);
                a.mov(eax, edx); a.add(rsp, 128); a.pop(r13); a.pop(rbp); a.pop(rdi); a.ret();
            }))
            {
                var spawn = Marshal.GetDelegateForFunctionPointer<Invoke>(convert.EntryPoint);
                var sprite = Marshal.GetDelegateForFunctionPointer<Invoke>(draw.EntryPoint);
                int type = (int)eChimps.CHIMP_TYPE_BEDOUIN_DEMOLISHER;
                Assert.AreEqual(30000, spawn(type));
                Assert.AreEqual(0, spawn((int)eChimps.CHIMP_TYPE_ARCHER));
                Assert.AreEqual(4, sprite(9999));
                Assert.AreEqual(5, sprite(10000));
                Assert.AreEqual(10, sprite(65535));
                global = 18;
                Assert.AreEqual(3, sprite(10000));
                table[0] = 0;
                Assert.AreEqual(40000, spawn(type));
                Assert.AreEqual(2, sprite(10000));
            }
        }

        [TestMethod]
        public void ShieldFactorsValidateDomainOwnerAndCapOnlyAfterComposition()
        {
            var catalog = new EffectCatalog();
            var provider = new EffectKey("test", "shield");
            var variant = new EffectKey("test", "special");
            var key = EffectCatalog.MaximumShieldHealth;
            var carrier = new EffectSubject(EffectDomain.Unit, 10, 10, 1, variant, 2);
            var other = new EffectSubject(EffectDomain.Unit, 12, 12, 1, variant, 3);
            Assert.IsTrue(catalog.TryRegisterEffect(provider));
            Assert.IsTrue(catalog.TryRegisterValue(key, 1, 1, ushort.MaxValue));
            var session = catalog.Start();
            var handle = session.For(provider);
            Assert.IsFalse(handle.TryApply("wrong", key, new EffectTarget(EffectSubject.Player(2)), 2m));
            Assert.IsFalse(handle.TryApply("zero", key, new EffectTarget(carrier), 0m));
            Assert.IsTrue(handle.TryApply("individual", key, new EffectTarget(carrier), 2m));
            Assert.IsTrue(handle.TryApply("group", key, new EffectTarget(domain: EffectDomain.Unit, type: variant, owner: 2), .5m));
            Assert.AreEqual(40000, session.Evaluate(carrier, key, 40000));
            Assert.AreEqual(40000, session.Evaluate(other, key, 40000));
            Assert.IsTrue(handle.TryRemove("group"));
            Assert.AreEqual(65535, session.Evaluate(carrier, key, 40000));
            Assert.IsTrue(handle.TryRemove("individual"));
            Assert.AreEqual(40000, session.Evaluate(carrier, key, 40000));
        }
    }
}
