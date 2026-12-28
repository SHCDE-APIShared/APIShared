using System;
using System.Runtime.InteropServices;
using APIShared.Economy;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Extensions;
using RedBird.X64.Hooks;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Units
{
    internal static unsafe class ShieldNative
    {
        internal const string SiteGroup = "Units.DemolisherShield";
        private static readonly int[] Rvas = { 0x195DD9, 0x1A1A72 };
        internal static readonly byte[][] Bytes = {
            NativeInlineStub.Hex("6683F955440FBFC1B8409C00008BD7660F45C6498BC9"),
            NativeInlineStub.Hex("8D0C80C7442474CCFFFFFF03C9B8AD8BDB68F7E9C1FA0E")
        };
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static readonly HookHandle<X64InlineHook>[] Handles = new HookHandle<X64InlineHook>[Rvas.Length];

        // Aligned process-lifetime rows. The renderer reads one atomic (global ID, maximum)
        // pair per visible shield. Slot zero gates both hooks outside effect missions.
        private const int Capacity = 10000;
        private static long* rows;
        internal static void Reset(bool active)
        {
            if (rows == null) return;
            System.Threading.Volatile.Write(ref rows[0], 0L);
            for (int i = 1; i < Capacity; i++) System.Threading.Volatile.Write(ref rows[i], 0L);
            if (active) System.Threading.Volatile.Write(ref rows[0], 1L);
        }

        internal static void Publish(int id, uint global, int maximum)
        {
            if (rows != null && id > 0 && id < Capacity)
                System.Threading.Volatile.Write(ref rows[id], ((long)global << 32) | (uint)maximum);
        }

        internal static NativeSiteSpan[] Spans()
        {
            var spans = new NativeSiteSpan[Rvas.Length];
            for (int i = 0; i < spans.Length; i++)
                spans[i] = new NativeSiteSpan(Rvas[i], Bytes[i].Length, NativeSiteMode.Exclusive);
            return spans;
        }

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (Publication.IsReady) return;
            Publication.ThrowIfUnavailable();
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Demolisher shield needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            try
            {
                if (rows == null) rows = (long*)Marshal.AllocHGlobal(sizeof(long) * Capacity);
                Reset(false);
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int site = i;
                    NativeInlineStub.ExpectedStub(image + (uint)Rvas[i], Bytes[i], Bytes[i].Length,
                        (a, code, back) => Emit(a, code, back, site, image), image + NativeInlineStub.PreflightStubOffset,
                        "Demolisher shield boundary differs.");
                }
                Group.Claim(Spans());
                Group.Begin(context.Region);
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int index = i, rva = Rvas[i];
                    ulong address = image + (uint)rva;
                    var bytes = Bytes[i];
                    NativeForeignPatchGuard.RequireUnpatched(address, bytes.Length, "Demolisher shield", SiteGroup);
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, rva, bytes) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, rva, bytes.Length).AsSpan().SequenceEqual(bytes) ||
                        NativeInlineStub.ProbeDisplacement(address, bytes.Length) != bytes.Length)
                        throw new InvalidOperationException("Demolisher shield span changed at " + rva.ToString("X"));
                    Handles[i] = new HookHandle<X64InlineHook>();
                    Group.Add(Handles[i], address, (a, code, back) => Emit(a, code, back, index, image), bytes.Length);
                }
                var result = Group.Commit("Demolisher shield preparation failed.");
                Verify(false);
                Group.Publish(result, typeof(ShieldNative), () => Verify(true));
                NativeApiLog.Info(log, "Demolisher shield reference-rva: 195DD9, 1A1A72.");
                void Verify(bool installed)
                {
                    for (int i = 0; i < Rvas.Length; i++)
                    {
                        ulong address = image + (uint)Rvas[i];
                        var bytes = Bytes[i];
                        NativeInlineStub.Verify(Handles[i], address, bytes.Length, installed,
                            stub => NativeInlineStub.ExpectedStub(address, bytes, bytes.Length,
                                (a, code, back) => Emit(a, code, back, i, image), stub, "Demolisher shield instruction boundary"),
                            check => "Demolisher shield " + check + " at " + Rvas[i].ToString("X"));
                    }
                }
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back, int index, ulong image)
        {
            EmitBody(a, code, index, image, (ulong)rows);
            a.AddUnrestrictedJmp(back);
        }

        internal static void EmitBody(Assembler a, ReadOnlySpan<Instruction> code, int index, ulong image, ulong table)
        {
            var original = a.CreateLabel();
            var done = a.CreateLabel();
            if (index == 0)
            {
                // A type conversion has its own hardcoded immediate. Use the same
                // Extender-controlled word as spawn and keep CMP flags for CMOVNE.
                a.mov(rax, table);
                a.cmp(__dword_ptr[rax], 0);
                a.je(original);
                WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(0, 2));
                a.mov(rax, image + 0x1801DD);
                a.movzx(eax, __word_ptr[rax]);
                WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(3));
            }
            else
            {
                // R13 = slot, RBP = slot * 490h. Only replace the quotient in EDX.
                var permanent = a.CreateLabel();
                var divide = a.CreateLabel();
                a.mov(rcx, table);
                a.cmp(__dword_ptr[rcx], 0);
                a.je(original);
                a.cmp(r13, Capacity);
                a.jae(permanent);
                a.mov(rcx, __qword_ptr[rcx + r13 * 8]);
                a.mov(rdx, rcx);
                a.shr(rdx, 32);
                a.cmp(edx, __dword_ptr[rdi + rbp + 0x67E8AF0]);
                a.jne(permanent);
                a.test(ecx, ecx);
                a.jne(divide);
                a.Label(ref permanent);
                a.mov(rcx, image + 0x1801DD);
                a.movzx(ecx, __word_ptr[rcx]);
                a.test(ecx, ecx);
                a.je(original);
                a.Label(ref divide);
                a.mov(__dword_ptr[rsp + 0x74], -52);
                a.mov(edx, 10);
                a.mul(edx);
                a.div(ecx);
                a.mov(edx, 10);
                a.cmp(eax, edx);
                a.cmovb(edx, eax);
            }
            a.jmp(done);
            a.Label(ref original);
            WorkerProductionBonusNativeAssembly.Replay(a, code);
            a.Label(ref done);
        }
    }
}
