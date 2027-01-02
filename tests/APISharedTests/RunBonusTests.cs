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
    public sealed class RunBonusTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Movement(IntPtr manager);

        [TestMethod]
        public unsafe void AllMovementReadsUseSameBonusAndPreserveTaskAndSnapshot()
        {
            byte* data = stackalloc byte[0x1000];
            new Span<byte>(data, 0x1000).Clear();
            byte* unit = data + 0x490;
            ulong table = (ulong)(data + 0x50);
            byte* row = data + 0x60;
            *(int*)row = *(int*)(unit + 0x6F0) = 123;
            *(ushort*)(row + 4) = *(ushort*)(unit + 0x6E6) = (ushort)eChimps.CHIMP_TYPE_KNIGHT;
            *(ushort*)(row + 6) = *(ushort*)(unit + 0x6EE) = 2;
            *(short*)(unit + 0x9A2) = 13;
            ulong cells = (ulong)(data + 0x80);
            *(ulong*)(data + 0x88) = table;
            for (int site = 0; site <= RunBonusNative.Bytes.Length; site++)
            {
                var instructions = NativeInlineStub.Decode(site == 0 ? MovementCadence.Bytes : RunBonusNative.Bytes[site - 1], 0, "Invalid run read");
                using (var probe = ExecutableFunction.Create(a =>
                {
                    a.push(rbx); a.mov(rbx, rcx); a.mov(edx, 1);
                    a.mov(r9d, 1); a.lea(r8, __[rbx + 0x490]); a.mov(eax, 0x490);
                    if (site == 2)
                    {
                        a.mov(r9, r8); a.mov(r10d, 1); a.mov(edx, 0);
                        a.lea(rax, __[rbx + 0x20]); a.lea(rcx, __[rbx + 0x30]);
                    }
                    if (site == 0) MovementCadence.Emit(a, instructions, cells);
                    else RunBonusNative.EmitRead(a, instructions, site - 1, table);
                    if (site == 1 || site == 2) a.mov(eax, r8d);
                    if (site == 3) { a.movsx(eax, cx); a.sub(eax, 13); }
                    a.imul(edx, edx, 100000); a.add(eax, edx);
                    a.pop(rbx); a.ret();
                }))
                {
                    var call = Marshal.GetDelegateForFunctionPointer<Movement>(probe.EntryPoint);
                    foreach (short raw in new short[] { -1, 0, 1, 2, 3, 4, 5, 32767 })
                    foreach (int factor in new[] { 0, 250, 500, 999, 1000, 1500, 2000, 4000 })
                    {
                        *(short*)(unit + 0x916) = raw;
                        *(int*)(row + 8) = factor;
                        data[0x2F] = 123; data[0x3F] = 0;
                        int bonus = raw <= 0 || raw > 4 ? raw : Math.Min(4, (raw * factor + 500) / 1000);
                        int expected = site == 3 ? unchecked((short)(13 + bonus)) - 13 : bonus;
                        Assert.AreEqual(100000 + expected, call((IntPtr)data), "Movement site " + site);
                        Assert.AreEqual(raw, *(short*)(unit + 0x916));
                        if (site == 2) Assert.AreEqual((byte)123, data[0x3F]);
                    }
                    *(short*)(unit + 0x916) = 2;
                    foreach (int offset in new[] { 0x6F0, 0x6E6, 0x6EE })
                    {
                        unit[offset]++;
                        Assert.AreEqual(100002, call((IntPtr)data));
                        unit[offset]--;
                    }
                }
            }
        }
    }
}
