using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using APIShared;
using APIShared.NativeSites;
using BepInEx.Logging;
using Microsoft.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.Core.Memory;

[TestClass, DoNotParallelize]
public sealed class SharedDetourTests
{
    private static readonly string Hash = new string('A', 64);
    // Save two nonvolatile registers in caller home space. The first function then
    // increments *pointer and returns first + second + third. The second stores first.
    private static readonly byte[] Prefix = { 0x48,0x89,0x5C,0x24,8,0x48,0x89,0x74,0x24,16 };
    private const int X = 0x400, Y = 0x800;
    private IntPtr page, counter;
    private DetourSite.IntCall sum;
    private DetourSite.VoidCall store;
    private DetourHub hub;
    private readonly List<string> logs = new List<string>();
    private readonly Dictionary<FieldInfo, object> saved = new Dictionary<FieldInfo, object>();
    private static readonly DetourTarget Target = new DetourTarget(Hash, X, Prefix, DetourSignature.Int32PointerThreeInt32);
    private static readonly DetourTarget Other = new DetourTarget(Hash, Y, Prefix, DetourSignature.VoidPointerInt32);

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);

    [TestInitialize]
    public void Start()
    {
        foreach (var type in new[] { typeof(SharedDetours), typeof(NativeForeignPatchGuard), typeof(NativeStartupPatchWindow) })
            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.NonPublic))
                if (!field.IsInitOnly && !field.IsLiteral) saved.Add(field, field.GetValue(null));
        NativeStartupPatchWindow.ResetForTest();
        NativeStartupPatchWindow.OpenForStartupRun();
        // Keep this private page until process exit, just like the published transaction.
        byte[] image = new byte[8192];
        void Put(int index, int value) => BitConverter.GetBytes(value).CopyTo(image, index);
        Put(0, 0x5A4D); Put(60, 128); Put(128, 0x4550); Put(134, 1);
        Put(148, 240); Put(152, 0x20B); Put(208, image.Length);
        Put(400, image.Length - X); Put(404, X); Put(428, 0x20000000);
        Prefix.Concat(new byte[] { 0xff,1,0x8b,0xc2,0x41,3,0xc0,0x41,3,0xc1,0xc3 }).ToArray().CopyTo(image, X);
        Prefix.Concat(new byte[] { 0x89,0x11,0xc3 }).ToArray().CopyTo(image, Y);
        page = VirtualAlloc(IntPtr.Zero, (UIntPtr)image.Length, 0x3000, 0x40);
        Assert.AreNotEqual(IntPtr.Zero, page);
        Marshal.Copy(image, 0, page, image.Length);
        counter = page + 7000;
        var region = ScanRegion.FromMemory(image, (ulong)page.ToInt64(), "shared test");
        var registry = new NativeOwnershipRegistry();
        registry.BindModule(page.ToInt64(), image.Length, address => Marshal.ReadByte(new IntPtr(address)));
        var log = new ManualLogSource("SharedTests" + Guid.NewGuid().ToString("N"));
        log.LogEvent += (sender, args) => logs.Add(args.Data.ToString());
        NativeForeignPatchGuard.Bind(region, log);
        hub = new DetourHub(region, Hash, registry, () => NullLoggerFactory.Instance, log);
        typeof(SharedDetours).GetField("current", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, hub);
        sum = Marshal.GetDelegateForFunctionPointer<DetourSite.IntCall>(page + X);
        store = Marshal.GetDelegateForFunctionPointer<DetourSite.VoidCall>(page + Y);
    }

    [TestCleanup]
    public void Restore()
    {
        foreach (var pair in saved) pair.Key.SetValue(null, pair.Value);
    }

    private static DetourGroup Load(string name)
    {
        using (var stream = typeof(SharedDetourTests).Assembly.GetManifestResourceStream("SharedExamples." + name + ".cs"))
        using (var reader = new StreamReader(stream))
        using (var compiler = new CSharpCodeProvider())
        {
            var options = new CompilerParameters(new[] { "System.dll", typeof(SharedDetours).Assembly.Location })
                { GenerateInMemory = true };
            var result = compiler.CompileAssemblyFromSource(options, reader.ReadToEnd());
            Assert.IsFalse(result.Errors.HasErrors, string.Join("\n", result.Errors.Cast<CompilerError>()));
            return (DetourGroup)result.CompiledAssembly.GetType(name).GetMethod("Register")
                .Invoke(null, new object[] { Hash, X, Prefix });
        }
    }

    [TestMethod]
    [DataRow("ModA", "ModB", 17)]
    [DataRow("ModB", "ModA", 21)]
    public void IndependentConsumers(string first, string second, int alone)
    {
        Assert.AreEqual(6, sum(counter, 1, 2, 3));
        Measure("original");
        var a = Load(first);
        Assert.AreEqual(alone, sum(counter, 1, 2, 3));
        Measure("one");
        long jump = Marshal.ReadInt64(page + X);
        var b = Load(second);
        Assert.AreEqual(jump, Marshal.ReadInt64(page + X));
        Assert.AreEqual(57, sum(counter, 1, 2, 3));
        Measure("two");
        Assert.AreEqual(1, NativeForeignPatchGuard.WatchedCount);
        hub.Report();
        Assert.IsTrue(logs.Any(s => s.Contains("2 active groups, 1 shared")));
        a.SetEnabled(false);
        b.SetEnabled(false);
        Assert.AreEqual(6, sum(counter, 1, 2, 3));
        Measure("dormant");
    }

    private void Measure(string name)
    {
        var clock = new Stopwatch();
        for (int i = 0; i < 1000; i++) sum(counter, i, 2, 3);
        long start = GC.GetAllocatedBytesForCurrentThread();
        clock.Start();
        for (int i = 0; i < 10000; i++) sum(counter, i, 2, 3);
        clock.Stop();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"{name}: {clock.Elapsed.TotalMilliseconds:F3} ms, {bytes} B / 10000 calls");
        Assert.AreEqual(0L, bytes);
    }

    [TestMethod]
    public void RejectionsKeepTheOriginalAndExistingSites()
    {
        DetourRegistration Item(DetourTarget target) => new DetourRegistration(target, "x",
            (ref DetourCall c) => c.SkipWithResult(7), null);
        var invalid = new DetourTarget(new string('B', 64), X, Prefix, Target.Signature);
        Assert.IsFalse(hub.Register("a", "x", new[] { Item(invalid) }, out _, out var reason));
        StringAssert.Contains(reason, "hash");
        var shorter = new DetourTarget(Hash, X, Prefix.Take(6).ToArray(), Target.Signature);
        Assert.IsFalse(hub.Register("a", "x", new[] { Item(shorter) }, out _, out reason));
        Assert.AreEqual(0, NativeForeignPatchGuard.WatchedCount);
        Assert.AreEqual(6, sum(counter, 1, 2, 3));
        Assert.IsTrue(hub.Register("a", "x", new[] { Item(Target) }, out _, out reason), reason);
        Assert.IsFalse(hub.Register("a", "duplicate", new[] { Item(Target) }, out _, out reason));
        StringAssert.Contains(reason, "Duplicate");
        Assert.AreEqual(7, sum(counter, 1, 2, 3));
        Marshal.WriteByte(page + X + 9, 0xcc);
        Assert.IsFalse(hub.Register("b", "join", new[] { Item(Target) }, out _, out reason));
        Assert.AreEqual(0xcc, (int)Marshal.ReadByte(page + X + 9));
        Assert.AreEqual(1, NativeForeignPatchGuard.Recheck());
    }

    [TestMethod]
    public void GroupConflictAndActivation()
    {
        var x = new DetourRegistration(Target, "x", null, (ref DetourCall c) => c.Result++);
        var y = new DetourRegistration(Other, "y", (ref DetourCall c) => c.First++, null);
        Assert.IsTrue(hub.Register("a", "a", new[] { x }, out _, out var why), why);
        Marshal.WriteByte(page + Y, 0xcc);
        Assert.IsFalse(hub.Register("b", "b", new[] { x, y }, out _, out why));
        Assert.AreEqual(7, sum(counter, 1, 2, 3));
        Assert.AreEqual(2, SharedDetours.GetSnapshot().Count(s => !s.Enabled && s.Reason.Length > 0));
        Marshal.WriteByte(page + Y, Prefix[0]);
        Assert.IsTrue(hub.Register("b", "b", new[] { x, y }, out var group, out why), why);
        Assert.AreEqual(8, sum(counter, 1, 2, 3));
        store(counter, 4);
        Assert.AreEqual(5, Marshal.ReadInt32(counter));
        group.SetEnabled(false);
        store(counter, 4);
        Assert.AreEqual(4, Marshal.ReadInt32(counter));
        Assert.AreEqual(7, sum(counter, 1, 2, 3));
        Assert.IsFalse(hub.Register("c", "c", new[] { new DetourRegistration(
            new DetourTarget(Hash, X, Prefix, Other.Signature), "bad", (ref DetourCall c) => c.Skip(), null) }, out _, out why));
        StringAssert.Contains(why, "Incompatible");
    }

    [TestMethod]
    public void VetoRollbackRecursionAndPairing()
    {
        DetourGroup group = null;
        bool veto = true;
        int nested = 0, observed = 0;
        var a = new DetourRegistration(Target, "a", (ref DetourCall c) =>
        {
            if (veto) c.SkipWithResult(100);
            c.State = "private";
            nested = sum(counter, 1, 2, 3);
            group.SetEnabled(false);
        }, (ref DetourCall c) => { if ((string)c.State == "private") c.Result += 10; });
        var b = new DetourRegistration(Target, "b", (ref DetourCall c) => { c.SkipWithResult(55); throw new Exception(); },
            (ref DetourCall c) => { c.Result = -1; throw new Exception(); });
        var d = new DetourRegistration(Target, "d", null, (ref DetourCall c) =>
        {
            if (c.State == null && c.WasSkipped == veto) observed = c.Result;
            c.Result = Math.Min(105, c.Result);
        });
        Assert.IsTrue(hub.Register("mod", "group", new[] { d, b, a }, out group, out var reason), reason);
        Assert.AreEqual(105, sum(counter, 95, 2, 3));
        Assert.AreEqual(6, nested);
        Assert.AreEqual(110, observed);
        Assert.AreEqual(1, Marshal.ReadInt32(counter));
        group.SetEnabled(true);
        veto = false;
        observed = 0;
        Assert.AreEqual(105, sum(counter, 95, 2, 3));
        Assert.AreEqual(110, observed);
        Assert.AreEqual(3, Marshal.ReadInt32(counter));
    }

    private sealed class BrokenMessage : Exception
    {
        public override string Message => throw new InvalidOperationException("format failure");
    }

    [TestMethod]
    public void BrokenExceptionAndCrossThreadCopiesCannotEscapeOrChangeArguments()
    {
        DetourCall savedCall = default;
        bool capture = true;
        int visits = 0;
        var copy = new DetourRegistration(Target, "a", (ref DetourCall c) =>
        {
            if (capture) { c.First = 77; savedCall = c; }
            else c = savedCall;
        }, null);
        var broken = new DetourRegistration(Target, "b",
            (ref DetourCall c) => { c.SkipWithResult(42); throw new BrokenMessage(); },
            (ref DetourCall c) => { c.Result = -1; throw new BrokenMessage(); });
        var observer = new DetourRegistration(Target, "c", null, (ref DetourCall c) => visits++);
        Assert.IsTrue(hub.Register("test", "group", new[] { copy, broken, observer }, out _, out var why), why);
        int Invoke()
        {
            int value = 0;
            var thread = new System.Threading.Thread(() => value = sum(counter, 11, 0, 0));
            thread.Start();
            Assert.IsTrue(thread.Join(5000));
            return value;
        }
        Assert.AreEqual(77, Invoke());
        capture = false;
        Assert.AreEqual(11, Invoke());
        Assert.AreEqual(2, visits);
        Assert.AreEqual(2, Marshal.ReadInt32(counter));
    }

    [TestMethod]
    public void CleanupIsReversedAndIsolatedEvenAfterVetoAndDeactivation()
    {
        bool veto = false;
        var trace = new List<string>();
        DetourGroup group = null;
        var a = new DetourRegistration(Target, "a", (ref DetourCall c) =>
        {
            c.State = "mine";
            c.First = 10;
            if (veto) c.SkipWithResult(20);
        }, (ref DetourCall c) => { c.Result += 5; group.SetEnabled(false); }, 0,
        (ref DetourCall c) => trace.Add($"{c.State}/{c.IsFinal}/{c.OriginalArguments[1]}/{c.PassedArguments?[1]}/{c.OriginalResult}/{c.Result}/{c.VetoOwner}/{c.VetoId}"));
        var b = new DetourRegistration(Target, "b", (ref DetourCall c) =>
        {
            if (c.WasSkipped) c.SkipWithResult(30);
        }, null, 0, (ref DetourCall c) => { trace.Add("b"); c.Result = 0; });
        var d = new DetourRegistration(Target, "d", (ref DetourCall c) => throw new BrokenMessage(), null, 0,
            (ref DetourCall c) => { if (c.State == null) trace.Add("d"); throw new BrokenMessage(); });
        Assert.IsTrue(hub.Register("test", "group", new[] { d, b, a }, out group, out var why), why);
        Assert.AreEqual(20, sum(counter, 1, 2, 3));
        veto = true;
        group.SetEnabled(true);
        Assert.AreEqual(35, sum(counter, 1, 2, 3));
        CollectionAssert.AreEqual(new[] { "d", "b", "mine/True/1/10/15/20//", "d", "b", "mine/True/1///35/test/a" }, trace);
        Assert.AreEqual(1, Marshal.ReadInt32(counter));
    }

    [TestMethod]
    public void DiagnosticsDistinguishOwnersGroupsInactiveAndRejectedRequests()
    {
        DetourRegistration Item(string id) => new DetourRegistration(Target, id, null, (ref DetourCall c) => { });
        Assert.IsTrue(hub.Register("a", "x", new[] { Item("a"), Item("b") }, out _, out _));
        var one = SharedDetours.GetDiagnostics();
        Assert.AreEqual(0, one.SharedEntries);
        Assert.AreEqual(2, one.Registrations);
        Assert.AreEqual(2, one.Callbacks);
        Assert.IsTrue(hub.Register("b", "x", new[] { Item("a") }, out var group, out _));
        Assert.AreEqual(1, SharedDetours.GetDiagnostics().SharedEntries);
        group.SetEnabled(false);
        NativeStartupPatchWindow.Close();
        for (int i = 0; i < 260; i++)
            Assert.IsFalse(ApiShared.ForMod("late").TryRegisterGroup("x", new[] { Item("z") }, out _, out _));
        var result = SharedDetours.GetDiagnostics();
        Assert.AreEqual(260, result.RefusedGroups);
        Assert.IsTrue(result.Entries.Where(x => x.Owner == "late").All(x => x.Installed));
        Assert.AreEqual(256, result.Entries.Count(row => row.Reason.Length != 0));
        Assert.AreEqual(2, result.Owners);
        Assert.AreEqual(1, result.InactiveGroups);
        Assert.AreEqual(1, result.ActiveGroups);
        Assert.AreEqual(1, result.InstalledEntries);
        Assert.AreEqual(0, result.SharedEntries);
        Assert.AreEqual(2, one.Entries.Count);
    }

    [TestMethod]
    public void InvalidNarrowValuesCannotTruncateOrVeto()
    {
        var call = new DetourCall(DetourSignature.BytePointerInt32Byte,
            new Invocation { Initial = new DetourArguments(default, 2) }, Phase.Pre, null);
        call.Second = 255;
        Assert.ThrowsExactly<OverflowException>(() => call.Second = 256);
        Assert.ThrowsExactly<OverflowException>(() => call.SkipWithResult(-1));
        Assert.IsFalse(call.WasSkipped);
        Assert.AreEqual(255, call.Second);
        call.SkipWithResult(250);
        Assert.ThrowsExactly<OverflowException>(() => call.Result = 256);
        Assert.AreEqual(250, call.Result);
        var wide = new DetourCall(DetourSignature.Int64PointerInt32TwoUInt32Int32,
            new Invocation { Initial = new DetourArguments(default, 4) }, Phase.Pre, null);
        wide.SetArgument(2, uint.MaxValue);
        Assert.ThrowsExactly<OverflowException>(() => wide.Second = -1);
        Assert.AreEqual((long)uint.MaxValue, wide.Arguments[2]);
        wide.SkipWithWideResult(long.MinValue);
        Assert.AreEqual(long.MinValue, wide.WideResult);
        Assert.ThrowsExactly<OverflowException>(() => { _ = wide.Result; });
    }

    // The audited prefix is followed by a tail call to an independently observed original.
    // Use real typed invocations for the register and stack arguments, including opaque pointers.
    [DataTestMethod]
    [DataRow(DetourSignature.Int32PointerInt32)]
    [DataRow(DetourSignature.VoidPointerTwoInt32)]
    [DataRow(DetourSignature.Int32PointerTwoInt32)]
    [DataRow(DetourSignature.VoidPointer)]
    [DataRow(DetourSignature.Void)]
    [DataRow(DetourSignature.VoidPointerThreeInt32)]
    [DataRow(DetourSignature.VoidPointerTwoInt32Byte)]
    [DataRow(DetourSignature.BytePointerInt32Byte)]
    [DataRow(DetourSignature.BytePointerInt32)]
    [DataRow(DetourSignature.VoidThreeInt32)]
    [DataRow(DetourSignature.VoidPointerTwoInt32TwoPointers)]
    [DataRow(DetourSignature.Int64PointerInt32TwoUInt32Int32)]
    [DataRow(DetourSignature.VoidPointerTwoInt32Int16Int32)]
    [DataRow(DetourSignature.Int32PointerFourInt32)]
    public void AdditionalAdapters(DetourSignature signature)
    {
        int calls = 0;
        bool forwarded = false, observed = false, skip = false;
        long returned = 0;
        var target = new DetourTarget(Hash, X, Prefix, signature);
        void Exercise<T>(T original, Func<T, long> invoke, long[] expected, long? result, bool context) where T : Delegate
        {
            var tail = new byte[] { 0x48, 0xB8 }.Concat(BitConverter.GetBytes(Marshal.GetFunctionPointerForDelegate(original).ToInt64()))
                .Concat(new byte[] { 0xFF, 0xE0 }).ToArray();
            Marshal.Copy(tail, 0, page + X + Prefix.Length, tail.Length);
            var entry = new DetourRegistration(target, "example", (ref DetourCall c) =>
            {
                if (skip)
                {
                    if (result.HasValue) c.SkipWithWideResult(42);
                    else c.Skip();
                    return;
                }
                for (int i = 0; i < expected.Length; i++) c.SetArgument(i + 1, expected[i]);
            }, (ref DetourCall c) =>
            {
                observed = c.HasContext == context && c.MatchesContextRva(7000) == context &&
                    !c.MatchesContextRva(7001) && c.OriginalCompleted == !skip &&
                    c.OriginalResult == (skip ? null : result) && c.Arguments.Count == expected.Length;
                if (result.HasValue) c.WideResult -= 1;
            });
            Assert.IsTrue(hub.Register("mod", "group", new[] { entry }, out var group, out var reason), reason);
            var call = Marshal.GetDelegateForFunctionPointer<T>(page + X);
            returned = invoke(call);
            Assert.IsTrue(forwarded && observed);
            Assert.AreEqual(result - 1 ?? 0L, returned);
            skip = true;
            observed = false;
            Assert.AreEqual(result.HasValue ? 41L : 0L, invoke(call));
            Assert.IsTrue(observed);
            Assert.AreEqual(1, calls);
            group.SetEnabled(false);
            Assert.AreEqual(result ?? 0L, invoke(call));
            Assert.AreEqual(2, calls);
            GC.KeepAlive(original);
        }

        switch (signature)
        {
            case DetourSignature.Int32PointerInt32:
                Exercise<DetourSite.Int32PointerInt32Call>((a, b) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14;
                    return -33;
                }, f => f(counter, 1), new long[] { -14 }, -33, true);
                break;
            case DetourSignature.VoidPointerTwoInt32:
                Exercise<DetourSite.VoidPointerTwoInt32Call>((a, b, c) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14 && c == -15;
                }, f => { f(counter, 1, 1); return 0; }, new long[] { -14, -15 }, null, true);
                break;
            case DetourSignature.Int32PointerTwoInt32:
                Exercise<DetourSite.Int32PointerTwoInt32Call>((a, b, c) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14 && c == -15;
                    return -33;
                }, f => f(counter, 1, 1), new long[] { -14, -15 }, -33, true);
                break;
            case DetourSignature.VoidPointer:
                Exercise<DetourSite.VoidPointerCall>((a) =>
                {
                    calls++;
                    forwarded = a == counter;
                }, f => { f(counter); return 0; }, new long[] {  }, null, true);
                break;
            case DetourSignature.Void:
                Exercise<DetourSite.NoArgumentsCall>(() =>
                {
                    calls++;
                    forwarded = true;
                }, f => { f(); return 0; }, new long[] {  }, null, false);
                break;
            case DetourSignature.VoidPointerThreeInt32:
                Exercise<DetourSite.VoidPointerThreeInt32Call>((a, b, c, d) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14 && c == -15 && d == -16;
                }, f => { f(counter, 1, 1, 1); return 0; }, new long[] { -14, -15, -16 }, null, true);
                break;
            case DetourSignature.VoidPointerTwoInt32Byte:
                Exercise<DetourSite.VoidPointerTwoInt32ByteCall>((a, b, c, d) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14 && c == -15 && d == byte.MaxValue;
                }, f => { f(counter, 1, 1, 1); return 0; }, new long[] { -14, -15, byte.MaxValue }, null, true);
                break;
            case DetourSignature.BytePointerInt32Byte:
                Exercise<DetourSite.BytePointerInt32ByteCall>((a, b, c) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14 && c == byte.MaxValue;
                    return 255;
                }, f => f(counter, 1, 1), new long[] { -14, byte.MaxValue }, 255, true);
                break;
            case DetourSignature.BytePointerInt32:
                Exercise<DetourSite.BytePointerInt32Call>((a, b) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14;
                    return 255;
                }, f => f(counter, 1), new long[] { -14 }, 255, true);
                break;
            case DetourSignature.VoidThreeInt32:
                Exercise<DetourSite.VoidThreeInt32Call>((a, b, c) =>
                {
                    calls++;
                    forwarded = a == -13 && b == -14 && c == -15;
                }, f => { f(1, 1, 1); return 0; }, new long[] { -13, -14, -15 }, null, false);
                break;
            case DetourSignature.VoidPointerTwoInt32TwoPointers:
                Exercise<DetourSite.VoidPointerTwoInt32TwoPointersCall>((a, b, c, d, e) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14 && c == -15 && d == counter + 3 && e == counter + 4;
                }, f => { f(counter, 1, 1, counter + 3, counter + 4); return 0; }, new long[] { -14, -15 }, null, true);
                break;
            case DetourSignature.Int64PointerInt32TwoUInt32Int32:
                Exercise<DetourSite.Int64PointerInt32TwoUInt32Int32Call>((a, b, c, d, e) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14 && c == uint.MaxValue - 2 && d == uint.MaxValue - 3 && e == -17;
                    return 0x100000012L;
                }, f => f(counter, 1, 1, 1, 1), new long[] { -14, uint.MaxValue - 2, uint.MaxValue - 3, -17 }, 0x100000012L, true);
                break;
            case DetourSignature.VoidPointerTwoInt32Int16Int32:
                Exercise<DetourSite.VoidPointerTwoInt32Int16Int32Call>((a, b, c, d, e) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14 && c == -15 && d == short.MinValue && e == -17;
                }, f => { f(counter, 1, 1, 1, 1); return 0; }, new long[] { -14, -15, short.MinValue, -17 }, null, true);
                break;
            case DetourSignature.Int32PointerFourInt32:
                Exercise<DetourSite.Int32PointerFourInt32Call>((a, b, c, d, e) =>
                {
                    calls++;
                    forwarded = a == counter && b == -14 && c == -15 && d == -16 && e == -17;
                    return -33;
                }, f => f(counter, 1, 1, 1, 1), new long[] { -14, -15, -16, -17 }, -33, true);
                break;
        }
    }
}
