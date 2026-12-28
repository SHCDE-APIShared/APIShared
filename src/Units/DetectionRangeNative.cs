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
    internal static unsafe class DetectionRangeNative
    {
        internal const string SiteGroup = "Units.DetectionRange";
        internal const int Rva = 0x18C57B;
        internal static readonly byte[] Bytes = NativeInlineStub.Hex("664183BAFC080000007442410FBF82E6060000");
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static HookHandle<X64InlineHook> handle;
        private const int Capacity = 10000;
        internal const int Basis = 1000;
        internal const int CrewTable = 0x18CC78, Next = 0x18C5C8;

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
            if (rows == null || subject.Id <= 0 || subject.Id >= Capacity) return;
            rows[subject.Id] = default;
            var key = EffectCatalog.DetectionRange;
            if (!session.Applies(subject, key)) return;
            int rate = session.Evaluate(subject, key, Basis);
            if (rate == Basis) return;
            rows[subject.Id] = new Row { Global = subject.GlobalId, Type = type, Owner = (ushort)subject.Owner, Scale = rate };
        }

        internal static NativeSiteSpan[] Spans() =>
            new[] { new NativeSiteSpan(Rva, Bytes.Length, NativeSiteMode.Exclusive) };

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (Publication.IsReady) return;
            Publication.ThrowIfUnavailable();
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Stealth detection needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            ulong address = image + Rva;
            try
            {
                if (rows == null) rows = (Row*)Marshal.AllocHGlobal(sizeof(Row) * Capacity);
                Clear();
                byte[] Expected(ulong stub) => NativeInlineStub.ExpectedStub(address, Bytes, Bytes.Length,
                    Emit, stub, "Stealth detection boundary differs.");
                Expected(image + NativeInlineStub.PreflightStubOffset);
                Group.Claim(Spans());
                Group.Begin(context.Region);
                NativeForeignPatchGuard.RequireUnpatched(address, Bytes.Length, "Stealth detection", SiteGroup);
                if (!NativeInlineStub.SnapshotMatches(context.Memory, Rva, Bytes) ||
                    !NativeInlineStub.ReadLive(context.ModuleHandle, Rva, Bytes.Length).AsSpan().SequenceEqual(Bytes) ||
                    NativeInlineStub.ProbeDisplacement(address, Bytes.Length) != Bytes.Length)
                    throw new InvalidOperationException("Stealth detection span changed at 18C57B.");
                handle = new HookHandle<X64InlineHook>();
                Group.Add(handle, address, Emit, Bytes.Length);
                var result = Group.Commit("Stealth detection preparation failed.");
                void Verify(bool installed) => NativeInlineStub.Verify(handle, address, Bytes.Length, installed,
                    stub => Expected(stub), check => "Stealth detection " + check + " at 18C57B");
                Verify(false);
                Group.Publish(result, typeof(DetectionRangeNative), () => Verify(true));
                NativeApiLog.Info(log, "Stealth detection reference-rva: 18C57B.");
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back)
        {
            ulong image = back - Rva - (uint)Bytes.Length;
            var skip = a.CreateLabel();
            EmitBody(a, (ulong)rows, image + CrewTable, skip);
            a.AddUnrestrictedJmp(back);
            a.Label(ref skip);
            a.AddUnrestrictedJmp(image + Next);
        }

        // Only reached for a hidden unit. R11 indexes its opponent, not the hidden unit.
        // Leave ECX and EDI raw for targeting and the separate combat distance cache.
        internal static void EmitBody(Assembler a, ulong table, ulong crewTable, Label skip)
        {
            var ordinary = a.CreateLabel();
            var eligible = a.CreateLabel();
            var done = a.CreateLabel();
            a.cmp(__word_ptr[r10 + 0x8FC], 0);
            a.je(skip);
            a.push(rdx);
            a.cmp(r11, Capacity); a.jae(ordinary);
            a.mov(rax, r11); a.shl(rax, 4);
            a.mov(rdx, table); a.add(rax, rdx);
            a.mov(edx, __dword_ptr[rax]); a.test(edx, edx); a.je(ordinary);
            a.cmp(edx, __dword_ptr[r10 + 0x6F0]); a.jne(ordinary);
            a.cmp(edx, __dword_ptr[rbx]); a.jne(ordinary);
            a.mov(dx, __word_ptr[rax + 6]); a.cmp(dx, __word_ptr[r10 + 0x6EE]); a.jne(ordinary);
            a.movzx(edx, __word_ptr[rax + 4]); a.cmp(dx, __word_ptr[r10 + 0x6E6]); a.jne(ordinary);

            // Reuse the native switch classification for observers that require crew.
            a.cmp(__word_ptr[r10 + 0xA0C], 0); a.jg(eligible);
            a.sub(edx, (int)eChimps.CHIMP_TYPE_CATAPULT);
            a.cmp(edx, 38); a.ja(eligible);
            a.push(rax); a.mov(rax, crewTable);
            a.cmp(__byte_ptr[rax + rdx], 0); a.pop(rax); a.je(done);

            // ceil(distance * Basis / scale) <= T iff distance * Basis <= T * scale.
            // Signed 16-bit positions bound the numerator well below int.MaxValue.
            a.Label(ref eligible);
            a.push(rcx); a.mov(ecx, __dword_ptr[rax + 8]);
            a.mov(eax, __dword_ptr[rsp]); a.imul(eax, eax, Basis);
            a.add(eax, ecx); a.dec(eax); a.xor(edx, edx); a.div(ecx); a.pop(rcx);
            a.cmp(eax, __dword_ptr[rsi + 0x1C]); a.jge(done);
            a.mov(__dword_ptr[rsi + 0x1C], eax);
            a.Label(ref done);
            a.pop(rdx); a.jmp(skip);
            a.Label(ref ordinary);
            a.pop(rdx); a.movsx(eax, __word_ptr[r10 + 0x6E6]);
        }
    }
}
