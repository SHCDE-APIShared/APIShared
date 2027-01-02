using System;
using System.Runtime.InteropServices;
using APIShared.Modifiers;
using APIShared.Economy;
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
    internal static unsafe class FireProtectionNative
    {
        internal const string SiteGroup = "Health.FireProtection";
        internal const int Rva = 0xC3CDE;
        internal static readonly byte[] Bytes = NativeInlineStub.Hex("664489AC311A0300006689843120030000");
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static HookHandle<X64InlineHook> handle;
        internal const int Basis = 2000;
        internal const int Direct = 0x15A2AF, Linked = 0x15A31A;
        internal static readonly byte[] DirectCall = NativeInlineStub.Hex("E8CC99F6FF");
        internal static readonly byte[] LinkedCall = NativeInlineStub.Hex("E86199F6FF");
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Resolve(int building);
        private static readonly Resolve Callback = Duration;

        private static int Duration(int building)
        {
            try
            {
                var session = GameEffects.Current;
                var key = EffectCatalog.FireProtection;
                if (session != null && session.Has(key) &&
                    GameEffects.TryGet(EffectDomain.Building, building, out var target) && target.Owner > 0 &&
                    target.Owner <= GamePlayerManagerAPI.MAX_PLAYERS)
                    return session.Evaluate(target, key, Basis);
            }
            catch (Exception error) { HealthRuntime.Report("fire protection", error); }
            return Basis;
        }

        internal static NativeSiteSpan[] Spans() => new[] {
            new NativeSiteSpan(Rva, Bytes.Length, NativeSiteMode.Exclusive),
            new NativeSiteSpan(Direct, DirectCall.Length, NativeSiteMode.Observe),
            new NativeSiteSpan(Linked, LinkedCall.Length, NativeSiteMode.Observe)
        };

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (Publication.IsReady) return;
            Publication.ThrowIfUnavailable();
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Fire protection needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            ulong address = image + Rva;
            try
            {
                void CheckDependency(int rva, byte[] expected)
                {
                    if (!NativeInlineStub.SnapshotMatches(context.Memory, rva, expected) ||
                        !NativeInlineStub.ReadLive(context.ModuleHandle, rva, expected.Length).AsSpan().SequenceEqual(expected))
                        throw new InvalidOperationException("Fire protection dependency changed at " + rva.ToString("X"));
                }
                CheckDependency(Direct, DirectCall);
                CheckDependency(Linked, LinkedCall);
                byte[] Expected(ulong stub) => NativeInlineStub.ExpectedStub(address, Bytes, Bytes.Length,
                    Emit, stub, "Fire protection boundary differs.");
                Expected(image + NativeInlineStub.PreflightStubOffset);
                Group.Claim(Spans());
                Group.Begin(context.Region);
                NativeForeignPatchGuard.RequireUnpatched(address, Bytes.Length, "Fire protection", SiteGroup);
                if (!NativeInlineStub.SnapshotMatches(context.Memory, Rva, Bytes) ||
                    !NativeInlineStub.ReadLive(context.ModuleHandle, Rva, Bytes.Length).AsSpan().SequenceEqual(Bytes) ||
                    NativeInlineStub.ProbeDisplacement(address, Bytes.Length) != Bytes.Length)
                    throw new InvalidOperationException("Fire protection span changed at C3CDE.");
                handle = new HookHandle<X64InlineHook>();
                Group.Add(handle, address, Emit, Bytes.Length);
                var result = Group.Commit("Fire protection preparation failed.");
                void Verify(bool installed) => NativeInlineStub.Verify(handle, address, Bytes.Length, installed,
                    stub => Expected(stub), check => "Fire protection " + check + " at C3CDE");
                Verify(false);
                Group.Publish(result, typeof(FireProtectionNative), () => Verify(true));
                NativeApiLog.Info(log, "Fire protection reference-rva: C3CDE.");
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back)
        {
            ulong image = back - Rva - (uint)Bytes.Length;
            EmitDuration(a, image, unchecked((ulong)Marshal.GetFunctionPointerForDelegate(Callback).ToInt64()));
            foreach (var instruction in code) a.AddInstruction(instruction);
            a.AddUnrestrictedJmp(back);
        }

        // C3C80 pushes RSI and reserves 0x50 bytes. EDX still holds the building ID.
        // Leave the independent C660C building update and unknown callers untouched.
        internal static void EmitDuration(Assembler a, ulong image, ulong callback)
        {
            var water = a.CreateLabel();
            var done = a.CreateLabel();
            WorkerProductionHotAssembly.PushAll(a);
            a.mov(rax, __qword_ptr[rsp + 128 + 0x58]);
            a.mov(rcx, image + Direct + 5); a.cmp(rax, rcx); a.je(water);
            a.mov(rcx, image + Linked + 5); a.cmp(rax, rcx); a.jne(done);
            a.Label(ref water);
            WorkerProductionHotAssembly.BeginEffectCall(a);
            a.mov(ecx, edx); a.mov(rax, callback); a.call(rax);
            WorkerProductionHotAssembly.RestoreEffectVectors(a);
            a.mov(rsp, r14);
            a.mov(__word_ptr[rsp + 112], ax); // saved AX, consumed by the cooldown store
            a.Label(ref done);
            WorkerProductionHotAssembly.PopAll(a);
        }
    }
}
