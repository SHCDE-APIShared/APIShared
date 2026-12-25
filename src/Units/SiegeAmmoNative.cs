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
    internal static unsafe class SiegeAmmoNative
    {
        // FBCB9319. Two entry points and two independent local admission comparisons.
        internal const string SiteGroup = "Units.SiegeAmmo";
        private static readonly int[] Rvas = { 0xD55B0, 0xD5710, 0x820E6, 0x8C41B };
        private static readonly byte[][] Bytes = {
            NativeInlineStub.Hex("40564155415641574883EC384C63EA"),
            NativeInlineStub.Hex("48895C2408574883EC304863C1488D3DDCA8F2FF"),
            NativeInlineStub.Hex("4869C83C58000083BC39A0F012000A"),
            NativeInlineStub.Hex("4869C83C58000083BC31A0F012000A")
        };
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static readonly HookHandle<X64InlineHook>[] Handles = new HookHandle<X64InlineHook>[Rvas.Length];

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Dispatch(int player, int target, int site, ulong caller);
        private static readonly Dispatch Callback = Run;
        private static byte* module;

        private static int Run(int player, int target, int site, ulong caller)
        {
            try
            {
                if (!Publication.IsReady || !SiegeAmmo.Active) return -1;
                if (site == 0) return SiegeAmmo.Group(player, target);
                if (site >= 2) target = *(int*)(module + 0x67E8400 + 0x560);
                return SiegeAmmo.Single(player, target, site >= 2, module, caller);
            }
            catch (Exception error)
            {
                Health.HealthRuntime.Report("siege ammo", error);
                return 0; // Never fall through to a second charge.
            }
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
                throw new InvalidOperationException("Siege ammunition needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            try
            {
                module = (byte*)image;
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int site = i;
                    NativeInlineStub.ExpectedStub(image + (uint)Rvas[i], Bytes[i], Bytes[i].Length,
                        (a, code, back) => Emit(a, code, back, site, image), image + NativeInlineStub.PreflightStubOffset,
                        "Siege ammunition boundary differs.");
                }
                SiegeAmmo.RegisterTooltip();
                Group.Claim(Spans());
                Group.Begin(context.Region);
                for (int i = 0; i < Rvas.Length; i++)
                {
                    int index = i, rva = Rvas[i];
                    ulong address = image + (uint)rva;
                    var bytes = Bytes[i];
                    NativeForeignPatchGuard.RequireUnpatched(address, bytes.Length, "Siege ammunition", SiteGroup);
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, rva, bytes) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, rva, bytes.Length).AsSpan().SequenceEqual(bytes) ||
                        NativeInlineStub.ProbeDisplacement(address, bytes.Length) != bytes.Length)
                        throw new InvalidOperationException("Siege ammunition span changed at " + rva.ToString("X"));
                    Handles[i] = new HookHandle<X64InlineHook>();
                    Group.Add(Handles[i], address, (a, code, back) => Emit(a, code, back, index, image), bytes.Length);
                }
                var result = Group.Commit("Siege ammunition preparation failed.");
                Verify(false);
                Group.Publish(result, typeof(SiegeAmmoNative), () => Verify(true));
                NativeApiLog.Info(log, "Siege ammunition reference-rva: D55B0, D5710, 820E6, 8C41B.");
                void Verify(bool installed)
                {
                    for (int i = 0; i < Rvas.Length; i++)
                    {
                        ulong address = image + (uint)Rvas[i];
                        var bytes = Bytes[i];
                        NativeInlineStub.Verify(Handles[i], address, bytes.Length, installed,
                            stub => NativeInlineStub.ExpectedStub(address, bytes, bytes.Length,
                                (a, code, back) => Emit(a, code, back, i, image), stub, "Siege ammunition instruction boundary"),
                            check => "Siege ammunition " + check + " at " + Rvas[i].ToString("X"));
                    }
                }
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back, int index, ulong image)
        {
            // -1 replays Vanilla. Execution returns directly for all handled results.
            // Admission replaces just the threshold, preserving the original signed JGE.
            WorkerProductionHotAssembly.PushAll(a);
            WorkerProductionHotAssembly.BeginEffectCall(a);
            if (index >= 2) { a.mov(ecx, eax); a.xor(edx, edx); }
            if (index == 1) a.mov(r9, __qword_ptr[r14 + 128]); // caller return above PushAll
            else a.xor(r9d, r9d);
            a.mov(r8d, index);
            a.mov(rax, unchecked((ulong)Marshal.GetFunctionPointerForDelegate(Callback).ToInt64()));
            a.call(rax);
            WorkerProductionHotAssembly.RestoreEffectVectors(a);
            a.mov(rsp, r14);
            var original = a.CreateLabel();
            a.test(eax, eax);
            a.js(original);
            if (index < 2)
            {
                WorkerProductionHotAssembly.PopAll(a);
                a.ret();
            }
            else
            {
                // Saved RCX becomes the new threshold. IMUL has no other live
                // consumers before either path replaces RCX. Preserve EAX.
                a.mov(__dword_ptr[rsp + 104], eax);
                WorkerProductionHotAssembly.PopAll(a);
                a.cmp(ecx, 1);
                a.AddUnrestrictedJmp(back);
            }
            a.Label(ref original);
            WorkerProductionHotAssembly.PopAll(a);
            if (index == 1)
            {
                WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(0, 4));
                a.mov(rdi, image); // displaced RIP-relative module base
            }
            else WorkerProductionBonusNativeAssembly.Replay(a, code);
            a.AddUnrestrictedJmp(back);
        }
    }
}
