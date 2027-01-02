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
    internal static unsafe class DiseaseDurationNative
    {
        internal const string SiteGroup = "Health.DiseaseDuration";
        internal const int Rva = 0x9A16C;
        internal static readonly byte[] Bytes = NativeInlineStub.Hex("B82003000041895418146641398418D0000000");
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static HookHandle<X64InlineHook> handle;
        internal const int Basis = 800;
        // Age is signed. Phase 1016 can revisit this compare for three more updates.
        internal const int Maximum = short.MaxValue - 3;
        private static Func<int> permanent;
        private static Func<uint, bool> excluded;
        [ThreadStatic] private static int[] cache;
        [ThreadStatic] private static int cachedBase;
        [ThreadStatic] private static EffectInstance[] cachedEffects;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Resolve(int player, uint globalId);
        private static readonly Resolve Callback = Duration;

        internal static bool Register(Func<int> lifetime, Func<uint, bool> exempt, out string reason)
        {
            if (lifetime == null || exempt == null || permanent != null)
            { reason = "Disease duration needs one permanent provider and an exemption predicate."; return false; }
            if (!Units.UnitVariantValuesRuntime.EnsureInstalled(Install, out reason)) return false;
            permanent = lifetime;
            excluded = exempt;
            return true;
        }

        internal static int Permanent => Math.Max(1, Math.Min(Maximum, permanent?.Invoke() ?? Basis));

        internal static void Invalidate()
        {
            cachedEffects = null;
            cachedBase = 0;
        }

        private static int Duration(int player, uint globalId)
        {
            try
            {
                if (excluded != null && excluded(globalId)) return Basis;
                return Evaluate(GameEffects.Current, player, Permanent);
            }
            catch (Exception error) { HealthRuntime.Report("disease duration", error); return Basis; }
        }

        internal static int Evaluate(EffectSession session, int player, int baseline)
        {
            if (session == null || player <= 0 || player > GamePlayerManagerAPI.MAX_PLAYERS) return baseline;
            // Session edits, including suspension and restored saves, replace the immutable snapshot.
            var effects = session.Instances;
            if (effects.Length == 0) return baseline;
            if (cachedEffects != effects || cachedBase != baseline)
            {
                if (cache == null) cache = new int[GamePlayerManagerAPI.MAX_PLAYERS + 1];
                else Array.Clear(cache, 0, cache.Length);
                cachedEffects = effects;
                cachedBase = baseline;
            }
            if (cache[player] == 0)
                cache[player] = session.Evaluate(EffectSubject.Player(player), EffectCatalog.DiseaseDuration, baseline);
            return cache[player];
        }

        internal static NativeSiteSpan[] Spans() => new[] {
            new NativeSiteSpan(Rva, Bytes.Length, NativeSiteMode.Exclusive)
        };

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (Publication.IsReady) return;
            Publication.ThrowIfUnavailable();
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Disease duration needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            ulong address = image + Rva;
            try
            {
                byte[] Expected(ulong stub) => NativeInlineStub.ExpectedStub(address, Bytes, Bytes.Length,
                    Emit, stub, "Disease duration boundary differs.");
                Expected(image + NativeInlineStub.PreflightStubOffset);
                Group.Claim(Spans());
                Group.Begin(context.Region);
                NativeForeignPatchGuard.RequireUnpatched(address, Bytes.Length, "Disease duration", SiteGroup);
                if (!NativeInlineStub.SnapshotMatches(context.Memory, Rva, Bytes) ||
                    !NativeInlineStub.ReadLive(context.ModuleHandle, Rva, Bytes.Length).AsSpan().SequenceEqual(Bytes) ||
                    NativeInlineStub.ProbeDisplacement(address, Bytes.Length) != Bytes.Length)
                    throw new InvalidOperationException("Disease duration span changed at 9A16C.");
                handle = new HookHandle<X64InlineHook>();
                Group.Add(handle, address, Emit, Bytes.Length);
                var result = Group.Commit("Disease duration preparation failed.");
                void Verify(bool installed) => NativeInlineStub.Verify(handle, address, Bytes.Length, installed,
                    stub => Expected(stub), check => "Disease duration " + check + " at 9A16C");
                Verify(false);
                Group.Publish(result, typeof(DiseaseDurationNative), () => Verify(true));
                NativeApiLog.Info(log, "Disease duration reference-rva: 9A16C.");
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back)
        {
            // Type 22 only. R8 + RBX is the active record. Preserve the frame store
            // and the flags of the signed age comparison for the original JL.
            WorkerProductionHotAssembly.PushAll(a);
            WorkerProductionHotAssembly.BeginEffectCall(a);
            a.movsx(ecx, __word_ptr[r8 + rbx + 0x40]);
            a.mov(edx, __dword_ptr[r8 + rbx + 0x44]);
            a.mov(rax, unchecked((ulong)Marshal.GetFunctionPointerForDelegate(Callback).ToInt64()));
            a.call(rax);
            WorkerProductionHotAssembly.RestoreEffectVectors(a);
            a.mov(rsp, r14);
            a.mov(__qword_ptr[rsp + 112], rax);
            WorkerProductionHotAssembly.PopAll(a);
            a.AddInstruction(code[1]);
            a.AddInstruction(code[2]);
            a.AddUnrestrictedJmp(back);
        }
    }
}
