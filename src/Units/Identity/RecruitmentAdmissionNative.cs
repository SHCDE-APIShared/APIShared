using System;
using System.Runtime.InteropServices;
using APIShared.Economy;
using APIShared.Internal;
using APIShared.Modifiers;
using APIShared.NativeSites;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Extensions;
using RedBird.X64.Hooks;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Units
{
    // FBCB9319. MakeTroop checks local affordability before emitting chore 31.
    // Replace only the price operand. Never change the local wallet, permissions,
    // unit limits, equipment counts or worker requirements during a UI query.
    internal static class RecruitmentAdmissionNative
    {
        internal const string SiteGroup = "Units.RecruitmentAdmissionGold";
        private static readonly int[] Rvas = { 0xD6A09, 0xD6B00, 0xD6B97, 0x181B7D, 0x190D25 };
        private static readonly byte[][] Bytes = {
            NativeInlineStub.Hex("43398C19DCB279037C6848C1E204"),
            NativeInlineStub.Hex("42399409DCB279037D0333C0C3428B94095CAE7903"),
            NativeInlineStub.Hex("42398402DCB279037D0333C0C3428B8C025CAE7903"),
            NativeInlineStub.Hex("7D094189B350060000EB7E458B0B"),
            NativeInlineStub.Hex("4889B42480000000488BC54739B417CCF01200")
        };
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static readonly HookHandle<X64InlineHook>[] Handles = new HookHandle<X64InlineHook>[Rvas.Length];

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Quote(int playerOffset, int type, int permanent);
        private static readonly Quote Resolve = (offset, type, price) => Price(offset, type, price, false);
        private static readonly Quote Execute = (offset, type, price) => Price(offset, type, price, true);

        internal static NativeSiteSpan[] Spans()
        {
            var spans = new NativeSiteSpan[Rvas.Length];
            for (int i = 0; i < spans.Length; i++)
                spans[i] = new NativeSiteSpan(Rvas[i], Bytes[i].Length, NativeSiteMode.Exclusive);
            return spans;
        }

        private static int Price(int playerOffset, int type, int permanent, bool execution)
        {
            try
            {
                const int stride = 0x583C;
                int player = playerOffset / stride;
                if (!Publication.IsReady || player <= 0 || player > GamePlayerManagerAPI.MAX_PLAYERS ||
                    player * stride != playerOffset || type <= 0 || type >= UnitVariantValuesRuntime.Rows) return permanent;
                if (execution)
                {
                    var planned = UnitVariantRecruitment.TakePrice(player, type);
                    if (planned.HasValue) return planned.Value;
                    return Recruitment.RecruitmentGold.Resolve(player, (eChimps)type,
                        VariantOrders.RecruitmentFor(player, type), permanent, GameEffects.Current);
                }
                // SE owns the non-European executor operand. Its dictionary can differ from
                // the local Vanilla tables (notably support troops and special type 80).
                return Recruitment.RecruitmentGold.Quote(player, (eChimps)type, VariantOrders.RecruitmentFor(player, type));
            }
            catch (Exception error) { Health.HealthRuntime.Report("recruitment admission", error); }
            return permanent;
        }

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (Publication.IsReady) return;
            Publication.ThrowIfUnavailable();
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Recruitment admission needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            try
            {
                Group.Claim(Spans());
                Group.Begin(context.Region);
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int index = i, rva = Rvas[i];
                    ulong address = image + (uint)rva;
                    var bytes = Bytes[i];
                    NativeForeignPatchGuard.RequireUnpatched(address, bytes.Length, "Recruitment admission", SiteGroup);
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, rva, bytes) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, rva, bytes.Length).AsSpan().SequenceEqual(bytes) ||
                        NativeInlineStub.ProbeDisplacement(address, bytes.Length) != bytes.Length)
                        throw new InvalidOperationException("Recruitment admission span changed at " + rva.ToString("X"));
                    Handles[i] = new HookHandle<X64InlineHook>();
                    Group.Add(Handles[i], address, (a, code, back) => Emit(a, code, back, index, image), bytes.Length);
                }
                var result = Group.Commit("Recruitment admission preparation failed.");
                Verify(false);
                Group.Publish(result, typeof(RecruitmentAdmissionNative), () => Verify(true));
                NativeApiLog.Info(log, "Recruitment gold reference-rva: D6A09, D6B00, D6B97, 181B7D, 190D25.");
                void Verify(bool installed)
                {
                    for (int i = 0; i < Rvas.Length; i++)
                    {
                        ulong address = image + (uint)Rvas[i];
                        var bytes = Bytes[i];
                        NativeInlineStub.Verify(Handles[i], address, bytes.Length, installed,
                            stub => NativeInlineStub.ExpectedStub(address, bytes, bytes.Length,
                                (a, code, back) => Emit(a, code, back, i, image), stub, "Recruitment instruction boundary"),
                            check => "Recruitment admission " + check + " at " + Rvas[i].ToString("X"));
                    }
                }
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back, int index, ulong image)
        {
            WorkerProductionHotAssembly.PushAll(a);
            // Capture R14D before BeginEffectCall uses R14 for its aligned frame.
            if (index == 3) { a.mov(r8d, ebx); a.mov(edx, edi); a.mov(ecx, r15d); }
            if (index == 4) { a.mov(r8d, r14d); a.mov(edx, r9d); a.mov(ecx, r15d); }
            WorkerProductionHotAssembly.BeginEffectCall(a);
            // Recover the native type from the still-live table index. R9, RCX
            // and RDX respectively hold the actual payer's resource byte offset.
            if (index == 0) { a.mov(r8d, ecx); a.add(edx, (int)eChimps.CHIMP_TYPE_ARCHER); a.mov(ecx, r9d); }
            else if (index == 1) { a.mov(eax, r8d); a.mov(r8d, edx); a.mov(edx, eax); }
            else if (index == 2)
            {
                a.mov(r8d, eax); a.mov(eax, edx); a.mov(edx, ecx); a.shr(edx, 2);
                a.add(edx, (int)eChimps.CHIMP_TYPE_ARAB_BOW); // native table bias 0x118 bytes
                a.mov(ecx, eax);
            }
            a.mov(rax, unchecked((ulong)Marshal.GetFunctionPointerForDelegate(index >= 3 ? Execute : Resolve).ToInt64())); a.call(rax);
            WorkerProductionHotAssembly.RestoreEffectVectors(a);
            a.mov(rsp, r14);
            // PushAll saved ECX, EDX, EAX, EBX and R14D respectively.
            a.mov(__dword_ptr[rsp + (index == 0 ? 104 : index == 1 ? 96 : index == 2 ? 112 : index == 3 ? 88 : 8)], eax);
            WorkerProductionHotAssembly.PopAll(a);
            if (index == 4)
            {
                WorkerProductionBonusNativeAssembly.Replay(a, code);
                a.AddUnrestrictedJmp(back);
                return;
            }
            if (index == 3)
            {
                // Start after SE's span. Recompare using the new EBX and preserve
                // the original refusal write and common exit, or load the unit count.
                a.cmp(__dword_ptr[r15 + rcx + 0x379B2DC], ebx);
                var admitted = a.CreateLabel();
                a.jge(admitted);
                WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(1, 1));
                a.AddUnrestrictedJmp(image + 0x181C06);
                a.Label(ref admitted);
                WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(3));
                a.AddUnrestrictedJmp(back);
                return;
            }
            WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(0, 1));
            var enough = a.CreateLabel();
            a.jge(enough);
            if (index == 0) a.AddUnrestrictedJmp(image + 0xD6A7B);
            else { a.xor(eax, eax); a.ret(); }
            a.Label(ref enough);
            WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(index == 0 ? 2 : 4));
            a.AddUnrestrictedJmp(back);
        }
    }
}
