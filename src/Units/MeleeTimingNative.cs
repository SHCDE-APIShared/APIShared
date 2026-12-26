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
    internal static unsafe class MeleeTimingNative
    {
        internal const string SiteGroup = "Units.MeleeAttackRate";
        internal const int Rva = 0x195C40;
        internal static readonly byte[] Bytes = NativeInlineStub.Hex("440FBF8437960900004533C98B1572A67900488BCEE8B6340000");
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static HookHandle<X64InlineHook> handle;
        private const int Capacity = 10000;
        internal const int Basis = 1000, Maximum = 8 * Basis;
        internal const int Damage = 0x199110, ActiveSlot = 0x9302C4;

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct Row
        {
            [FieldOffset(0)] internal uint Global;
            [FieldOffset(4)] internal eChimps Type;
            [FieldOffset(6)] internal ushort Owner;
            [FieldOffset(8)] internal int Whole;
            [FieldOffset(12)] internal int Fraction;
        }
        private static Row* rows;

        internal static void Clear()
        {
            if (rows != null) new Span<Row>(rows, Capacity).Clear();
        }

        internal static void Refresh(EffectSession session, EffectSubject subject, eChimps type)
        {
            if (rows == null || subject.Id <= 0 || subject.Id >= Capacity) return;
            rows[subject.Id] = default;
            var key = EffectCatalog.MeleeAttackRate;
            if (!session.Applies(subject, key)) return;
            int rate = session.Evaluate(subject, key, Basis);
            if (rate == Basis) return;
            rows[subject.Id] = new Row { Global = subject.GlobalId, Type = type, Owner = (ushort)subject.Owner, Whole = rate / Basis, Fraction = rate % Basis };
        }

        internal static NativeSiteSpan[] Spans() =>
            new[] { new NativeSiteSpan(Rva, Bytes.Length, NativeSiteMode.Exclusive) };

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (Publication.IsReady) return;
            Publication.ThrowIfUnavailable();
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Melee timing needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            ulong address = image + Rva;
            try
            {
                if (rows == null) rows = (Row*)Marshal.AllocHGlobal(sizeof(Row) * Capacity);
                Clear();
                byte[] Expected(ulong stub) => NativeInlineStub.ExpectedStub(address, Bytes, Bytes.Length,
                    Emit, stub, "Melee timing boundary differs.");
                Expected(image + NativeInlineStub.PreflightStubOffset);
                Group.Claim(Spans());
                Group.Begin(context.Region);
                NativeForeignPatchGuard.RequireUnpatched(address, Bytes.Length, "Melee timing", SiteGroup);
                if (!NativeInlineStub.SnapshotMatches(context.Memory, Rva, Bytes) ||
                    !NativeInlineStub.ReadLive(context.ModuleHandle, Rva, Bytes.Length).AsSpan().SequenceEqual(Bytes) ||
                    NativeInlineStub.ProbeDisplacement(address, Bytes.Length) != Bytes.Length)
                    throw new InvalidOperationException("Melee timing span changed at 195C40.");
                handle = new HookHandle<X64InlineHook>();
                Group.Add(handle, address, Emit, Bytes.Length);
                var result = Group.Commit("Melee timing preparation failed.");
                void Verify(bool installed) => NativeInlineStub.Verify(handle, address, Bytes.Length, installed,
                    stub => Expected(stub), check => "Melee timing " + check + " at 195C40");
                Verify(false);
                Group.Publish(result, typeof(MeleeTimingNative), () => Verify(true));
                NativeApiLog.Info(log, "Melee timing reference-rva: 195C40.");
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back)
        {
            ulong image = back - Rva - (uint)Bytes.Length;
            EmitBody(a, (ulong)rows, image + ActiveSlot, image + Damage);
            a.AddUnrestrictedJmp(back);
        }

        // At the last call in 195170 RSI is the manager and RDI the unit offset.
        // The epilogue consumes no volatile outputs. Keep the existing shadow space
        // for the ordinary call and a separate aligned frame for multi-hit bursts.
        internal static void EmitBody(Assembler a, ulong table, ulong slot, ulong damage)
        {
            var ordinary = a.CreateLabel();
            var repeat = a.CreateLabel();
            var stop = a.CreateLabel();
            var done = a.CreateLabel();
            a.mov(r10, slot);
            a.mov(edx, __dword_ptr[r10]);
            a.cmp(edx, Capacity);
            a.jae(ordinary);
            a.mov(eax, edx);
            a.shl(rax, 4);
            a.mov(r11, table);
            a.add(r11, rax);
            a.mov(eax, __dword_ptr[r11]);
            a.test(eax, eax);
            a.je(ordinary);
            a.cmp(eax, __dword_ptr[rsi + rdi + 0x6F0]);
            a.jne(ordinary);
            a.mov(ax, __word_ptr[r11 + 4]);
            a.cmp(ax, __word_ptr[rsi + rdi + 0x6E6]);
            a.jne(ordinary);
            a.mov(ax, __word_ptr[r11 + 6]);
            a.cmp(ax, __word_ptr[rsi + rdi + 0x6EE]);
            a.jne(ordinary);

            // Difference of consecutive floor values on the saved unit clock.
            // No mutable remainder and no accumulation while targets are absent.
            a.mov(ecx, __dword_ptr[r11 + 12]);
            a.mov(eax, __dword_ptr[rsi + rdi + 0x698]);
            a.imul(rax, rcx);
            a.mov(r9d, Basis);
            a.xor(edx, edx);
            a.div(r9);
            a.add(edx, ecx);
            a.mov(eax, __dword_ptr[r11 + 8]);
            a.cmp(edx, Basis);
            a.sbb(eax, -1); // add one only when remainder + fraction >= Basis
            a.mov(edx, __dword_ptr[r10]);
            a.cmp(eax, 1);
            a.jb(done);
            a.je(ordinary);

            a.sub(rsp, 0x40);
            a.mov(__dword_ptr[rsp + 32], eax);
            a.mov(__dword_ptr[rsp + 36], edx);
            a.mov(rax, __qword_ptr[r11]);
            a.mov(__qword_ptr[rsp + 40], rax);
            a.mov(eax, __dword_ptr[rsi + rdi + 0x998]);
            a.mov(__dword_ptr[rsp + 48], eax);
            a.movsx(r8d, __word_ptr[rsi + rdi + 0x996]);
            a.mov(__dword_ptr[rsp + 52], r8d);
            a.cmp(r8d, Capacity);
            a.jae(stop);
            a.imul(r10, r8, 0x490);
            a.mov(ax, __word_ptr[rsi + r10 + 0x6EE]);
            a.mov(__word_ptr[rsp + 56], ax);
            a.Label(ref repeat);
            Strike();
            a.test(eax, eax);
            a.jne(stop);
            a.dec(__dword_ptr[rsp + 32]);
            a.je(stop);
            // Death, owner changes, retargeting and slot reuse can occur in
            // native damage or in a third-party event. Never replay a stale hit.
            a.mov(r10, slot);
            a.mov(edx, __dword_ptr[r10]);
            a.cmp(edx, __dword_ptr[rsp + 36]);
            a.jne(stop);
            a.lea(r10, __[rsi + rdi]);
            a.mov(eax, __dword_ptr[rsp + 40]);
            CheckLife();
            a.mov(ax, __word_ptr[rsp + 44]);
            a.cmp(ax, __word_ptr[r10 + 0x6E6]);
            a.jne(stop);
            a.mov(ax, __word_ptr[rsp + 46]);
            a.cmp(ax, __word_ptr[r10 + 0x6EE]);
            a.jne(stop);
            a.movsx(r8d, __word_ptr[r10 + 0x996]);
            a.cmp(r8d, __dword_ptr[rsp + 52]);
            a.jne(stop);
            a.cmp(r8d, Capacity);
            a.jae(stop);
            a.mov(eax, __dword_ptr[rsp + 48]);
            a.cmp(eax, __dword_ptr[r10 + 0x998]);
            a.jne(stop);
            a.imul(r10, r8, 0x490);
            a.add(r10, rsi);
            CheckLife();
            a.mov(ax, __word_ptr[rsp + 56]);
            a.cmp(ax, __word_ptr[r10 + 0x6EE]);
            a.jne(stop);
            a.jmp(repeat);
            a.Label(ref stop);
            a.add(rsp, 0x40);
            a.jmp(done);
            a.Label(ref ordinary);
            a.movsx(r8d, __word_ptr[rsi + rdi + 0x996]);
            Strike();
            a.Label(ref done);
            a.nop();

            void CheckLife()
            {
                a.cmp(eax, __dword_ptr[r10 + 0x6F0]);
                a.jne(stop);
                a.cmp(__word_ptr[r10 + 0x6E4], 2);
                a.jne(stop);
                a.cmp(__word_ptr[r10 + 0x8F8], 0);
                a.jne(stop);
                a.cmp(__dword_ptr[r10 + 0xA20], 0);
                a.jle(stop);
            }
            void Strike()
            {
                a.xor(r9d, r9d);
                a.mov(rcx, rsi);
                a.mov(rax, damage);
                a.call(rax);
            }
        }
    }
}
