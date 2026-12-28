using System;
using System.Collections.Generic;
using APIShared.Events;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class GameHooksTests
    {
        [TestMethod]
        public void PlacementOrdersOwnerBeforeLimitsAndVariantAndUnwindsOnFailure()
        {
            var trace = new List<string>();
            var chain = new HookChain<GameHooks.Placement>((i, x, y, s, p, g, preview, m) =>
            {
                trace.Add("original " + p);
                if (i == 9) throw new InvalidOperationException();
            });
            chain.Add("variants", "click", 300, next => (i,x,y,s,p,g,c,m) =>
            {
                trace.Add("variant");
                next(i,x,y,s,p,g,c,m);
            });
            chain.Add("limits", "tower", 200, next => (i,x,y,s,p,g,c,m) =>
            {
                trace.Add("limits " + p);
                if (i != 8) next(i,x,y,s,p,g,c,m);
            });
            chain.Add("observer", "placement", -100, next => (i,x,y,s,p,g,c,m) =>
            {
                try { next(i,x,y,s,5,g,c,m); }
                finally { trace.Add("restore"); }
            });
            chain.Current(7,0,0,1,1,true,false,1);
            chain.Current(8,0,0,1,1,true,false,1);
            Assert.ThrowsExactly<InvalidOperationException>(() => chain.Current(9,0,0,1,1,true,false,1));
            CollectionAssert.AreEqual(new[] { "limits 5", "variant", "original 5", "restore", "limits 5", "restore",
                "limits 5", "variant", "original 5", "restore" }, trace);
        }

        [TestMethod]
        public void EngineRunPreservesSnapshotResultAndOrdinalTiesWithoutAllocating()
        {
            var chain = new HookChain<Func<bool,int>>(skip => skip ? 0 : 1);
            chain.Add("b", "id", 0, next => skip => next(skip) + 2);
            var active = chain.Current;
            chain.Add("a", "id", 0, next => skip => next(skip) * 10);
            Assert.AreEqual(3, active(false));
            Assert.AreEqual(30, chain.Current(false));
            Assert.ThrowsExactly<InvalidOperationException>(() => chain.Add("a", "id", 1, next => next));
            long before = GC.GetAllocatedBytesForCurrentThread();
            int sum = 0;
            for (int i = 0; i < 10000; ++i) sum += chain.Current(true);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.AreEqual(200000, sum);
            Assert.AreEqual(0L, bytes);
        }
    }
}
