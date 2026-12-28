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
    public sealed class MeleeTimingTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void Run(IntPtr manager);

        [TestMethod]
        public unsafe void NativePulsesMatchIndependentClockAndStopAfterIdentityOrLifeChanges()
        {
            byte* data = stackalloc byte[0x1800];
            new Span<byte>(data, 0x1800).Clear();
            byte* actor = data + 0x490, target = actor + 0x490;
            byte* rows = stackalloc byte[32];
            int slot = 1;
            ulong table = (ulong)rows, current = (ulong)&slot;
            *(int*)(actor + 0x6F0) = *(int*)(rows + 16) = 101;
            *(ushort*)(actor + 0x6E6) = *(ushort*)(rows + 20) = (ushort)eChimps.CHIMP_TYPE_SWORDSMAN;
            *(ushort*)(actor + 0x6EE) = *(ushort*)(rows + 22) = 1;
            *(int*)(actor + 0x998) = *(int*)(target + 0x6F0) = 102;
            *(ushort*)(actor + 0x996) = 2;
            *(ushort*)(actor + 0x6E4) = *(ushort*)(target + 0x6E4) = 2;
            *(int*)(actor + 0xA20) = *(int*)(target + 0xA20) = 100;

            // Mock the damage entry. Check Win64 arguments and destroy volatile registers.
            using (var hit = ExecutableFunction.Create(a =>
            {
                var invalid = a.CreateLabel();
                a.cmp(edx, 1); a.jne(invalid);
                a.cmp(r8d, 2); a.jne(invalid);
                a.test(r9d, r9d); a.jne(invalid);
                a.inc(__dword_ptr[rcx]);
                a.mov(r10d, __dword_ptr[rcx + 8]);
                var stable = a.CreateLabel();
                a.test(r10d, r10d); a.je(stable);
                a.inc(__byte_ptr[rcx + r10 + 0x490]);
                a.mov(__dword_ptr[rcx + 8], 0);
                a.Label(ref stable);
                a.mov(eax, __dword_ptr[rcx + 4]);
                a.mov(__qword_ptr[rsp + 8], rax);
                a.mov(__qword_ptr[rsp + 32], rax);
                a.xor(edx, edx); a.xor(r8d, r8d); a.xor(r10, r10); a.xor(r11, r11);
                a.ret();
                a.Label(ref invalid);
                a.mov(__dword_ptr[rcx], -1); a.mov(eax, 1); a.ret();
            }))
            using (var probe = ExecutableFunction.Create(a =>
            {
                a.push(rsi); a.push(rdi); a.sub(rsp, 40);
                a.mov(rsi, rcx); a.mov(edi, 0x490);
                MeleeTimingNative.EmitBody(a, table, current, (ulong)hit.EntryPoint.ToInt64());
                a.add(rsp, 40); a.pop(rdi); a.pop(rsi); a.ret();
            }))
            {
                var run = Marshal.GetDelegateForFunctionPointer<Run>(probe.EntryPoint);
                foreach (int rate in new[] { 1, 333, 500, 1000, 1500, 3751, 8000 })
                {
                    *(int*)(rows + 24) = rate / 1000;
                    *(int*)(rows + 28) = rate % 1000;
                    for (long tick = uint.MaxValue - 999; tick <= uint.MaxValue; ++tick)
                    {
                        *(uint*)(actor + 0x698) = (uint)tick;
                        *(int*)data = 0;
                        run((IntPtr)data);
                        Assert.AreEqual((int)(((tick + 1) * rate) / 1000 - tick * rate / 1000), *(int*)data);
                    }
                }
                foreach (int offset in new[] { 0x6F0, 0x6EE, 0x6E6, 0x8F8, 0x998, 0x490 + 0x6F0,
                    0x490 + 0x8F8, 0x490 + 0x6EE, 0x490 + 0x6E4 })
                {
                    *(int*)(data + 8) = offset;
                    *(int*)data = 0;
                    run((IntPtr)data);
                    Assert.AreEqual(1, *(int*)data, offset.ToString("X"));
                    actor[offset]--;
                }
                *(int*)(data + 4) = 1;
                *(int*)data = 0;
                run((IntPtr)data);
                Assert.AreEqual(1, *(int*)data);
            }
        }
    }
}
