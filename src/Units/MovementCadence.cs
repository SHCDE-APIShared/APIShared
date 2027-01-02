using System;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.Abstractions.Hooks.Transaction;
using PreparationCode = APIShared.Economy.ProductionGoodsReceivedNativeCode;
using RedBird.X64.Hooks;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Units
{
    /// <summary>Single native preparation stage before the simulation reads the unit movement deadline.</summary>
    public static unsafe class MovementCadence
    {
        internal const string SiteGroup = "Units.MovementCadence";
        internal const int Rva = 0x184203;
        internal static readonly byte[] Bytes = NativeInlineStub.Hex("410FBF8016090000410FBF88A2090000458B90A8090000");
        internal static NativeSiteSpan[] Spans() => new[] { new NativeSiteSpan(Rva, Bytes.Length, NativeSiteMode.Exclusive) };

        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static readonly HookHandle<X64InlineHook> Handle = new HookHandle<X64InlineHook>();
        private static IntPtr* slots;
        private static PreparationCode preparation;
        private static string writer;
        private static bool registering;

        /// <summary>Registers one process-lifetime writer on Unity during LibraryLoaded, before the first mission.
        /// The first successful owner wins. Duplicate, recursive, late or unavailable requests return false with a reason.</summary>
        /// <remarks>Trusted x64 emitters only. The generator runs once during registration. Emit a fall-through leaf
        /// with R8 = manager + one-based slot * 0x490 and R9D = slot. Only RAX, RCX, R10 and arithmetic flags
        /// are scratch. No calls, returns, external branches, stack or SIMD changes. APIShared appends RET and
        /// reads the resulting task bonus and delays. Keep embedded data valid for the process and disable via
        /// data only. Execution is synchronous on the simulation thread, without managed exception handling.
        /// All peers must apply the same policy. Registration never replaces an existing writer.
        /// The assembled preparation including the appended RET must fit in 4096 bytes.</remarks>
        public static bool TryRegisterPreparation(string ownerGuid, string registrationId, Action<Assembler> emit, out string reason)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid) || string.IsNullOrWhiteSpace(registrationId) || emit == null)
            { reason = "An owner GUID, registration ID and native preparation generator are required."; return false; }
            if (!EnsureReady(out reason)) return false;
            if (registering || preparation != null)
            { reason = "Movement preparation already reserved by " + writer; return false; }

            registering = true;
            writer = ownerGuid + "/" + registrationId;
            try
            {
                var candidate = BuildPreparation(emit);
                if (!NativeInlinePatchWindow.IsOpen)
                {
                    candidate.RollbackUnpublished();
                    reason = NativeInlinePatchWindow.ClosedReason;
                    return false;
                }
                candidate.Publish();
                preparation = candidate;
                Interlocked.Exchange(ref slots[0], candidate.Address);
                reason = string.Empty;
                return true;
            }
            catch (Exception error)
            {
                reason = "Movement preparation failed for " + writer + ": " + error.Message;
                return false;
            }
            finally
            {
                registering = false;
                if (preparation == null) writer = null;
            }
        }

        // A real movement generator exceeds RedBird's 2048-byte inline data boundary.
        // Reuse the receipt adapter's private one-page RW-to-RX allocation, with no data slot.
        internal static PreparationCode BuildPreparation(Action<Assembler> emit) =>
            new PreparationCode(a => { emit(a); a.ret(); });

        internal static bool EnsureReady(out string reason) =>
            UnitVariantValuesRuntime.EnsureInstalled(Install, out reason);

        internal static void PublishRunBonus(IntPtr table) => Interlocked.Exchange(ref slots[1], table);

        private static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (Publication.IsReady) return;
            Publication.ThrowIfUnavailable();
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase) ||
                !NativeInlineStub.SnapshotMatches(context.Memory, Rva, Bytes))
                throw new InvalidOperationException("Movement cadence needs the audited unit dispatcher.");
            ulong entry = (ulong)context.ModuleHandle.ToInt64() + Rva;
            NativeForeignPatchGuard.RequireUnpatched(entry, Bytes.Length, "Movement cadence", SiteGroup);
            if (NativeInlineStub.ProbeDisplacement(entry, Bytes.Length) != Bytes.Length)
                throw new InvalidOperationException("Movement cadence displacement changed.");
            try
            {
                slots = (IntPtr*)Marshal.AllocHGlobal(IntPtr.Size * 2);
                slots[0] = IntPtr.Zero;
                slots[1] = IntPtr.Zero;
                NativeInlineStub.ExpectedStub(entry, Bytes, Bytes.Length, Generate,
                    entry + NativeInlineStub.PreflightStubOffset, "Invalid cadence instructions.");
                Group.Claim(Spans());
                Group.Begin(context.Region);
                Group.Add(Handle, entry, Generate, Bytes.Length);
                var result = Group.Commit("Movement cadence preparation failed.");
                Verify(false);
                Group.Publish(result, typeof(MovementCadence), () => Verify(true));
                NativeApiLog.Info(log, "Movement cadence ready at reference RVA 0x184203, continuation 0x18421A.");

                void Verify(bool installed) => NativeInlineStub.Verify(Handle, entry, Bytes.Length, installed,
                    stub => NativeInlineStub.ExpectedStub(entry, Bytes, Bytes.Length, Generate, stub, "Invalid cadence instructions."),
                    check => "Movement cadence " + check + " differs at 0x184203.");
            }
            catch
            {
                Group.RollbackUnpublished(() => { Marshal.FreeHGlobal((IntPtr)slots); slots = null; });
                throw;
            }
        }

        private static void Generate(Assembler a, ReadOnlySpan<Instruction> original, ulong back)
        {
            if (original.Length != 3 || back != original[0].IP + (uint)Bytes.Length)
                throw new InvalidOperationException("Unexpected movement deadline continuation.");
            Emit(a, original, (ulong)slots);
        }

        // The backend appends the single continuation jump. All three displaced loads overwrite
        // their destinations. EDX (elapsed counter), R8 and R9 must survive both stages.
        internal static void Emit(Assembler a, ReadOnlySpan<Instruction> original, ulong cells)
        {
            var read = a.CreateLabel();
            a.pushfq();
            a.mov(rax, cells);
            a.mov(rax, __qword_ptr[rax]);
            a.test(rax, rax);
            a.je(read);
            a.call(rax);
            a.Label(ref read);
            a.AddInstruction(original[0]);
            RunBonusNative.EmitDeadlineScale(a, cells + 8);
            a.AddInstruction(original[1]);
            a.AddInstruction(original[2]);
            a.popfq();
        }
    }
}
