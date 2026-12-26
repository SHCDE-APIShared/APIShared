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
    public sealed class AimTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Roll(IntPtr shooter, int residue, int penalty);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private unsafe delegate void Scatter(IntPtr shooter, int* coordinates);

        [TestMethod]
        public unsafe void NativeAimUsesLiveShooterAndKeepsPenaltyDistinctFromProbability()
        {
            byte* data = stackalloc byte[0x1000];
            new Span<byte>(data, 0x1000).Clear();
            byte* unit = data + 0x490;
            ulong manager = (ulong)data, table = (ulong)data + 0x50;
            byte* row = data + 0x60;
            *(int*)row = *(int*)(unit + 0x6F0) = 123;
            *(ushort*)(row + 4) = *(ushort*)(unit + 0x6E6) = (ushort)eChimps.CHIMP_TYPE_ARCHER;
            *(ushort*)(row + 6) = *(ushort*)(unit + 0x6EE) = 2;
            using (var probe = ExecutableFunction.Create(a =>
            {
                a.push(rbx); a.push(rdi); a.mov(rbx, rcx); a.mov(edi, r8d);
                AimNative.CompareRoll(a, manager, table);
                a.setl(al); a.movzx(eax, al); a.imul(edi, edi, 2); a.add(eax, edi);
                a.pop(rdi); a.pop(rbx); a.ret();
            }))
            using (var offsets = ExecutableFunction.Create(a =>
            {
                a.push(rbp); a.push(rsi); a.sub(rsp, 0x60);
                a.mov(rbp, rcx); a.mov(rsi, rdx);
                a.mov(r8d, __dword_ptr[rsi]); a.mov(r9d, __dword_ptr[rsi + 4]);
                a.mov(r11d, __dword_ptr[rsi + 8]); a.mov(__dword_ptr[rsp + 0x50], 50);
                AimNative.ScaleGround(a, manager, table);
                a.mov(__dword_ptr[rsi], r8d); a.mov(__dword_ptr[rsi + 4], r9d);
                a.mov(__dword_ptr[rsi + 8], r11d);
                a.add(rsp, 0x60); a.pop(rsi); a.pop(rbp); a.ret();
            }))
            {
                var roll = Marshal.GetDelegateForFunctionPointer<Roll>(probe.EntryPoint);
                var scatter = Marshal.GetDelegateForFunctionPointer<Scatter>(offsets.EntryPoint);
                foreach (int factor in new[] { 0, 333, 500, 1000, 1500, 2000, 65535 })
                foreach (int penalty in new[] { 1, 10, 40, 100, 160, 280 })
                {
                    *(int*)(row + 8) = factor;
                    int count = 300 - Math.Min(300, (int)Math.Round((300 - penalty) * factor / 1000m, MidpointRounding.AwayFromZero));
                    for (int i = 0; i < 300; ++i)
                        Assert.AreEqual(penalty * 2 + (i < count ? 1 : 0), roll((IntPtr)unit, i, penalty));
                }
                int* coords = stackalloc int[3];
                foreach (int factor in new[] { 0, 1, 333, 500, 999, 1000 })
                {
                    *(int*)(row + 12) = factor;
                    coords[0] = -31; coords[1] = 23; coords[2] = 8;
                    scatter((IntPtr)unit, coords);
                    int Scale(int n) => (int)Math.Round(n * factor / 1000m, MidpointRounding.AwayFromZero);
                    Assert.AreEqual(Scale(-31), coords[0]);
                    Assert.AreEqual(Scale(23), coords[1]);
                    Assert.AreEqual(50 + Scale(-42), coords[2]);
                }
                *(int*)(row + 8) = 0;
                foreach (int offset in new[] { 0x6F0, 0x6E6, 0x6EE })
                {
                    unit[offset]++;
                    Assert.AreEqual(80, roll((IntPtr)unit, 42, 40));
                    unit[offset]--;
                }
                Assert.AreEqual(80, roll((IntPtr)(unit + 1), 42, 40));
            }
        }
    }
}
