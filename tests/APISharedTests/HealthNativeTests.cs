using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using APIShared;
using APIShared.Health;
using APIShared.Internal;
using System.Linq;
using APIShared.NativeSites;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.Abstractions.Hooks;
using RedBird.Backends.NativeX64;
using RedBird.X64.Assembly;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    // Private executable fixtures only. No game code or process-wide observer is installed here.
    [TestClass, DoNotParallelize]
    public sealed class HealthNativeTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void InitializeFixture(IntPtr manager, int unitId, int type);

        [TestMethod]
        public void CanonicalInitializerAndInstalledHealthInteropMatchAuditedContract()
        {
            string native = Path.Combine(InstalledTestEnvironment.GameDirectory(),
                "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll");
            byte[] bytes = File.ReadAllBytes(native);
            using (var sha = SHA256.Create())
                Assert.AreEqual(ApiSharedRuntime.SupportedHash, BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", ""));
            CollectionAssert.AreEqual(HealthNativeObserver.Entry, AtRva(bytes, HealthNativeObserver.Rva, HealthNativeObserver.Entry.Length),
                "The complete initializer prefix, not only the ten displaced bytes, is native-hash-bound.");

            // Exercise the production guard against the real installed Extender assembly,
            // including every HP/cache/link field, field signedness and complete record stride.
            HealthNativeObserver.ValidateLayout();
            CollectionAssert.AreEqual(APIShared.Units.MovementCadence.Bytes, AtRva(bytes, 0x184203, 23));
            for (int site = 0; site < APIShared.Economy.ProductionSpeedNative.Rvas.Length; site++)
            {
                var expected = APIShared.Economy.ProductionSpeedNative.Bytes[site];
                CollectionAssert.AreEqual(expected, AtRva(bytes, APIShared.Economy.ProductionSpeedNative.Rvas[site], expected.Length));
            }
            CollectionAssert.AreEqual(DiseaseDurationNative.Bytes, AtRva(bytes, DiseaseDurationNative.Rva, DiseaseDurationNative.Bytes.Length));
            CollectionAssert.AreEqual(FireProtectionNative.Bytes, AtRva(bytes, FireProtectionNative.Rva, FireProtectionNative.Bytes.Length));
            CollectionAssert.AreEqual(FireProtectionNative.DirectCall, AtRva(bytes, FireProtectionNative.Direct, FireProtectionNative.DirectCall.Length));
            CollectionAssert.AreEqual(FireProtectionNative.LinkedCall, AtRva(bytes, FireProtectionNative.Linked, FireProtectionNative.LinkedCall.Length));
            CollectionAssert.AreEqual(FireSpreadNative.Bytes, AtRva(bytes, FireSpreadNative.Rva, FireSpreadNative.Bytes.Length));
            CollectionAssert.AreEqual(FireSpreadNative.SpawnCall, AtRva(bytes, FireSpreadNative.Rva + FireSpreadNative.Bytes.Length, 5));
            CollectionAssert.AreEqual(FireSpreadNative.AdvanceBytes, AtRva(bytes, FireSpreadNative.Advance, FireSpreadNative.AdvanceBytes.Length));
            for (int site = 0; site < APIShared.Units.RunBonusNative.Rvas.Length; site++)
            {
                var expected = APIShared.Units.RunBonusNative.Bytes[site];
                CollectionAssert.AreEqual(expected, AtRva(bytes, APIShared.Units.RunBonusNative.Rvas[site], expected.Length));
            }
            foreach (var span in APIShared.Units.AimNative.Spans())
                CollectionAssert.AreEqual(APIShared.Units.AimNative.Bytes[span.Rva == 0x1808CC ? 0 : 1],
                    AtRva(bytes, span.Rva, span.Length));
            var detection = APIShared.Units.DetectionRangeNative.Bytes;
            CollectionAssert.AreEqual(detection, AtRva(bytes, APIShared.Units.DetectionRangeNative.Rva, detection.Length));
            CollectionAssert.AreEqual(DetectionRangeTests.Crew,
                AtRva(bytes, APIShared.Units.DetectionRangeNative.CrewTable, 39));
            var melee = APIShared.Units.MeleeTimingNative.Bytes;
            CollectionAssert.AreEqual(melee, AtRva(bytes, APIShared.Units.MeleeTimingNative.Rva, melee.Length));
            var gate = APIShared.Units.RangedTimingNative.Bytes;
            CollectionAssert.AreEqual(gate, AtRva(bytes, APIShared.Units.RangedTimingNative.Rva, gate.Length));
            var handlers = new (SHCDESE.Interop.eChimps Type, int Handler)[]
            {
                (SHCDESE.Interop.eChimps.CHIMP_TYPE_ARCHER, 0x13F540),
                (SHCDESE.Interop.eChimps.CHIMP_TYPE_XBOWMAN, 0x141DA0),
                (SHCDESE.Interop.eChimps.CHIMP_TYPE_ARAB_BOW, 0x167D40),
                (SHCDESE.Interop.eChimps.CHIMP_TYPE_ARAB_SLINGER, 0x16B220),
                (SHCDESE.Interop.eChimps.CHIMP_TYPE_ARAB_GRENADIER, 0x170570),
                (SHCDESE.Interop.eChimps.CHIMP_TYPE_BEDOUIN_AMBUSHER, 0x1768A0)
            };
            foreach (var pair in handlers)
            {
                Assert.IsTrue(APIShared.Units.RangedTimingNative.Supports(pair.Type));
                var entry = AtRva(bytes, 0x321CB0 + 8 * (int)pair.Type, 8);
                Assert.AreEqual(0x180000000L + pair.Handler, BitConverter.ToInt64(entry, 0), pair.Type.ToString());
            }
        }

        [TestMethod]
        public void ActualObserverBackendDisplacesTenBytesExecutesOriginalAndValidatesFullContinuation()
        {
            using (var target = ExecutableFunction.Create(a => {
                a.db(HealthNativeObserver.Entry);
                // Harmless replacement for the native body after the exact complete prologue.
                a.mov(__dword_ptr[rcx], edx); a.mov(__dword_ptr[rcx + 4], r8d);
                a.inc(__dword_ptr[rcx + 8]);
                a.add(rsp, 32); a.pop(r14); a.ret();
            }))
            {
                IntPtr output = Marshal.AllocHGlobal(16);
                NativeDetour<InitializeFixture> hook = null;
                int calls = 0, observedId = 0, observedType = 0; IntPtr observedManager = IntPtr.Zero;
                var callback = new InitializeFixture((manager, id, type) => {
                    calls++; observedManager = manager; observedId = id; observedType = type;
                    hook.Original(manager, id, type);
                });
                try
                {
                    for (int i = 0; i < 16; i += 4) Marshal.WriteInt32(output, i, 0);
                    var request = new DetourRequest<InitializeFixture> {
                        Name = "Private HP initializer fixture", Callback = callback,
                        TargetAddress = unchecked((ulong)target.EntryPoint.ToInt64())
                    };
                    // Use the production backend's exact policy, adjusting only startup thread suspension.
                    // No other thread can execute this private fixture, so disposal below is safe.
                    var backend = new NativeDetourBackend(HealthNativeObserver.Backend.Options with { SuspendThreadsDuringPatch = false });
                    Assert.AreEqual(DetourScheme.Indirect, backend.Options.AllowedSchemes);
                    Assert.IsFalse(backend.Options.FollowJumps);
                    hook = (NativeDetour<InitializeFixture>)backend.CreateDetour(in request);
                    NativeIndirectEntry.Validate(hook, target.EntryPoint, HealthNativeObserver.Entry, false);
                    Assert.AreEqual(10, hook.DisplacedByteCount);
                    var invoke = Marshal.GetDelegateForFunctionPointer<InitializeFixture>(target.EntryPoint);
                    invoke(output, 7, -3);
                    Assert.AreEqual(0, calls); Assert.AreEqual(1, Marshal.ReadInt32(output, 8));
                    hook.Enable(); NativeIndirectEntry.Validate(hook, target.EntryPoint, HealthNativeObserver.Entry);
                    Marshal.WriteInt32(output, 8, 0);
                    invoke(output, -123, 85);
                    Assert.AreEqual(1, calls); Assert.AreEqual(output, observedManager);
                    Assert.AreEqual(-123, observedId); Assert.AreEqual(85, observedType);
                    Assert.AreEqual(-123, Marshal.ReadInt32(output)); Assert.AreEqual(85, Marshal.ReadInt32(output, 4));
                    Assert.AreEqual(1, Marshal.ReadInt32(output, 8), "The callback must reach its original exactly once.");
                    for (int offset = 10; offset < HealthNativeObserver.Entry.Length; offset++)
                    {
                        byte original = Marshal.ReadByte(target.EntryPoint, offset);
                        try
                        {
                            Marshal.WriteByte(target.EntryPoint, offset, (byte)(original ^ 1));
                            Assert.ThrowsExactly<InvalidOperationException>(() =>
                                NativeIndirectEntry.Validate(hook, target.EntryPoint, HealthNativeObserver.Entry),
                                "An altered continuation byte must fail validation at offset " + offset);
                        }
                        finally { Marshal.WriteByte(target.EntryPoint, offset, original); }
                    }
                    NativeIndirectEntry.Validate(hook, target.EntryPoint, HealthNativeObserver.Entry);
                    GC.KeepAlive(invoke); GC.KeepAlive(callback);
                }
                finally { hook?.Dispose(); Marshal.FreeHGlobal(output); }
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int AttackFixture(IntPtr manager, int damage);

        [TestMethod]
        public unsafe void SpecialFireUsesTheLiveMaximumEvenWithoutDamageCallbacks()
        {
            long flags = 0;
            ulong address = (ulong)&flags;
            var fire = DamageNative.FireSites.Single(s => s.Rva == DamageNative.BuildingFire);
            var reset = DamageNative.FireSites.Single(s => s.Rva == DamageNative.FireReset);
            using (var code = ExecutableFunction.Create(a => {
                a.push(rsi); a.push(rbx);
                a.mov(rbx, rcx); a.mov(rdx, rcx); a.mov(esi, 490);
                DamageNative.Emit(a, NativeInlineStub.Decode(fire.Bytes, (ulong)fire.Rva, "fire"), fire.Rva, address, 0);
                var done = a.CreateLabel();
                a.jge(done);
                a.xor(eax, eax);
                DamageNative.Emit(a, NativeInlineStub.Decode(reset.Bytes, (ulong)reset.Rva, "reset"), reset.Rva, address, 0);
                a.Label(ref done); a.movsx(eax, __word_ptr[rbx + 0x168]);
                a.pop(rbx); a.pop(rsi); a.ret();
            }))
            {
                var invoke = Marshal.GetDelegateForFunctionPointer<AttackFixture>(code.EntryPoint);
                byte* data = stackalloc byte[0x16C];
                short* current = (short*)(data + 0x168);
                ushort* maximum = (ushort*)(data + 0x16A);
                *maximum = 250; *current = 250;
                Assert.AreEqual(500, invoke((IntPtr)data, 0), "Dormant code must keep the original constants.");
                flags = 1L << 32;
                foreach (ushort max in new ushort[] { 1, 49, 250, 499, 500, 1000, 32767 })
                {
                    *maximum = max;
                    int threshold = (max * 49 + 49) / 50;
                    if (threshold < max)
                    {
                        *current = (short)(threshold + 1);
                        Assert.AreEqual(threshold, invoke((IntPtr)data, 0));
                    }
                    *current = (short)threshold;
                    Assert.AreEqual((int)max, invoke((IntPtr)data, 0));
                }
            }
        }

        [TestMethod]
        public unsafe void DamageSpansMatchImageAndMeleePreservesOriginalWhenDisabled()
        {
            string path = Path.Combine(InstalledTestEnvironment.GameDirectory(),
                "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll");
            DamageNative.ValidateLayout();
            var bytes = File.ReadAllBytes(path);
            int demand = 0, calls = 0, before = 0, after = 0;
            ulong address = (ulong)&demand;
            DamageNative.Handler handler = (site, post, frame) => {
                calls++;
                if (post == 0) { before = (int)frame[0]; frame[0] = 7; }
                else after = (int)frame[7];
            };
            ulong callback = (ulong)Marshal.GetFunctionPointerForDelegate(handler).ToInt64();
            foreach (var site in DamageNative.Sites.Concat(DamageNative.DirectSites).Concat(DamageNative.FireSites))
            {
                var expected = site.Bytes.Concat(site.Next).ToArray();
                CollectionAssert.AreEqual(expected, AtRva(bytes, site.Rva, expected.Length), site.Rva.ToString("X"));
                var original = NativeInlineStub.Decode(site.Bytes, (ulong)site.Rva, "Bad damage boundary");
                using (var probe = ExecutableFunction.Create(a => { a.db(expected); a.ret(); }))
                    Assert.AreEqual(site.Bytes.Length, NativeInlineStub.ProbeDisplacement((ulong)probe.EntryPoint.ToInt64(),site.Bytes.Length));
                using (var code = ExecutableFunction.Create(a => {
                    a.push(rsi); a.push(r12); a.push(r15);
                    a.mov(rsi,rcx); a.xor(r12d,r12d); a.mov(r15d,edx);
                    DamageNative.Emit(a,original,site.Rva,address,callback);
                    a.mov(eax,r8d); a.pop(r15); a.pop(r12); a.pop(rsi); a.ret();
                }))
                {
                    if (site.Rva != DamageNative.Melee) continue;
                    var invoke = Marshal.GetDelegateForFunctionPointer<AttackFixture>(code.EntryPoint);
                    byte* data = stackalloc byte[0xA24];
                    int* hp = (int*)(data + 0xA20);
                    *hp = 100;
                    Assert.AreEqual(80,invoke((IntPtr)data,20));
                    Assert.AreEqual(0,calls);
                    demand = 1;
                    Assert.AreEqual(73,invoke((IntPtr)data,20));
                    Assert.AreEqual(73,*hp);
                    Assert.AreEqual(20,before);
                    Assert.AreEqual(73,after);
                    Assert.AreEqual(2,calls);
                }
            }
            GC.KeepAlive(handler);
        }

        private static byte[] AtRva(byte[] image, int rva, int length)
        {
            int pe = BitConverter.ToInt32(image, 0x3C);
            int sectionTable = pe + 24 + BitConverter.ToUInt16(image, pe + 20);
            for (int i = 0; i < BitConverter.ToUInt16(image, pe + 6); i++)
            {
                int section = sectionTable + i * 40, start = BitConverter.ToInt32(image, section + 12);
                int size = BitConverter.ToInt32(image, section + 16);
                if (rva < start || rva + length > start + size) continue;
                var result = new byte[length];
                Array.Copy(image, BitConverter.ToInt32(image, section + 20) + rva - start, result, 0, length);
                return result;
            }
            throw new InvalidOperationException("The audited HP initializer is outside native file sections.");
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int GateProbe(IntPtr slot, int hp, int mode, int damage);

        [TestMethod]
        public unsafe void DirectDamageSharesOneBranchWithDrawbridgeProtection()
        {
            var site = DamageNative.DirectSites.Single();
            var original = NativeInlineStub.Decode(site.Bytes, (ulong)site.Rva, "Direct damage");
            byte* state = stackalloc byte[DamageNative.StateSize];
            new Span<byte>(state, DamageNative.StateSize).Clear();
            ulong address = (ulong)state;
            byte* slot = stackalloc byte[0x170];
            int hits = 0;
            DamageNative.Handler handler = (id, post, frame) =>
            {
                if (post == 0) frame[6] /= 2;
                else
                {
                    if (frame[6] == 0) frame[15] &= ~0x40UL;
                    ++hits;
                }
            };
            ulong callback = (ulong)Marshal.GetFunctionPointerForDelegate(handler).ToInt64();
            using (var probe = ExecutableFunction.Create(a =>
            {
                a.push(r15); a.push(rbp); a.push(r13);
                a.mov(r15, rcx); a.xor(ebp, ebp); a.mov(r13d, r8d);
                DamageNative.Emit(a, original, site.Rva, address, callback);
                a.sete(al); a.movzx(eax, al);
                a.pop(r13); a.pop(rbp); a.pop(r15); a.ret();
            }))
            {
                var invoke = Marshal.GetDelegateForFunctionPointer<GateProbe>(probe.EntryPoint);
                foreach (var type in new[] { SHCDESE.Interop.eStructs.STRUCT_GATE_MAIN,
                    SHCDESE.Interop.eStructs.STRUCT_GATE_INNER, SHCDESE.Interop.eStructs.STRUCT_DRAWBRIDGE })
                foreach (int requests in new[] { 0, 1, 2, 0 })
                foreach (int callbacks in new[] { 0, 1 })
                foreach (int mode in new[] { 0, 1, 2 })
                foreach (int damage in new[] { 1, 19, 20, 21, 40, 42 })
                {
                    *(ushort*)(slot + 0x12E) = (ushort)type;
                    *(int*)state = callbacks;
                    *(int*)(state + DamageNative.Requests) = requests;
                    int loss = callbacks == 0 ? damage : damage / 2;
                    bool protect = requests > 0 && mode == 1 && loss > 0 && loss < 20 &&
                        type != SHCDESE.Interop.eStructs.STRUCT_DRAWBRIDGE;
                    int saved = *(int*)(state + DamageNative.Protected);
                    hits = 0;
                    Assert.AreEqual(mode == 1 && loss > 0 && !protect ? 1 : 0,
                        invoke((IntPtr)slot, 20, mode, damage));
                    Assert.AreEqual(20 - loss, (int)*(short*)(slot + 0x168));
                    Assert.AreEqual(callbacks, hits);
                    Assert.AreEqual(saved + (protect ? 1 : 0), *(int*)(state + DamageNative.Protected));
                }
            }
            GC.KeepAlive(handler);
        }
    }
}
