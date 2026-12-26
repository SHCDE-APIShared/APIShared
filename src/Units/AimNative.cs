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
    internal static unsafe class AimNative
    {
        internal const string SiteGroup = "Units.RangedAim";
        private static readonly int[] Rvas = { 0x1808CC, 0x19754F };
        internal static readonly byte[][] Bytes = {
            NativeInlineStub.Hex("69CA2C0100008BD62BD13BD70F8DE3000000"),
            NativeInlineStub.Hex("480FBF850C09000083F8070F8704010000")
        };
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static readonly HookHandle<X64InlineHook>[] Handles = new HookHandle<X64InlineHook>[Rvas.Length];

        internal const int Basis = 1000;
        private const int Capacity = 10000;
        private static Row* rows;

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct Row
        {
            [FieldOffset(0)] internal uint Global;
            [FieldOffset(4)] internal eChimps Type;
            [FieldOffset(6)] internal ushort Owner;
            [FieldOffset(8)] internal int Accuracy;
            [FieldOffset(12)] internal int Scatter;
        }

        internal static void Clear()
        {
            if (rows != null) new Span<Row>(rows, Capacity).Clear();
        }

        internal static void Refresh(EffectSession session, EffectSubject subject, eChimps type)
        {
            if (rows == null || subject.Id <= 0 || subject.Id >= Capacity) return;
            rows[subject.Id] = default;
            int Scale(EffectKey key) => session.Applies(subject, key) ? session.Evaluate(subject, key, Basis) : Basis;
            int accuracy = Scale(EffectCatalog.RangedAccuracy);
            int scatter = Scale(EffectCatalog.GroundAimScatter);
            if (accuracy == Basis && scatter == Basis) return;
            rows[subject.Id] = new Row { Global = subject.GlobalId, Type = type, Owner = (ushort)subject.Owner,
                Accuracy = accuracy, Scatter = scatter };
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
                throw new InvalidOperationException("Ranged aim needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            try
            {
                if (rows == null) rows = (Row*)Marshal.AllocHGlobal(sizeof(Row) * Capacity);
                Clear();
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int site = i;
                    NativeInlineStub.ExpectedStub(image + (uint)Rvas[i], Bytes[i], Bytes[i].Length,
                        (a, code, back) => Emit(a, code, back, site, image), image + NativeInlineStub.PreflightStubOffset,
                        "Ranged aim boundary differs.");
                }
                Group.Claim(Spans());
                Group.Begin(context.Region);
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int index = i, rva = Rvas[i];
                    ulong address = image + (uint)rva;
                    var bytes = Bytes[i];
                    NativeForeignPatchGuard.RequireUnpatched(address, bytes.Length, "Ranged aim", SiteGroup);
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, rva, bytes) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, rva, bytes.Length).AsSpan().SequenceEqual(bytes) ||
                        NativeInlineStub.ProbeDisplacement(address, bytes.Length) != bytes.Length)
                        throw new InvalidOperationException("Ranged aim span changed at " + rva.ToString("X"));
                    Handles[i] = new HookHandle<X64InlineHook>();
                    Group.Add(Handles[i], address, (a, code, back) => Emit(a, code, back, index, image), bytes.Length);
                }
                var result = Group.Commit("Ranged aim preparation failed.");
                Verify(false);
                Group.Publish(result, typeof(AimNative), () => Verify(true));
                NativeApiLog.Info(log, "Ranged aim reference-rva: 1808CC, 19754F.");
                void Verify(bool installed)
                {
                    for (int i = 0; i < Rvas.Length; i++)
                    {
                        ulong address = image + (uint)Rvas[i];
                        var bytes = Bytes[i];
                        NativeInlineStub.Verify(Handles[i], address, bytes.Length, installed,
                            stub => NativeInlineStub.ExpectedStub(address, bytes, bytes.Length,
                                (a, code, back) => Emit(a, code, back, i, image), stub, "Ranged aim instruction boundary"),
                            check => "Ranged aim " + check + " at " + Rvas[i].ToString("X"));
                    }
                }
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back, int site, ulong image)
        {
            var proceed = a.CreateLabel();
            ulong manager = image + 0x67E8400;
            if (site == 0)
            {
                // Vanilla has already advanced the synchronized random stream.
                a.AddInstruction(code[0]); a.AddInstruction(code[1]); a.AddInstruction(code[2]);
                CompareRoll(a, manager, (ulong)rows);
                a.jl(proceed);
            }
            else
            {
                ScaleGround(a, manager, (ulong)rows);
                a.AddInstruction(code[0]); a.AddInstruction(code[1]);
                a.jbe(proceed);
            }
            a.AddUnrestrictedJmp(code[code.Length - 1].NearBranchTarget);
            a.Label(ref proceed);
            a.AddUnrestrictedJmp(back);
        }

        // Derive the slot from the shooter's address, including calls outside the
        // main unit loop. Only RAX, RCX and RDX are scratch. Never use a target ID.
        private static void Lookup(Assembler a, ulong manager, ulong table, bool ground, Label miss)
        {
            var unit = ground ? rbp : rbx;
            a.mov(rax, unit); a.mov(rcx, manager); a.sub(rax, rcx);
            a.cmp(rax, Capacity * 0x490); a.jae(miss);
            a.xor(edx, edx); a.mov(ecx, 0x490); a.div(ecx);
            a.test(edx, edx); a.jne(miss);
            a.shl(rax, 4); a.mov(rcx, table); a.add(rax, rcx);
            a.mov(ecx, __dword_ptr[rax]); a.test(ecx, ecx); a.je(miss);
            a.cmp(ecx, __dword_ptr[unit + 0x6F0]); a.jne(miss);
            a.mov(cx, __word_ptr[rax + 4]); a.cmp(cx, __word_ptr[unit + 0x6E6]); a.jne(miss);
            a.mov(cx, __word_ptr[rax + 6]); a.cmp(cx, __word_ptr[unit + 0x6EE]); a.jne(miss);
        }

        // Scale the count of non-deviating residues, preserving the original EDI
        // for the severity calculation. Native paths with no roll remain untouched.
        internal static void CompareRoll(Assembler a, ulong manager, ulong table)
        {
            var ordinary = a.CreateLabel();
            var done = a.CreateLabel();
            a.push(rax); a.push(rcx); a.push(rdx);
            Lookup(a, manager, table, false, ordinary);
            a.mov(ecx, __dword_ptr[rax + 8]); a.cmp(ecx, Basis); a.je(ordinary);
            a.mov(eax, 300); a.sub(eax, edi); a.imul(eax, ecx);
            a.add(eax, Basis / 2); a.xor(edx, edx); a.mov(ecx, Basis); a.div(ecx);
            a.mov(ecx, 300); a.sub(ecx, eax);
            var roll = a.CreateLabel(); a.jg(roll); a.cmp(eax, eax); a.jmp(done);
            a.Label(ref roll);
            a.cmp(__dword_ptr[rsp], ecx); a.jmp(done);
            a.Label(ref ordinary); a.cmp(__dword_ptr[rsp], edi);
            a.Label(ref done); a.pop(rdx); a.pop(rcx); a.pop(rax);
        }

        // At 19754F, R9D/R8D are signed offsets after distance adjustment.
        // R11D is already clipped. Interpolate from the clipped input height.
        internal static void ScaleGround(Assembler a, ulong manager, ulong table)
        {
            var done = a.CreateLabel();
            Lookup(a, manager, table, true, done);
            a.mov(ecx, __dword_ptr[rax + 12]); a.cmp(ecx, Basis); a.je(done);
            Scale(r8d); Scale(r9d);
            a.mov(eax, __dword_ptr[rsp + 0x50]);
            a.mov(edx, 8); a.cmp(eax, edx); a.cmovl(eax, edx);
            a.mov(edx, 250); a.cmp(eax, edx); a.cmovg(eax, edx);
            a.push(rax); a.sub(r11d, eax); Scale(r11d); a.pop(rax); a.add(r11d, eax);
            a.Label(ref done); a.nop();

            void Scale(AssemblerRegister32 delta)
            {
                a.mov(eax, delta); a.imul(eax, ecx); a.cdq();
                a.and(edx, Basis); a.add(eax, Basis / 2); a.sub(eax, edx);
                a.cdq(); a.mov(delta, Basis); a.idiv(delta); a.mov(delta, eax);
            }
        }
    }
}
