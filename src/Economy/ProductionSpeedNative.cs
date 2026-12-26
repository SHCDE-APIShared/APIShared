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

namespace APIShared.Economy
{
    internal static unsafe class ProductionSpeedNative
    {
        internal const string SiteGroup = "Economy.ProductionSpeed";
        internal static readonly int[] Rvas = { 0xC634B, 0x22213 };
        internal static readonly byte[][] Bytes = {
            NativeInlineStub.Hex("4C69C02C0300004C03C3412B5070413B506C"),
            NativeInlineStub.Hex("0FBF56104981C62C030000035648035644")
        };
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static readonly HookHandle<X64InlineHook>[] Handles = new HookHandle<X64InlineHook>[Rvas.Length];

        internal const int Basis = 1000;
        internal const int Capacity = 4000;
        private static Row* rows;
        private static readonly eStructs[] Types = {
            eStructs.STRUCT_WOODCUTTERS_HUT, eStructs.STRUCT_PITCH_DIGGER, eStructs.STRUCT_HUNTERS_HUT,
            eStructs.STRUCT_FLETCHERS_WORKSHOP, eStructs.STRUCT_BLACKSMITHS_WORKSHOP,
            eStructs.STRUCT_POLETURNERS_WORKSHOP, eStructs.STRUCT_ARMOURERS_WORKSHOP,
            eStructs.STRUCT_TANNERS_WORKSHOP, eStructs.STRUCT_BAKERS_WORKSHOP, eStructs.STRUCT_BREWERS_WORKSHOP
        };
        internal static bool Supports(eStructs type) => Array.IndexOf(Types, type) >= 0;

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        internal struct Row
        {
            [FieldOffset(0)] internal uint Global;
            [FieldOffset(4)] internal eStructs Type;
            [FieldOffset(6)] internal ushort Owner;
            [FieldOffset(8)] internal int Rate;
        }

        internal static void Clear()
        {
            if (rows != null) new Span<Row>(rows, Capacity).Clear();
        }

        internal static EffectBasis? Read(EffectSubject subject, EffectContext context)
        {
            if (subject.Domain != EffectDomain.Building || !BuildingAccess.TryGetById(subject.Id, out GameBuilding* b, out _) ||
                b->r_GlobalId != subject.GlobalId || !Supports(b->r_BuildingType)) return null;
            return new EffectBasis(Basis);
        }

        internal static void Refresh(EffectSession session, EffectSubject subject, eStructs type)
        {
            if (rows == null || subject.Id <= 0 || subject.Id >= Capacity) return;
            rows[subject.Id] = default;
            var key = EffectCatalog.ProductionSpeed;
            if (!Supports(type) || !session.Applies(subject, key)) return;
            int rate = session.Evaluate(subject, key, Basis);
            if (rate != Basis)
                rows[subject.Id] = new Row { Global = subject.GlobalId, Type = type, Owner = (ushort)subject.Owner, Rate = rate };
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
                throw new InvalidOperationException("Production speed needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            try
            {
                if (rows == null) rows = (Row*)Marshal.AllocHGlobal(sizeof(Row) * Capacity);
                Clear();
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int site = i;
                    NativeInlineStub.ExpectedStub(image + (uint)Rvas[i], Bytes[i], Bytes[i].Length,
                        (a, code, back) => Emit(a, code, back, site), image + NativeInlineStub.PreflightStubOffset,
                        "Production speed boundary differs.");
                }
                Group.Claim(Spans());
                Group.Begin(context.Region);
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int index = i, rva = Rvas[i];
                    ulong address = image + (uint)rva;
                    var bytes = Bytes[i];
                    NativeForeignPatchGuard.RequireUnpatched(address, bytes.Length, "Production speed", SiteGroup);
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, rva, bytes) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, rva, bytes.Length).AsSpan().SequenceEqual(bytes) ||
                        NativeInlineStub.ProbeDisplacement(address, bytes.Length) != bytes.Length)
                        throw new InvalidOperationException("Production speed span changed at " + rva.ToString("X"));
                    Handles[i] = new HookHandle<X64InlineHook>();
                    Group.Add(Handles[i], address, (a, code, back) => Emit(a, code, back, index), bytes.Length);
                }
                var result = Group.Commit("Production speed preparation failed.");
                Verify(false);
                Group.Publish(result, typeof(ProductionSpeedNative), () => Verify(true));
                NativeApiLog.Info(log, "Production speed reference-rva: C634B, 22213.");
                void Verify(bool installed)
                {
                    for (int i = 0; i < Rvas.Length; i++)
                    {
                        ulong address = image + (uint)Rvas[i];
                        var bytes = Bytes[i];
                        NativeInlineStub.Verify(Handles[i], address, bytes.Length, installed,
                            stub => NativeInlineStub.ExpectedStub(address, bytes, bytes.Length,
                                (a, code, back) => Emit(a, code, back, i), stub, "Production speed instruction boundary"),
                            check => "Production speed " + check + " at " + Rvas[i].ToString("X"));
                    }
                }
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back, int site)
        {
            if (site == 0)
            {
                // RAX is the one-based slot. Vanilla reconstructs the record in R8
                // and computes the elapsed ticks in EDX before the signed JL.
                for (int i = 0; i < 3; i++) a.AddInstruction(code[i]);
                Compare(a, (ulong)rows);
            }
            else
            {
                foreach (var instruction in code) a.AddInstruction(instruction);
                FoldElapsed(a);
            }
            a.AddUnrestrictedJmp(back);
        }

        internal static void Compare(Assembler a, ulong table)
        {
            var original = a.CreateLabel();
            var finish = a.CreateLabel();
            a.push(r9); a.push(r10);
            a.mov(r10d, __dword_ptr[r8 + 0x6C]);
            a.cmp(rax, Capacity); a.jae(original);
            a.imul(r9, rax, 16); a.push(rax);
            a.mov(rax, table); a.add(r9, rax); a.pop(rax);
            a.cmp(__dword_ptr[r9 + 8], 0); a.je(original);
            a.test(r10d, r10d); a.js(original);
            a.push(rax);
            a.mov(eax, __dword_ptr[r9]); a.cmp(eax, __dword_ptr[r8 + 0x134]); a.jne(finish);
            a.mov(ax, __word_ptr[r9 + 4]); a.cmp(ax, __word_ptr[r8 + 0x12E]); a.jne(finish);
            a.mov(ax, __word_ptr[r9 + 6]); a.cmp(ax, __word_ptr[r8 + 0x132]); a.jne(finish);

            // Difference of adjacent rounded frame deadlines. Distribute fractional
            // ticks within each animation without a save-side remainder or frame skips.
            a.push(rdx); a.push(r11); a.push(rcx);
            a.mov(ecx, __dword_ptr[r9 + 8]);
            // The brewer sets interval zero (B1DB5), i.e. one step per update.
            a.mov(r11d, 1); a.test(r10d, r10d); a.cmovne(r11d, r10d);
            a.imul(r11, r11, Basis);
            a.movzx(eax, __word_ptr[r8 + 0x7C]); a.imul(rax, r11);
            a.mov(r9d, ecx); a.shr(r9d, 1); a.add(rax, r9);
            a.xor(edx, edx); a.div(rcx);
            // RDX is the time left over at the start of this frame.
            a.mov(rax, rdx); a.add(rax, r11); a.xor(edx, edx); a.div(rcx);
            a.mov(r10d, int.MaxValue); a.cmp(rax, r10); a.cmova(rax, r10); a.mov(r10d, 1);
            a.test(eax, eax); a.cmovne(r10d, eax);
            a.pop(rcx); a.pop(r11); a.pop(rdx);
            a.Label(ref finish); a.pop(rax);
            a.Label(ref original); a.cmp(edx, r10d);
            a.pop(r10); a.pop(r9);
        }

        // RSI points to public +10. Chore 57 already transfers both clocks.
        // Include their difference even when an effect has just been removed.
        internal static void FoldElapsed(Assembler a)
        {
            var done = a.CreateLabel();
            a.pushfq(); a.push(rax); a.push(rcx);
            a.cmp(__word_ptr[rsi + 0xC0], (int)SHCDESE.Interop.Enums.AliveState.IsAlive); a.jne(done);
            a.movzx(ecx, __word_ptr[rsi + 0xC2]); a.cmp(ecx, 32); a.jae(done);
            int supported = 0;
            foreach (var type in Types) supported |= 1 << (int)type;
            a.mov(eax, supported); a.bt(eax, ecx); a.jnc(done);
            a.mov(eax, __dword_ptr[rsi + 8]); a.sub(eax, __dword_ptr[rsi + 4]);
            a.imul(eax, eax, 1000003); a.add(edx, eax);
            a.Label(ref done); a.pop(rcx); a.pop(rax); a.popfq();
        }
    }
}
