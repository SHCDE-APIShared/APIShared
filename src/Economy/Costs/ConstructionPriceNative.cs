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

using APIShared.Units;
using APIShared.Buildings;

namespace APIShared.Costs
{
    // FBCB9319. Construction pricing, fixed wood thresholds and AI tower-device admission.
    internal static unsafe class ConstructionPriceNative
    {
        internal const string SiteGroup = "Buildings.PlayerCosts";
        private static readonly int[] Rvas = { 0xCC48D, 0xC8B3D, 0xB9752, 0xB978F, 0x2B4AB, 0x2B4CE, 0x29D7B, 0xC46F6, 0x29DBD, 0x29E2C };
        private static readonly byte[][] Bytes = {
            NativeInlineStub.Hex("438B848AEC8F3100478BAC8DE88F3100"),
            NativeInlineStub.Hex("448B8C888C5B7E06448BB488945B7E06"),
            NativeInlineStub.Hex("4869C83C5800008B0569C47206398411A8B27903"),
            NativeInlineStub.Hex("4869C83C5800008B056CC57206398411A8B27903"),
            NativeInlineStub.Hex("8B05E3A87B0639841198F012007D0A"),
            NativeInlineStub.Hex("8B0534A87B0639841198F012007D0A"),
            NativeInlineStub.Hex("8B9C8EEC8F3100488B8C24C0000000"),
            NativeInlineStub.Hex("448BE28BD341C1FC05418BC4C1E81F4403E0"),
            NativeInlineStub.Hex("4A0FBF9455A4E2AA034863BC24D0000000"),
            NativeInlineStub.Hex("48639C24D8000000488D14BF4803D3")
        };
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static readonly HookHandle<X64InlineHook>[] Handles = new HookHandle<X64InlineHook>[Rvas.Length];

        // Saved registers after PushAll: r15..r8, rdi, rsi, rbp, rbx, rdx, rcx, rax, flags.
        // Adjust the local copies only. Never publish a player row in the global table.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private unsafe delegate void Adjust(long* frame, int site);
        private static unsafe readonly Adjust Handler = Patch;

        internal static bool Enable(out string reason) =>
            UnitVariantValuesRuntime.EnsureInstalled(Install, out reason);

        [ThreadStatic] private static PurchasePayment pendingWeapon;

        // Only slots 0 and 1 reach 29E27. The loop table (2CEF00) maps them to
        // Mangonel and Ballista. The other slots branch away before creation.
        private static void PrepareWeapon(long* frame)
        {
            if ((ulong)frame[8] > 1 || !HumanConstructionRuntime.PricedSession) return;
            int player = (int)(frame[1] / 0x583C);
            if (player <= 0 || player > GamePlayerManagerAPI.MAX_PLAYERS) return;
            var target = ConstructionCostTarget.FromStructure(frame[8] == 0
                ? eStructs.STRUCT_MANGONEL : eStructs.STRUCT_BALLISTA);
            if (pendingWeapon != null || !HumanConstructionRuntime.PreparePrice(target, player, out var payment))
            {
                frame[12] = int.MaxValue; // impossible MOVSX int16 coordinate
                return;
            }
            pendingWeapon = payment;
        }

        private static void FinishWeapon(long* frame)
        {
            var payment = pendingWeapon;
            if (payment == null) return;
            pendingWeapon = null;
            int id = (int)frame[14];
            if (id <= 0)
            {
                frame[12] = long.MinValue; // impossible loop index
                payment.Finish(false);
                return;
            }
            HumanConstructionRuntime.FinishWeaponPayment(payment, id);
        }

        private static unsafe void Patch(long* frame, int site)
        {
            if (!Publication.IsReady || (site != 7 && site != 9 && !PurchaseCosts.BuildingDemand)) return;
            try
            {
                if (site == 8) { PrepareWeapon(frame); return; }
                if (site == 9) { FinishWeapon(frame); return; }
                if (site == 7) { HumanConstructionRuntime.AdjustStationary(frame); return; }
                int player, row;
                if (site == 0) { player = (int)frame[11]; row = (int)frame[13]; }
                else if (site == 1) { player = (int)frame[8]; row = (int)frame[10]; }
                else if (site == 6) { player = (int)(frame[1] / 0x583C); row = (int)(frame[13] / 5); }
                else
                {
                    player = (int)(frame[13] / 0x583C);
                    row = site == 2 ? 3 : site == 4 ? 26 : 19;
                }
                if (player <= 0 || player > GamePlayerManagerAPI.MAX_PLAYERS || row <= 0 || row >= 110 ||
                    row == 0x44 || !HumanConstructionRuntime.PricedSession) return;
                var target = ConstructionCostTarget.FromStructure((eStructs)row);
                if (!target.SupportsVanillaCosts) return;
                var quote = HumanConstructionRuntime.CurrentPrice(player, target);
                if (quote == null) return;
                var values = quote.Row;
                if (site == 0)
                {
                    frame[8] = (uint)values.Wood;
                    frame[9] = (uint)values.Stone;
                    frame[3] = (uint)values.Iron;
                    frame[2] = (uint)values.Pitch;
                    frame[14] = (uint)values.Gold;
                }
                else if (site == 1)
                {
                    frame[6] = (uint)values.Wood;
                    frame[3] = (uint)values.Stone;
                    frame[1] = (uint)values.Iron;
                    frame[12] = (uint)values.Pitch;
                    frame[2] = (uint)values.Gold;
                }
                else if (site == 6) frame[11] = (uint)values.Gold;
                else frame[14] = (uint)values.Wood;
            }
            catch (Exception error) { Health.HealthRuntime.Report("construction price", error); }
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
                throw new InvalidOperationException("Construction prices needs the audited native image.");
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
                    NativeForeignPatchGuard.RequireUnpatched(address, bytes.Length, "Construction prices", SiteGroup);
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, rva, bytes) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, rva, bytes.Length).AsSpan().SequenceEqual(bytes) ||
                        NativeInlineStub.ProbeDisplacement(address, bytes.Length) != bytes.Length)
                        throw new InvalidOperationException("Construction prices span changed at " + rva.ToString("X"));
                    Handles[i] = new HookHandle<X64InlineHook>();
                    Group.Add(Handles[i], address, (a, code, back) => Emit(a, code, back, index, image), bytes.Length);
                }
                var result = Group.Commit("Construction prices preparation failed.");
                Verify(false);
                Group.Publish(result, typeof(ConstructionPriceNative), () => Verify(true));
                NativeApiLog.Info(log, "Construction prices reference-rva: CC48D, C8B3D, B9752, B978F, 2B4AB, 2B4CE, 29D7B, C46F6, 29DBD, 29E2C.");
                void Verify(bool installed)
                {
                    for (int i = 0; i < Rvas.Length; i++)
                    {
                        ulong address = image + (uint)Rvas[i];
                        var bytes = Bytes[i];
                        NativeInlineStub.Verify(Handles[i], address, bytes.Length, installed,
                            stub => NativeInlineStub.ExpectedStub(address, bytes, bytes.Length,
                                (a, code, back) => Emit(a, code, back, i, image), stub, "Construction instruction boundary"),
                            check => "Construction prices " + check + " at " + Rvas[i].ToString("X"));
                    }
                }
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static unsafe void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back, int index, ulong image)
        {
            // Fixed wood thresholds are RIP-relative. Recreate the original load
            // against the image, never against a displaced stub's instruction pointer.
            if (index >= 2 && index <= 5)
            {
                if (index < 4) WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(0, 1));
                a.mov(rax, image + (index == 2 ? 0x67E5BC8u : index == 4 ? 0x67E5D94u : 0x67E5D08u));
                a.mov(eax, __dword_ptr[rax]);
            }
            else WorkerProductionBonusNativeAssembly.Replay(a, index == 6 ? code.Slice(0, 1) : code);
            WorkerProductionHotAssembly.PushAll(a);
            WorkerProductionHotAssembly.BeginEffectCall(a);
            a.mov(rcx, r14);
            a.mov(edx, index);
            a.mov(rax, unchecked((ulong)Marshal.GetFunctionPointerForDelegate(Handler).ToInt64()));
            a.call(rax);
            WorkerProductionHotAssembly.RestoreEffectVectors(a);
            a.mov(rsp, r14);
            WorkerProductionHotAssembly.PopAll(a);
            if (index == 2 || index == 3)
                WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(2));
            if (index == 4 || index == 5)
            {
                WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(1, 1));
                var insufficient = a.CreateLabel();
                a.jl(insufficient);
                a.AddUnrestrictedJmp(image + (index == 4 ? 0x2B4C4u : 0x2B4E7u));
                a.Label(ref insufficient);
            }
            if (index == 8 || index == 9)
            {
                // Both continuations overwrite arithmetic flags before using them.
                var resume = a.CreateLabel();
                if (index == 8) a.cmp(rdx, int.MaxValue);
                else { a.mov(r9, 0x8000000000000000UL); a.cmp(rdx, r9); } // next instruction clears r9d
                a.jne(resume);
                a.AddUnrestrictedJmp(image + (index == 8 ? 0x2A0E6u : 0x2A1E1u));
                a.Label(ref resume);
            }
            if (index == 6) WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(1));
            a.AddUnrestrictedJmp(back);
        }
    }
}
