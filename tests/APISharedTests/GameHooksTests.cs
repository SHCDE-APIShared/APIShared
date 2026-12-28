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
        public void RejectedStartCannotPublishAndRetryCommitsOnce()
        {
            var trace = new List<string>();
            var stages = new HookChain<Action<int, string>>((id, cmd) => trace.Add("original"));
            bool accepted = false;
            LobbyHooks.Subscribe(stages, "api", "commit", (next, id, cmd) =>
            { trace.Add("publish"); next(id, cmd); }, (int)LobbyHooks.ButtonStage.Commit);
            LobbyHooks.Subscribe(stages, "api", "validate", (next, id, cmd) =>
            { trace.Add("validate"); next(id, cmd); }, (int)LobbyHooks.ButtonStage.Validate);
            LobbyHooks.Subscribe(stages, "api", "admit", (next, id, cmd) =>
            { trace.Add("guard"); if (accepted) next(id, cmd); }, (int)LobbyHooks.ButtonStage.Admit);
            stages.Current(1, "Play");
            CollectionAssert.AreEqual(new[] { "validate", "guard" }, trace);
            accepted = true;
            stages.Current(1, "COOP_START");
            CollectionAssert.AreEqual(new[] { "validate", "guard", "validate", "guard", "publish", "original" }, trace);
        }

        [TestMethod]
        public void LobbyVetoPrecedesLaunchAndDisabledSubscriptionsPassThrough()
        {
            var calls = new List<string>();
            var chain = new HookChain<Action<int, string>>((id, command) => calls.Add(id + command));
            LobbyHooks.Subscribe(chain, "api", "launch", (next, lobby, command) =>
            {
                calls.Add("guard");
                if (command != "blocked") next(lobby, command);
            }, 1000);
            var menu = LobbyHooks.Subscribe(chain, "mod", "dialog", (next, lobby, command) =>
            {
                if (command == "consumed") return;
                try { next(lobby, command); }
                finally { calls.Add("restore"); }
            }, 0);
            chain.Current(1, "consumed");
            chain.Current(2, "blocked");
            chain.Current(3, "Play");
            menu.Dispose();
            menu.Dispose();
            chain.Current(4, "consumed");
            CollectionAssert.AreEqual(new[] { "guard", "restore", "guard", "3Play", "restore",
                "guard", "4consumed" }, calls);
        }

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
