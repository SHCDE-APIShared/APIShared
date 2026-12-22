using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using APIShared;
using APIShared.NativeSites;
using APIShared.Pathfinding;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.X64.Assembly;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass, DoNotParallelize]
    public sealed class TileRefreshBrokerTests
    {
        private static readonly TileRefreshNative.NativeCall NoOp = (_, __, ___) => { };
        private static readonly List<object> Roots = new List<object>();

        [TestMethod]
        public void ActivationFollowsPreparedConsumerAndDisposalChangesTheNextSnapshot()
        {
            var trace = new List<string>();
            var demand = new List<bool>();
            var registry = new TileRefreshRegistry(() => { }, demand.Add, (_, __) => { });
            Assert.IsFalse(registry.TryRegister("abort", "job", 0, null, out _, out _));
            Assert.IsTrue(registry.TryRegister("abort", "job", 0, (_, __) => trace.Add("aborted"), out var aborted, out _));
            Assert.IsFalse(registry.TryRegister("abort", "job", 0, (_, __) => { }, out _, out _));
            aborted.Dispose();
            aborted.SetEnabled(true);
            Assert.IsTrue(registry.TryRegister("a", "z", 1, (_, __) => trace.Add("a/z"), out var last, out _));
            Assert.IsTrue(registry.TryRegister("a", "a", 1, (_, __) =>
            {
                trace.Add("a/a");
                last.Dispose();
            }, out var middle, out _));
            Assert.IsTrue(registry.TryRegister("z", "z", 0, (y, tile) => trace.Add($"z:{y}/{tile}"), out var first, out _));

            void Original(IntPtr manager, int y, int tile)
            {
                Assert.AreEqual(new IntPtr(111), manager);
                Assert.AreEqual(-17, y);
                Assert.AreEqual(350, tile);
                trace.Add("original");
            }
            registry.Invoke(new IntPtr(111), -17, 350, Original);
            CollectionAssert.AreEqual(new[] { "original" }, trace);
            Assert.AreEqual(0, demand.Count);
            trace.Clear();

            last.SetEnabled(true);
            middle.SetEnabled(true);
            first.SetEnabled(true);
            registry.Invoke(new IntPtr(111), -17, 350, Original);
            registry.Invoke(new IntPtr(111), -17, 350, Original);
            CollectionAssert.AreEqual(new[] { "original", "z:-17/350", "a/a", "a/z", "original", "z:-17/350", "a/a" }, trace);
            first.SetEnabled(false);
            first.SetEnabled(false);
            middle.Dispose();
            last.Dispose();
            CollectionAssert.AreEqual(new[] { true, false }, demand);
        }

        [TestMethod]
        public void ReentrantOriginalRunsAndObserverExceptionsAreIsolated()
        {
            int originalCalls = 0, healthyCalls = 0, reports = 0;
            var registry = new TileRefreshRegistry(() => { }, _ => { }, (_, __) =>
            {
                reports++;
                throw new InvalidOperationException("unavailable log");
            });
            var originalFailure = new InvalidOperationException("native");
            void Original(IntPtr _, int __, int ___) => originalCalls++;
            Assert.IsTrue(registry.TryRegister("a", "bad", 0, (_, __) =>
            {
                registry.Invoke(IntPtr.Zero, 0, 0, Original);
                throw new InvalidOperationException("observer");
            }, out var bad, out _));
            Assert.IsTrue(registry.TryRegister("b", "healthy", 0, (_, __) => healthyCalls++, out var healthy, out _));
            bad.SetEnabled(true);
            healthy.SetEnabled(true);
            registry.Invoke(IntPtr.Zero, 0, 0, Original);
            registry.Invoke(IntPtr.Zero, 0, 0, Original);
            Assert.AreEqual(4, originalCalls);
            Assert.AreEqual(2, healthyCalls);
            Assert.AreEqual(1, reports);
            Assert.AreEqual(2L, registry.CallbackFailures);
            Assert.AreSame(originalFailure, Assert.Throws<InvalidOperationException>(() =>
                registry.Invoke(IntPtr.Zero, 0, 0, (_, __, ___) => throw originalFailure)));
            Assert.AreEqual(2, healthyCalls);
        }

        [TestMethod]
        public void RefreshStartedByObserverKeepsEdgeAdjustments()
        {
            var trace = new List<string>();
            var registry = new TileRefreshRegistry(() => { }, _ => { }, (_, __) => { });
            void Original(IntPtr _, int y, int tile) => trace.Add($"original:{tile}");
            Assert.IsTrue(registry.TryRegister("adj", "edges", 0, (_, tile) => trace.Add($"adjust:{tile}"), true, out var adjust, out _));
            Assert.IsTrue(registry.TryRegister("obs", "nested", 0, (_, tile) =>
            {
                trace.Add($"observer:{tile}");
                if (tile == 1) registry.Invoke(IntPtr.Zero, 0, 2, Original);
            }, false, out var observer, out _));
            adjust.SetEnabled(true);
            observer.SetEnabled(true);
            registry.Invoke(IntPtr.Zero, 0, 1, Original);
            CollectionAssert.AreEqual(new[] { "original:1", "adjust:1", "observer:1", "original:2", "adjust:2" }, trace);
            trace.Clear();
            registry.Invoke(IntPtr.Zero, 0, 3, Original);
            CollectionAssert.AreEqual(new[] { "original:3", "adjust:3", "observer:3" }, trace);
        }

        [TestMethod]
        public void EdgeAdjustmentsRunBeforeEveryObserverAndShareIsolation()
        {
            var trace = new List<string>();
            int reports = 0;
            var registry = new TileRefreshRegistry(() => { }, _ => { }, (_, __) => reports++);
            void Original(IntPtr _, int y, int tile) => trace.Add("original");
            // A low order number on an observer does not move it ahead of a higher-ordered adjustment.
            Assert.IsTrue(registry.TryRegister("obs", "first", -5, (_, __) => trace.Add("observer"), false, out var observer, out _));
            Assert.IsTrue(registry.TryRegister("adj", "late", 9, (_, __) => trace.Add("adjust-late"), true, out var late, out _));
            Assert.IsTrue(registry.TryRegister("adj", "early", 1, (y, tile) =>
            {
                trace.Add($"adjust-early:{y}/{tile}");
                registry.Invoke(IntPtr.Zero, 0, 0, Original);
                throw new InvalidOperationException("adjustment");
            }, true, out var early, out _));
            // Adjustments and observers share one identity space.
            Assert.IsFalse(registry.TryRegister("adj", "late", 0, (_, __) => { }, false, out _, out _));
            observer.SetEnabled(true);
            late.SetEnabled(true);
            early.SetEnabled(true);
            registry.Invoke(IntPtr.Zero, 4, 77, Original);
            CollectionAssert.AreEqual(new[] { "original", "adjust-early:4/77", "original", "adjust-late", "observer" }, trace);
            Assert.AreEqual(1, reports);
            Assert.AreEqual(1L, registry.CallbackFailures);

            // The two-pass dispatch itself allocates nothing (counting callbacks, warm registry).
            int adjusted = 0, observed = 0;
            var quiet = new TileRefreshRegistry(() => { }, _ => { }, (_, __) => { });
            Assert.IsTrue(quiet.TryRegister("q", "adjust", 0, (_, __) => adjusted++, true, out var quietAdjust, out _));
            Assert.IsTrue(quiet.TryRegister("q", "observe", 0, (_, __) => observed++, false, out var quietObserve, out _));
            quietAdjust.SetEnabled(true);
            quietObserve.SetEnabled(true);
            for (int i = 0; i < 2000; i++) quiet.Invoke(IntPtr.Zero, 0, 0, NoOp);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20000; i++) quiet.Invoke(IntPtr.Zero, 0, 0, NoOp);
            Assert.AreEqual(0L, GC.GetAllocatedBytesForCurrentThread() - before, "Managed dispatcher allocations with adjustments");
            Assert.AreEqual(22000, adjusted);
            Assert.AreEqual(22000, observed);
        }

        [TestMethod]
        public void InstallationRefusalDoesNotPublishARegistration()
        {
            var registry = new TileRefreshRegistry(() => throw new InvalidOperationException("foreign owner"),
                _ => Assert.Fail("A refused installation must never change native demand."), (_, __) => { });
            Assert.IsFalse(registry.TryRegister("test", "refuse", 0, (_, __) => { }, out var rejected, out var reason));
            Assert.IsNull(rejected);
            Assert.AreEqual("foreign owner", reason);
        }

        [TestMethod]
        public void WarmManagedDispatchAllocatesNothing()
        {
            var registry = new TileRefreshRegistry(() => { }, _ => { }, (_, __) => { });
            Assert.IsTrue(registry.TryRegister("test", "observer", 0, (_, __) => { }, out var observer, out _));
            for (int mode = 0; mode < 2; mode++)
            {
                observer.SetEnabled(mode != 0);
                for (int i = 0; i < 2000; i++) registry.Invoke(IntPtr.Zero, 0, 0, NoOp);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20000; i++) registry.Invoke(IntPtr.Zero, 0, 0, NoOp);
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.AreEqual(0L, bytes, "Managed dispatcher allocations with enabled=" + (mode != 0));
            }
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocation, uint protection);

        [TestMethod]
        public void ProductionHookPreservesWin64ArgumentsAndDormantBypass()
        {
            var trace = new List<(string Step, IntPtr Manager, int Y, int Tile)>();
            TileRefreshNative.NativeCall targetTail = (m, y, tile) => trace.Add(("original", m, y, tile));
            using (var template = ExecutableFunction.Create(asm =>
            {
                asm.db(TileRefreshNative.Entry);
                asm.pop(rdi); // Undo the audited continuation's push in the synthetic body.
                asm.mov(rax, unchecked((ulong)Marshal.GetFunctionPointerForDelegate(targetTail).ToInt64()));
                asm.jmp(rax);
            }))
            {
                // Keep an owned process-lifetime address with room for the backend's scan.
                IntPtr target = VirtualAlloc(IntPtr.Zero, new UIntPtr(16384), 0x3000, 0x40);
                Assert.AreNotEqual(IntPtr.Zero, target);
                byte[] body = new byte[29];
                Marshal.Copy(template.EntryPoint, body, 0, body.Length);
                Marshal.Copy(body, 0, target, body.Length);
                IntPtr demand = Marshal.AllocHGlobal(1);
                Marshal.WriteByte(demand, 0);
                TileRefreshNative.NativeCall original = null;
                int managedEntries = 0;
                var registry = new TileRefreshRegistry(() => { }, active => Marshal.WriteByte(demand, active ? (byte)1 : (byte)0),
                    (_, __) => { });
                TileRefreshNative.NativeCall callback = (m, y, tile) =>
                {
                    managedEntries++;
                    registry.Invoke(m, y, tile, original);
                };
                var bridge = new NativeDemandBridge(callback, demand);
                var hook = TileRefreshNative.PrepareHook(target, callback, bridge);
                Roots.AddRange(new object[] { targetTail, callback, demand, bridge, hook });
                NativeIndirectEntry.Validate(hook, target, TileRefreshNative.Entry, TileRefreshNative.DisplacedLength, installed: false);
                original = hook.Original;
                hook.Enable();
                NativeIndirectEntry.Validate(hook, target, TileRefreshNative.Entry, TileRefreshNative.DisplacedLength, installed: true);
                bridge.Validate(hook);

                Assert.IsTrue(registry.TryRegister("agent", "sample", 3, (y, tile) => trace.Add(("post", IntPtr.Zero, y, tile)),
                    out var handle, out _));
                var invoke = Marshal.GetDelegateForFunctionPointer<TileRefreshNative.NativeCall>(target);
                var manager = new IntPtr(321);
                invoke(manager, -42, 753);
                handle.SetEnabled(true);
                invoke(manager, -42, 753);
                handle.Dispose();
                invoke(manager, -42, 753);
                Assert.AreEqual(1, managedEntries);
                CollectionAssert.AreEqual(new[] {
                    ("original", manager, -42, 753), ("original", manager, -42, 753),
                    ("post", IntPtr.Zero, -42, 753), ("original", manager, -42, 753)
                }, trace);
            }
        }
    }
}
