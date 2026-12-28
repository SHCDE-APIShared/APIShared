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
    public sealed class DetectionRangeTests
    {
        internal static readonly byte[] Crew = NativeInlineStub.Hex("000000010101010101010101010101010101010000000001010101010101010101010101010100");

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Run(IntPtr manager, IntPtr observer, int distance, long slot);

        [TestMethod]
        public unsafe void ProjectionPreservesCombatDistanceAndNativeEligibility()
        {
            byte* data = stackalloc byte[0xC00];
            new Span<byte>(data, 0xC00).Clear();
            int* best = (int*)(data + 0x1C);
            byte* row = data + 0x50;
            ulong table = (ulong)(row - 16);
            *(int*)data = *(int*)(data + 0x6F0) = *(int*)row = 123;
            *(ushort*)(data + 0x6E6) = *(ushort*)(row + 4) = (ushort)eChimps.CHIMP_TYPE_SWORDSMAN;
            *(ushort*)(data + 0x6EE) = *(ushort*)(row + 6) = 2;
            *(ushort*)(data + 0x8FC) = 1;
            fixed (byte* crew = Crew)
            {
                ulong lookup = (ulong)crew;
                using (var probe = ExecutableFunction.Create(a =>
                {
                    a.push(rsi); a.push(rbx);
                    a.mov(rsi, rcx); a.mov(rbx, rcx); a.mov(r10, rdx);
                    a.mov(ecx, r8d); a.mov(r11, r9);
                    var skip = a.CreateLabel();
                    DetectionRangeNative.EmitBody(a, table, lookup, skip);
                    a.mov(ecx, -1); // unmodified path
                    a.Label(ref skip);
                    a.mov(eax, ecx); a.pop(rbx); a.pop(rsi); a.ret();
                }))
                {
                    var run = Marshal.GetDelegateForFunctionPointer<Run>(probe.EntryPoint);
                    IntPtr p = (IntPtr)data;
                    foreach (int factor in new[] { 1, 333, 500, 1500, 2000, 65535 })
                    foreach (int d in new[] { 0, 80, 161, 240, 241, 320, 321, 91749 })
                    {
                        *best = 100000;
                        *(int*)(row + 8) = factor;
                        Assert.AreEqual(d, run(p, p, d, 1));
                        Assert.AreEqual(Math.Min(100000, (int)Math.Ceiling(d * 1000m / factor)), *best);
                    }
                    *(int*)(row + 8) = 2000;
                    *best = 180;
                    foreach (int offset in new[] { 0, 0x6F0, 0x6E6, 0x6EE, 0x50 })
                    {
                        data[offset]++;
                        Assert.AreEqual(-1, run(p, p, 200, 1));
                        data[offset]--;
                    }
                    Assert.AreEqual(-1, run(p, p, 200, -1));
                    *(ushort*)(data + 0x6E6) = *(ushort*)(row + 4) = (ushort)eChimps.CHIMP_TYPE_CATAPULT;
                    run(p, p, 200, 1);
                    Assert.AreEqual(180, *best);
                    data[0xA0C] = 1;
                    run(p, p, 200, 1);
                    run(p, p, 240, 1);
                    Assert.AreEqual(100, *best);
                    data[0x8FC] = 0;
                    run(p, p, 80, 1);
                    Assert.AreEqual(100, *best);
                }
            }
        }
    }
}
