using System;
using System.Runtime.InteropServices;
using APIShared.Economy;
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
    internal static unsafe class RangedTimingNative
    {
        internal const string SiteGroup = "Units.RangedAttackFrameInterval";
        internal const int Rva = 0x183CE7;
        internal static readonly byte[] Bytes = NativeInlineStub.Hex("418B809C06000041038094060000");
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeInlineStubGroup Group = new NativeInlineStubGroup(SiteGroup, Publication);
        private static HookHandle<X64InlineHook> handle;
        private const int Capacity = 10000;
        private const int Firing = 6;
        internal const int FrameTicks = 3;

        // Only the simulation thread publishes and reads this derived table.
        // The native unit clock, including partial elapsed ticks, remains authoritative.
        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct Row
        {
            [FieldOffset(0)] internal uint Global;
            [FieldOffset(4)] internal eChimps Type;
            [FieldOffset(6)] internal ushort Owner;
            [FieldOffset(8)] internal int Delay;
        }
        private static Row* rows;

        internal static bool Supports(eChimps type) =>
            type == eChimps.CHIMP_TYPE_ARCHER || type == eChimps.CHIMP_TYPE_XBOWMAN ||
            type == eChimps.CHIMP_TYPE_ARAB_BOW || type == eChimps.CHIMP_TYPE_ARAB_GRENADIER ||
            type == eChimps.CHIMP_TYPE_BEDOUIN_AMBUSHER;

        internal static EffectBasis? Read(EffectSubject subject, EffectContext context)
        {
            if (subject.Domain != EffectDomain.Unit || !UnitAccess.TryGetById(subject.Id, out GameUnit* unit, out _) ||
                unit->r_GlobalId != subject.GlobalId || !Supports(unit->r_UnitChimp)) return null;
            return new EffectBasis(FrameTicks, FrameTicks);
        }

        internal static void Clear()
        {
            if (rows != null) new Span<Row>(rows, Capacity).Clear();
        }

        internal static void Refresh(EffectSession session, EffectSubject subject, eChimps type)
        {
            if (rows == null || subject.Id <= 0 || subject.Id >= Capacity) return;
            rows[subject.Id] = default;
            if (!Supports(type) || !session.Has(EffectCatalog.RangedAttackFrameInterval)) return;
            int ticks = session.Evaluate(subject, EffectCatalog.RangedAttackFrameInterval, FrameTicks);
            if (ticks != FrameTicks)
                rows[subject.Id] = new Row { Global = subject.GlobalId, Type = type,
                    Owner = (ushort)subject.Owner, Delay = ticks - 1 };
        }

        internal static NativeSiteSpan[] Spans() =>
            new[] { new NativeSiteSpan(Rva, Bytes.Length, NativeSiteMode.Exclusive) };

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            if (Publication.IsReady) return;
            Publication.ThrowIfUnavailable();
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Ranged timing needs the audited native image.");
            ulong image = unchecked((ulong)context.ModuleHandle.ToInt64());
            ulong address = image + Rva;
            try
            {
                if (rows == null) rows = (Row*)Marshal.AllocHGlobal(sizeof(Row) * Capacity);
                Clear();
                byte[] Expected(ulong stub) => NativeInlineStub.ExpectedStub(address, Bytes, Bytes.Length,
                    Emit, stub, "Ranged timing boundary differs.");
                Expected(image + NativeInlineStub.PreflightStubOffset);
                Group.Claim(Spans());
                Group.Begin(context.Region);
                NativeForeignPatchGuard.RequireUnpatched(address, Bytes.Length, "Ranged timing", SiteGroup);
                if (!NativeInlineStub.SnapshotMatches(context.Memory, Rva, Bytes) ||
                    !NativeInlineStub.ReadLive(context.ModuleHandle, Rva, Bytes.Length).AsSpan().SequenceEqual(Bytes) ||
                    NativeInlineStub.ProbeDisplacement(address, Bytes.Length) != Bytes.Length)
                    throw new InvalidOperationException("Ranged timing span changed at 183CE7.");
                handle = new HookHandle<X64InlineHook>();
                Group.Add(handle, address, Emit, Bytes.Length);
                var result = Group.Commit("Ranged timing preparation failed.");
                void Verify(bool installed) => NativeInlineStub.Verify(handle, address, Bytes.Length, installed,
                    stub => Expected(stub), check => "Ranged timing " + check + " at 183CE7");
                Verify(false);
                Group.Publish(result, typeof(RangedTimingNative), () => Verify(true));
                NativeApiLog.Info(log, "Ranged timing reference-rva: 183CE7.");
            }
            catch { Group.RollbackUnpublished(null); throw; }
        }

        private static void Emit(Assembler a, ReadOnlySpan<Instruction> code, ulong back)
        {
            EmitBody(a, code, (ulong)rows);
            a.AddUnrestrictedJmp(back);
        }

        // RAX is the current slot, R8 the manager plus slot stride. Only EAX and
        // ADD flags are outputs. Keep the original CMP and both advance paths.
        internal static void EmitBody(Assembler a, ReadOnlySpan<Instruction> code, ulong table)
        {
            var original = a.CreateLabel();
            var restore = a.CreateLabel();
            var add = a.CreateLabel();
            a.cmp(__word_ptr[r8 + 0x918], Firing);
            a.jne(original);
            // The first update still consumes the preceding action's delay.
            a.cmp(__word_ptr[r8 + 0x91C], Firing);
            a.jne(original);
            a.cmp(__dword_ptr[r8 + 0x69C], FrameTicks - 1);
            a.jne(original);
            a.cmp(rax, Capacity);
            a.jae(original);
            a.push(rdx);
            a.shl(rax, 4);
            a.mov(rdx, table);
            a.add(rax, rdx);
            a.mov(edx, __dword_ptr[rax]);
            a.test(edx, edx);
            a.je(restore);
            a.cmp(edx, __dword_ptr[r8 + 0x6F0]);
            a.jne(restore);
            a.mov(dx, __word_ptr[rax + 4]);
            a.cmp(dx, __word_ptr[r8 + 0x6E6]);
            a.jne(restore);
            a.mov(dx, __word_ptr[rax + 6]);
            a.cmp(dx, __word_ptr[r8 + 0x6EE]);
            a.jne(restore);
            a.mov(eax, __dword_ptr[rax + 8]);
            a.pop(rdx);
            a.jmp(add);
            a.Label(ref restore);
            a.pop(rdx);
            a.Label(ref original);
            WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(0, 1));
            a.Label(ref add);
            WorkerProductionBonusNativeAssembly.Replay(a, code.Slice(1));
        }
    }
}
