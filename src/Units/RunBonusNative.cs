using System;
using System.Runtime.InteropServices;
using APIShared.Modifiers;
using SHCDESE.Interop;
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
    internal static unsafe class RunBonusNative
    {
        internal const string SiteGroup = "Units.RunBonus";
        internal static readonly int[] Rvas = { 0x184271, 0x1844D5, 0x184571 };
        internal static readonly byte[][] Bytes = {
            NativeInlineStub.Hex("4869CA90040000440FBF841916090000"),
            NativeInlineStub.Hex("0F1000418BD20F1101450FBF8116090000"),
            NativeInlineStub.Hex("0FB78C18A209000066038C1816090000")
        };
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static readonly HookHandle<X64InlineHook>[] Handles = new HookHandle<X64InlineHook>[Rvas.Length];

        internal const int Basis = 1000;
        private const int Capacity = 10000;

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct Row
        {
            [FieldOffset(0)] internal uint Global;
            [FieldOffset(4)] internal eChimps Type;
            [FieldOffset(6)] internal ushort Owner;
            [FieldOffset(8)] internal int Scale;
        }
        private static Row* rows;

        internal static void Clear()
        {
            if (rows != null) new Span<Row>(rows, Capacity).Clear();
        }

        internal static void Refresh(EffectSession session, EffectSubject subject, eChimps type)
        {
            if (!Publication.IsReady || rows == null || subject.Id <= 0 || subject.Id >= Capacity) return;
            rows[subject.Id] = default;
            var key = EffectCatalog.RunSpeedBonus;
            if (!session.Applies(subject, key)) return;
            int rate = session.Evaluate(subject, key, Basis);
            if (rate == Basis) return;
            rows[subject.Id] = new Row { Global = subject.GlobalId, Type = type, Owner = (ushort)subject.Owner, Scale = rate };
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
                throw new InvalidOperationException("Run bonus needs the audited native image.");
            if (!MovementCadence.EnsureReady(out string reason)) throw new InvalidOperationException(reason);
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            try
            {
                if (rows == null) rows = (Row*)Marshal.AllocHGlobal(sizeof(Row) * Capacity);
                Clear();
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int site = i;
                    NativeInlineStub.ExpectedStub(image + (uint)Rvas[i], Bytes[i], Bytes[i].Length,
                        (a, code, back) => Emit(a, code, back, site, (ulong)rows), image + NativeInlineStub.PreflightStubOffset,
                        "Run bonus boundary differs.");
                }
                Group.Claim(Spans());
                Group.Begin(context.Region);
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int index = i, rva = Rvas[i];
                    ulong address = image + (uint)rva;
                    var bytes = Bytes[i];
                    NativeForeignPatchGuard.RequireUnpatched(address, bytes.Length, "Run bonus", SiteGroup);
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, rva, bytes) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, rva, bytes.Length).AsSpan().SequenceEqual(bytes) ||
                        NativeInlineStub.ProbeDisplacement(address, bytes.Length) != bytes.Length)
                        throw new InvalidOperationException("Run bonus span changed at " + rva.ToString("X"));
                    Handles[i] = new HookHandle<X64InlineHook>();
                    Group.Add(Handles[i], address, (a, code, back) => Emit(a, code, back, index, (ulong)rows), bytes.Length);
                }
                var result = Group.Commit("Run bonus preparation failed.");
                Verify(false);
                Group.Publish(result, typeof(RunBonusNative), () => Verify(true));
                MovementCadence.PublishRunBonus((IntPtr)rows);
                NativeApiLog.Info(log, "Run bonus reference-rva: 184203, 184271, 1844D5, 184571.");
                void Verify(bool installed)
                {
                    for (int i = 0; i < Rvas.Length; i++)
                    {
                        ulong address = image + (uint)Rvas[i];
                        var bytes = Bytes[i];
                        NativeInlineStub.Verify(Handles[i], address, bytes.Length, installed,
                            stub => NativeInlineStub.ExpectedStub(address, bytes, bytes.Length,
                                (a, code, back) => Emit(a, code, back, i, (ulong)rows), stub, "Run bonus instruction boundary"),
                            check => "Run bonus " + check + " at " + Rvas[i].ToString("X"));
                    }
                }
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        // Preserve the live task field. The unit update consumes it independently at
        // the deadline, actual step, speculative step and interpolation duration.
        internal static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back, int site, ulong table)
        {
            EmitRead(a, code, site, table);
            a.AddUnrestrictedJmp(back);
        }

        internal static void EmitRead(Assembler a, ReadOnlySpan<Instruction> code, int site, ulong table)
        {
            if (site == 0) a.AddInstruction(code[0]); // RCX = slot * stride
            if (site == 1)
            {
                // Finish the simulation snapshot copy and restore EDX = slot.
                a.AddInstruction(code[0]); a.AddInstruction(code[1]); a.AddInstruction(code[2]);
            }
            if (site == 2) a.AddInstruction(code[0]); // ECX = tile delay

            a.push(r11); a.push(rcx);
            a.push(rax);
            switch (site)
            {
                case 0: a.lea(r11, __[rbx + rcx]); break;
                case 1: a.mov(r11, r9); break;
                case 2: a.lea(r11, __[rbx + rax]); break;
                default: throw new ArgumentOutOfRangeException(nameof(site));
            }
            a.movsx(eax, __word_ptr[r11 + 0x916]);
            a.mov(ecx, edx);
            Scale(a, table);
            if (site == 0 || site == 1) a.mov(r8d, eax);
            if (site == 2) a.add(__word_ptr[rsp + 8], ax);
            a.pop(rax);
            a.pop(rcx); a.pop(r11);
        }

        // The shared deadline hook may have been published before this capability was requested.
        internal static void EmitDeadlineScale(Assembler a, ulong cell)
        {
            var done = a.CreateLabel();
            a.mov(r10, cell); a.mov(r10, __qword_ptr[r10]);
            a.test(r10, r10); a.je(done);
            a.push(r11); a.mov(r11, r8); a.mov(ecx, r9d);
            Scale(a, null);
            a.pop(r11);
            a.Label(ref done); a.nop();
        }

        // EAX = signed task bonus, ECX = slot, R11 = live unit. Only the four
        // supported positive strengths are scaled. No managed work per step.
        internal static void Scale(Assembler a, ulong? table)
        {
            var done = a.CreateLabel();
            a.test(eax, eax); a.jle(done);
            a.cmp(eax, 4); a.jg(done);
            a.cmp(ecx, Capacity); a.jae(done);
            a.shl(ecx, 4); a.push(rdx);
            if (table.HasValue) { a.mov(rdx, table.Value); a.add(rcx, rdx); }
            else a.add(rcx, r10);
            var restore = a.CreateLabel();
            a.mov(edx, __dword_ptr[rcx]); a.test(edx, edx); a.je(restore);
            a.cmp(edx, __dword_ptr[r11 + 0x6F0]); a.jne(restore);
            a.mov(dx, __word_ptr[rcx + 4]); a.cmp(dx, __word_ptr[r11 + 0x6E6]); a.jne(restore);
            a.mov(dx, __word_ptr[rcx + 6]); a.cmp(dx, __word_ptr[r11 + 0x6EE]); a.jne(restore);
            a.imul(eax, __dword_ptr[rcx + 8]); a.add(eax, Basis / 2);
            a.xor(edx, edx); a.mov(ecx, Basis); a.div(ecx);
            a.mov(ecx, 4); a.cmp(eax, ecx); a.cmova(eax, ecx);
            a.Label(ref restore); a.pop(rdx);
            a.Label(ref done); a.nop();
        }
    }
}
