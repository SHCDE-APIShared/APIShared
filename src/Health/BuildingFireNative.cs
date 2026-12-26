using System;
using System.Linq;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Hooks;
using RedBird.X64.Extensions;
using SHCDESE.API.LowLevel;
using R3;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Health
{
    internal static unsafe partial class HealthRuntime
    {
        static partial void SetFireScale(bool enabled) => BuildingFireNative.SetEnabled(enabled);
    }

    // Only the two special building fire sites. No managed callback during a hit.
    internal static class BuildingFireNative
    {
        internal const string Group = "Health.BuildingFire";
        internal const int BuildingFire = 0xC65D8, FireReset = 0xC65EF;
        internal sealed class Site
        {
            internal readonly int Rva;
            internal readonly byte[] Bytes, Next;
            internal readonly HookHandle<X64InlineHook> Handle = new HookHandle<X64InlineHook>();
            internal Site(int rva, string bytes, string next)
            { Rva = rva; Bytes = NativeInlineStub.Hex(bytes); Next = NativeInlineStub.Hex(next); }
        }
        internal static readonly Site[] FireSites = {
            new Site(BuildingFire,"66FF8A680100006639B268010000","7D44"),
            new Site(FireReset,"4869C82C030000B8F40100006689841968010000","488BCB")
        };
        private static readonly NativeHookPublicationState FirePublication = new NativeHookPublicationState();
        internal static NativeSiteSpan[] Spans() => FireSites.Select(s => new NativeSiteSpan(s.Rva, s.Bytes.Length, NativeSiteMode.Exclusive)).ToArray();

        private static CrusaderLibraryLoadContext context;
        private static ManualLogSource log;
        private static IntPtr flag;
        private static bool enabled, failed;
        private static IDisposable recheck;

        internal static void SetEnabled(bool value)
        {
            if (value == enabled || !FirePublication.IsReady || (failed && value)) return;
            Marshal.WriteInt32(flag, value ? 1 : 0);
            enabled = value;
        }

        internal static void Bind(CrusaderLibraryLoadContext library, string hash, ManualLogSource logger)
        {
            if (FirePublication.IsReady) return;
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase) ||
                !NativeInlinePatchWindow.IsOpen || !UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Building fire requires the audited image at startup.");
            context = library;
            log = logger;
            var group = new NativeInlineStubGroup(Group, FirePublication);
            try
            {
                HealthNativeObserver.ValidateLayout();
                flag = Marshal.AllocHGlobal(sizeof(int));
                Marshal.WriteInt32(flag, 0);
                foreach (var s in FireSites)
                {
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, s.Rva, s.Bytes) ||
                        !NativeInlineStub.SnapshotMatches(context.Memory, s.Rva + s.Bytes.Length, s.Next) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, s.Rva, s.Bytes.Length).SequenceEqual(s.Bytes) ||
                        !NativeInlineStub.AcceptsLiveBoundary(NativeInlineStub.ReadLive(context.ModuleHandle,
                            s.Rva + s.Bytes.Length, Math.Max(6, s.Next.Length)), s.Next) ||
                        NativeInlineStub.ProbeDisplacement(Address(s), s.Bytes.Length) != s.Bytes.Length)
                        throw new InvalidOperationException("Building fire bytes changed or foreign patch at RVA " + s.Rva.ToString("X"));
                    Expected(s, Address(s) + NativeInlineStub.PreflightStubOffset);
                }
                group.Claim(Spans());
                group.Begin(context.Region);
                foreach (var s in FireSites) group.Add(s.Handle, Address(s), Generator(s), s.Bytes.Length);
                var result = group.Commit("Incomplete building fire hook preparation.");
                Verify(false);
                group.Publish(result, typeof(BuildingFireNative), () => Verify(true));
                recheck = Internal.MissionEvents.Started.Subscribe(_ => Recheck());
                NativeApiLog.Info(log, Group + " reference-rva C65D8, C65EF");
            }
            catch (Exception ex)
            {
                if (!FirePublication.IsReady) group.RollbackUnpublished(() =>
                {
                    if (flag != IntPtr.Zero) Marshal.FreeHGlobal(flag);
                    flag = IntPtr.Zero;
                });
                failed = true;
                NativeApiLog.Error(log, Group + " unavailable: " + ex.Message);
                throw;
            }
        }

        private static ulong Address(Site s) => (ulong)context.ModuleHandle.ToInt64() + (uint)s.Rva;
        private static NativeInlineStub.Generator Generator(Site s) =>
            (a, o, back) => Emit(a, o, s.Rva, (ulong)flag.ToInt64());
        private static byte[] Expected(Site s, ulong address) =>
            NativeInlineStub.ExpectedStub(Address(s), s.Bytes, s.Bytes.Length, Generator(s), address, "Building fire instruction span differs.");
        private static void Verify(bool installed)
        {
            foreach (var s in FireSites)
                NativeInlineStub.Verify(s.Handle, Address(s), s.Bytes.Length, installed,
                    entry => Expected(s, entry), check => Group + " RVA " + s.Rva.ToString("X") + " differs: " + check);
        }

        private static void Recheck()
        {
            try { Verify(true); }
            catch (Exception ex)
            {
                SetEnabled(false);
                failed = true;
                NativeApiLog.Error(log, ex.Message);
            }
        }

        internal static void Emit(Assembler a, ReadOnlySpan<Instruction> original, int site, ulong demand)
        {
            if (site == BuildingFire)
            {
                a.AddInstruction(original[0]); // DEC keeps the original HP debit.
                a.push(rax);
                // The following signed JGE must see current/max >= 490/500.
                // Compare exact cross-products, including when a one-HP object burns.
                var vanilla = a.CreateLabel();
                var compared = a.CreateLabel();
                a.mov(rax, demand); a.cmp(__dword_ptr[rax], 0); a.je(vanilla);
                a.cmp(__word_ptr[rdx + 0x16A], 0); a.je(vanilla);
                a.push(rcx);
                a.movsx(eax, __word_ptr[rdx + 0x168]); a.imul(eax, eax, 50);
                a.movzx(ecx, __word_ptr[rdx + 0x16A]); a.imul(ecx, ecx, 49);
                a.cmp(eax, ecx); a.pop(rcx); a.jmp(compared);
                a.Label(ref vanilla); a.AddInstruction(original[1]);
                a.Label(ref compared); a.pop(rax);
                return;
            }
            if (site == FireReset)
            {
                var store = a.CreateLabel();
                a.AddInstruction(original[0]); // RCX = current building slot * 0x32C
                a.pushfq();
                a.mov(rax, demand); a.cmp(__dword_ptr[rax], 0);
                a.AddInstruction(original[1]); // MOV EAX,500 preserves flags
                a.je(store);
                a.cmp(__word_ptr[rcx + rbx + 0x16A], 0); a.je(store);
                a.movzx(eax, __word_ptr[rcx + rbx + 0x16A]);
                a.Label(ref store); a.popfq();
                a.AddInstruction(original[2]);
                return;
            }
            throw new ArgumentOutOfRangeException(nameof(site));
        }
    }
}
