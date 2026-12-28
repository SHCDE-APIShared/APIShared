using System;
using System.Runtime.InteropServices;
using APIShared.Modifiers;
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

namespace APIShared.Health
{
    internal static unsafe class FireSpreadNative
    {
        internal const string SiteGroup = "Health.FireSpread";
        internal const int Rva = 0x99921;
        internal static readonly byte[] Bytes = NativeInlineStub.Hex("FFC8440FBF4C31500FBF4C3140448954242889442420");
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static HookHandle<X64InlineHook> handle;
        internal const int Basis = 1000, Buckets = 512;
        internal const int Advance = 0x7530, Stream = 0x856A6D0;
        internal static readonly byte[] SpawnCall = NativeInlineStub.Hex("E8E4270000");
        internal static readonly byte[] AdvanceBytes = NativeInlineStub.Hex(
            "4C6381489C000033C0420FB754410841FFC04181F8204E000066895102440F4DC0448981489C0000C3");
        private const int Players = GamePlayerManagerAPI.MAX_PLAYERS;
        private static int* retained;

        internal static void Clear()
        {
            if (retained != null)
                for (int i = 0; i <= Players; i++) retained[i] = Buckets;
        }

        internal static void Refresh(EffectSession session)
        {
            if (retained == null) return;
            var key = EffectCatalog.FireSpread;
            if (!session.Has(key)) { Clear(); return; }
            for (int i = 1; i <= Players; i++)
            {
                int scale = session.Evaluate(EffectSubject.Player(i), key, Basis);
                retained[i] = (scale * Buckets + Basis / 2) / Basis;
            }
        }

        internal static NativeSiteSpan[] Spans() => new[] {
            new NativeSiteSpan(Rva, Bytes.Length, NativeSiteMode.Exclusive),
            new NativeSiteSpan(Rva + Bytes.Length, SpawnCall.Length, NativeSiteMode.Observe),
            new NativeSiteSpan(Advance, AdvanceBytes.Length, NativeSiteMode.Observe)
        };

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (Publication.IsReady) return;
            Publication.ThrowIfUnavailable();
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Fire spread needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            ulong address = image + Rva;
            try
            {
                void CheckDependency(int rva, byte[] expected)
                {
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, rva, expected) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, rva, expected.Length).AsSpan().SequenceEqual(expected))
                        throw new InvalidOperationException("Fire spread dependency changed at " + rva.ToString("X"));
                }
                CheckDependency(Rva + Bytes.Length, SpawnCall);
                CheckDependency(Advance, AdvanceBytes);
                if (retained == null) retained = (int*)Marshal.AllocHGlobal(sizeof(int) * (Players + 1));
                Clear();
                byte[] Expected(ulong stub) => NativeInlineStub.ExpectedStub(address, Bytes, Bytes.Length,
                    Emit, stub, "Fire spread boundary differs.");
                Expected(image + NativeInlineStub.PreflightStubOffset);
                Group.Claim(Spans());
                Group.Begin(context.Region);
                NativeForeignPatchGuard.RequireUnpatched(address, Bytes.Length, "Fire spread", SiteGroup);
                if (!NativeInlineStub.SnapshotMatches(context.Memory, Rva, Bytes) ||
                    !NativeInlineStub.ReadLive(context.ModuleHandle, Rva, Bytes.Length).AsSpan().SequenceEqual(Bytes) ||
                    NativeInlineStub.ProbeDisplacement(address, Bytes.Length) != Bytes.Length)
                    throw new InvalidOperationException("Fire spread span changed at 99921.");
                handle = new HookHandle<X64InlineHook>();
                Group.Add(handle, address, Emit, Bytes.Length);
                var result = Group.Commit("Fire spread preparation failed.");
                void Verify(bool installed) => NativeInlineStub.Verify(handle, address, Bytes.Length, installed,
                    stub => Expected(stub), check => "Fire spread " + check + " at 99921");
                Verify(false);
                Group.Publish(result, typeof(FireSpreadNative), () => Verify(true));
                NativeApiLog.Info(log, "Fire spread reference-rva: 99921.");
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back)
        {
            ulong image = back - Rva - (uint)Bytes.Length;
            // Prepare the original six arguments. The accepted path still goes through
            // the Extender spawn hook at 9C120, including its ordinary jitter draw.
            foreach (var instruction in code) a.AddInstruction(instruction);
            var allow = a.CreateLabel();
            Gate(a, (ulong)retained, image + Stream, allow);
            // At the original call boundary RSP is aligned and has shadow space.
            // A suppressed attempt consumes the same initial draw, then rejoins
            // the direction increment. Never run target ignition or refresh here.
            a.mov(rcx, image + Stream); a.mov(rax, image + Advance); a.call(rax);
            a.AddUnrestrictedJmp(back + (uint)SpawnCall.Length);
            a.Label(ref allow); a.AddUnrestrictedJmp(back);
        }

        // ECX is the sign-extended source player. Only RAX/R11 and flags are
        // scratch. The low six bits of the existing draw belong to XY jitter.
        internal static void Gate(Assembler a, ulong table, ulong stream, Label allow)
        {
            a.test(ecx, ecx); a.jle(allow);
            a.cmp(ecx, Players); a.jg(allow);
            a.mov(r11, table); a.mov(r11d, __dword_ptr[r11 + rcx * 4]);
            a.cmp(r11d, Buckets); a.jae(allow);
            a.mov(rax, stream); a.movzx(eax, __word_ptr[rax + 2]);
            a.and(eax, 0x7FFF); a.shr(eax, 6);
            a.cmp(eax, r11d); a.jb(allow);
        }
    }
}
