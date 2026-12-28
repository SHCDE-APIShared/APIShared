using System;
using System.Collections.Generic;
using APIShared.Events;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class LobbyHooksTests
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
    }
}
