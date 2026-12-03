using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using APIShared.Economy;
using Iced.Intel;
using RedBird.X64.Extensions;
using SHCDESE.Interop;
using static Iced.Intel.AssemblerRegisters;

internal static partial class Program
{
    private static void TestArmorerZeroRetirement()
    {
        const int physicalSlot = 1, ambientSlot = 2, workshopSlot = 3, generation = 473;
        const int unitsRva = WorkerProductionBonusNativeDefinition.UnitManagerRva;
        const int cargoOffset = WorkerProductionBonusNativeDefinition.CarriedOffset;
        int physical = unitsRva + physicalSlot * UnitStride;
        int ambient = unitsRva + ambientSlot * UnitStride;
        ulong imageBase = Address(0);
        var site = WeaponProductionNativeDefinition.Roles.Single(r => r.Worker == eChimps.CHIMP_TYPE_ARMOURER)
            .Sites.Single(s => s.Operation == WeaponProductionNativeOperation.Complete);
        var original = WorkerProductionBonusNativeDefinition.Decode(site.Bytes, Address(site.Rva));
        Check(original.Length == 2 && site.Rva == 0x13DB8C &&
            At(site.Rva, site.Bytes.Length).SequenceEqual(site.Bytes), "The Armorer completion fixture starts at the exact native site.");
        int back = site.Rva + site.Bytes.Length;
        int busy = (int)(original[1].NearBranchTarget - imageBase);
        int demandSize = WeaponProductionNativeDefinition.MaxBuildingId + 1;
        var fields = new (int Address, int Width)[]
        {
            (WorkerProductionBonusNativeDefinition.CurrentUnitRva, 4),
            (physical + WorkerProductionHotAssembly.GlobalIdOffset, 4),
            (ambient + WorkerProductionHotAssembly.GlobalIdOffset, 4),
            (physical + WeaponProductionNativeDefinition.LinkedBuildingOffset, 2),
            (ambient + WeaponProductionNativeDefinition.LinkedBuildingOffset, 2),
            (physical + cargoOffset, 2), (ambient + cargoOffset, 2)
        };
        var snapshots = fields.Select(field => Read(field.Address, field.Width)).ToArray();
        IntPtr state = Marshal.AllocHGlobal(demandSize + 20);
        try
        {
            Marshal.Copy(new byte[demandSize + 20], 0, state, demandSize + 20);
            IntPtr enabled = state + demandSize;
            IntPtr count = enabled + 4;
            IntPtr seenSlot = count + 4;
            IntPtr seenGeneration = seenSlot + 4;
            IntPtr legacyCount = seenGeneration + 4;
            using var nativeObservation = new Code(a =>
            {
                a.mov(rax, unchecked((ulong)count.ToInt64())); a.inc(__dword_ptr[rax]);
                a.mov(rax, unchecked((ulong)seenSlot.ToInt64())); a.mov(__dword_ptr[rax], ecx);
                a.mov(rax, unchecked((ulong)seenGeneration.ToInt64())); a.mov(__dword_ptr[rax], edx);
                a.xor(ecx, ecx); a.xor(edx, edx); a.xor(r8d, r8d); a.xor(r9d, r9d);
                a.xor(r10d, r10d); a.xor(r11d, r11d);
                for (int i = 0; i < 6; i++) a.pxor(Simd[i], Simd[i]);
                a.ret();
            });
            using var legacyObservation = new Code(a =>
            {
                a.mov(rax, unchecked((ulong)legacyCount.ToInt64())); a.inc(__dword_ptr[rax]); a.ret();
            });
            ulong legacy = unchecked((ulong)legacyObservation.Address.ToInt64());
            ulong retire = unchecked((ulong)nativeObservation.Address.ToInt64());
            ulong gate = unchecked((ulong)enabled.ToInt64());
            ulong demand = unchecked((ulong)state.ToInt64());

            using var harness = new MachineHarness(a =>
                WeaponProductionNativeAssembly.Generate(a, original, Address(back), site, imageBase,
                    gate, demand, legacy, armorerEmptyCallback: retire),
                new Dictionary<int, int> { [back] = 1, [busy] = 2 });

            // Leave ambient identity at a different valid worker and no admitted
            // home. Both the original zero comparison and the new observation must
            // still refer to the actor carried by the physical native registers.
            Put(WorkerProductionBonusNativeDefinition.CurrentUnitRva, ambientSlot);
            Put(physical + WorkerProductionHotAssembly.GlobalIdOffset, generation);
            Put(ambient + WorkerProductionHotAssembly.GlobalIdOffset, generation + 1);
            Word(ambient + cargoOffset, 0);
            Word(ambient + WeaponProductionNativeDefinition.LinkedBuildingOffset, 0);
            Word(physical + WeaponProductionNativeDefinition.LinkedBuildingOffset, 0);
            Marshal.WriteByte(state, workshopSlot, 1);
            const int optIn = WeaponProductionNativeAssembly.ArmorerEmptyRetirementDemand;

            void Exercise(int mode, int cargo, int threshold = 0, int managerDelta = 0, int offsetDelta = 0,
                int claimedSlot = physicalSlot, int expected = 0, int expectedLegacy = 0)
            {
                Marshal.WriteInt32(enabled, mode);
                Marshal.WriteInt32(count, 0); Marshal.WriteInt32(legacyCount, 0);
                Marshal.WriteInt32(seenSlot, 0); Marshal.WriteInt32(seenGeneration, 0);
                Word(physical + cargoOffset, cargo);
                int nativeCell = physical + cargoOffset + managerDelta + offsetDelta;
                Word(nativeCell, cargo);
                harness.ResetInput();
                harness.Set(5, (ulong)threshold);
                harness.Set(13, Address(unitsRva + managerDelta));
                harness.Set(14, (ulong)(physicalSlot * UnitStride + offsetDelta));
                harness.Set(15, (ulong)claimedSlot);
                harness.Run();
                Check(harness.Marker == (cargo > threshold ? 2 : 1) && Word(nativeCell) == cargo,
                    "The exact Armorer footer preserves its original signed comparison and native quantity.");
                Check(Marshal.ReadInt32(count) == expected && Marshal.ReadInt32(legacyCount) == expectedLegacy,
                    "Only the intended retirement and legacy observers run.");
                if (expected != 0)
                    Check(Marshal.ReadInt32(seenSlot) == physicalSlot && Marshal.ReadInt32(seenGeneration) == generation,
                        "Retirement identifies the native physical actor independently of ambient state.");
                harness.CheckPreserved();
            }

            Exercise(optIn, 0, expected: 1);
            Console.WriteLine("ARMORER-ZERO native=1 legacy=0 terminal=" + Marshal.ReadInt32(count));
            Exercise(0, 0);
            Exercise(1, 0);
            Exercise(optIn, 1);
            Exercise(optIn, -1);
            Exercise(optIn, 0, threshold: 1);
            Exercise(optIn, 0, managerDelta: UnitStride);
            Exercise(optIn, 0, offsetDelta: UnitStride);
            Exercise(optIn, 0, claimedSlot: 0);
            Word(ambient + WeaponProductionNativeDefinition.LinkedBuildingOffset, workshopSlot);
            Exercise(1, 0, expectedLegacy: 1);
            Exercise(optIn, 0, expected: 1, expectedLegacy: 1);
            Word(ambient + WeaponProductionNativeDefinition.LinkedBuildingOffset, 0);

            // Compose the existing zero-departure owner with the actual completion
            // generator and the same native continuation. No game hook is installed.
            var departure = WorkerProductionBonusNativeDefinition.Sites.Single(s => s.Name == "Armourer");
            Check(departure.FooterRva == site.Rva && At(departure.Rva, departure.Length).SequenceEqual(departure.OriginalBytes),
                "The exact post-output Armorer departure enters the tested completion footer.");
            var postOutput = WorkerProductionBonusNativeDefinition.Decode(departure.OriginalBytes, Address(departure.Rva));
            int departureBack = departure.Rva + departure.Length;
            using var completion = new Code(a => WeaponProductionNativeAssembly.Generate(a, original, Address(back), site,
                imageBase, gate, demand, legacy, armorerEmptyCallback: retire));
            byte[] priorFooter = Read(site.Rva, 16);
            var jump = new Assembler(64);
            jump.AddUnrestrictedJmp(unchecked((ulong)completion.Address.ToInt64()));
            Copy(site.Rva, WorkerProductionBonusNativeAssembly.Assemble(jump, Address(site.Rva)));
            try
            {
                using var chained = new MachineHarness(a => WorkerProductionBonusNativeAssembly.Generate(a,
                    postOutput, Address(departureBack), departure, imageBase, gate, Address(WorkerProductionBonusNativeDefinition.ModeRva),
                    Address(unitsRva), Address(WorkerProductionBonusNativeDefinition.CurrentUnitRva), readyAddress: gate),
                    new Dictionary<int, int> { [back] = 1, [busy] = 2, [departureBack] = 3 });
                Put(WorkerProductionBonusNativeDefinition.CurrentUnitRva, physicalSlot);
                Marshal.WriteInt32(enabled, optIn);
                foreach (int cargo in new[] { 1, -1, 0 })
                {
                    Word(physical + cargoOffset, cargo);
                    Marshal.WriteInt32(count, 0); Marshal.WriteInt32(legacyCount, 0);
                    chained.ResetInput();
                    chained.Set(3, Address(unitsRva));
                    chained.Set(13, physicalSlot * UnitStride);
                    chained.Run();
                    Check(chained.Marker == (cargo == 0 ? 1 : 3) && Word(physical + cargoOffset) == cargo &&
                        Marshal.ReadInt32(count) == (cargo == 0 ? 1 : 0) && Marshal.ReadInt32(legacyCount) == 0,
                        "Only the audited zero departure enters the actual managed-retirement footer.");
                }
            }
            finally { Copy(site.Rva, priorFooter); }
        }
        finally
        {
            for (int index = 0; index < fields.Length; index++) Copy(fields[index].Address, snapshots[index]);
            Marshal.FreeHGlobal(state);
        }
    }
}
