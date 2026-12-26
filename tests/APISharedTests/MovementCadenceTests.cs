using System;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.Units;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.X64.Assembly;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass]
    public sealed class MovementCadenceTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Deadline(IntPtr unit);

        [TestMethod]
        public void PreparationUsesTheWholePageIncludingItsReturn()
        {
            // Pathfinding emitted 2978 bytes on the affected build. Exercise the exact
            // upper boundary with an executable body, then reject a one-byte overflow.
            var leaf = MovementCadence.BuildPreparation(a =>
            {
                for (int i = 0; i < 4090; i++) a.nop();
                a.mov(eax, 42);
            });
            try
            {
                Assert.AreEqual(4096, leaf.Bytes.Length);
                var call = Marshal.GetDelegateForFunctionPointer<Deadline>(leaf.Address);
                Assert.AreEqual(42, call(IntPtr.Zero));
            }
            finally { leaf.RollbackUnpublished(); }

            Assert.ThrowsExactly<InvalidOperationException>(() => MovementCadence.BuildPreparation(a =>
            {
                for (int i = 0; i < 4096; i++) a.nop();
            }));
        }

        [TestMethod]
        public unsafe void PreparationRunsOnceBeforeLoadsAndPreservesLiveState()
        {
            byte* unit = stackalloc byte[0x1000];
            new Span<byte>(unit, 0x1000).Clear();
            ulong cells = (ulong)(unit + 0x80);
            *(short*)(unit + 0x916) = -2;
            *(short*)(unit + 0x9A2) = -13;
            *(int*)(unit + 0x9A8) = 123456;
            var code = NativeInlineStub.Decode(MovementCadence.Bytes, MovementCadence.Rva, "cadence");
            using (var leaf = ExecutableFunction.Create(a =>
            {
                a.inc(__word_ptr[r8 + 0x916]);
                a.mov(eax, 10); a.mov(ecx, 20); a.mov(r10d, 30);
                a.clc(); a.ret();
            }))
            using (var entry = ExecutableFunction.Create(a =>
            {
                a.mov(r8, rcx); a.mov(r9d, 1); a.mov(edx, 99); a.stc();
                MovementCadence.Emit(a, code, cells);
                a.setb(__byte_ptr[r8]);
                a.mov(__dword_ptr[r8 + 4], ecx); a.mov(__dword_ptr[r8 + 8], r10d);
                a.mov(__dword_ptr[r8 + 12], edx); a.mov(__dword_ptr[r8 + 16], r9d);
                a.ret();
            }))
            {
                var call = Marshal.GetDelegateForFunctionPointer<Deadline>(entry.EntryPoint);
                Assert.AreEqual(-2, call((IntPtr)unit));
                *(IntPtr*)cells = leaf.EntryPoint;
                Assert.AreEqual(-1, call((IntPtr)unit));
                Assert.AreEqual((byte)1, *unit);
                Assert.AreEqual(-13, *(int*)(unit + 4));
                Assert.AreEqual(123456, *(int*)(unit + 8));
                Assert.AreEqual(99, *(int*)(unit + 12));
                Assert.AreEqual(1, *(int*)(unit + 16));
                // Activate the two consumers in either order on the same entry.
                *(int*)(unit + 0x6F0) = *(int*)(unit + 0x110) = 42;
                *(int*)(unit + 0x118) = 1500;
                *(short*)(unit + 0x916) = 1;
                *(ulong*)(cells + 8) = (ulong)(unit + 0x100);
                Assert.AreEqual(3, call((IntPtr)unit));
                Assert.AreEqual((short)2, *(short*)(unit + 0x916));
                *(IntPtr*)cells = IntPtr.Zero;
                Assert.AreEqual(3, call((IntPtr)unit));
                *(short*)(unit + 0x916) = 1;
                *(IntPtr*)cells = leaf.EntryPoint;
                Assert.AreEqual(3, call((IntPtr)unit));
                Assert.AreEqual(99, *(int*)(unit + 12));
            }
        }
    }
}
