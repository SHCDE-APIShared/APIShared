using APIShared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    [TestCategory("MissionLifecycle")]
    public sealed class MissionLifecycleTests
    {
        [TestMethod]
        public void MultiplayerRestartOnlyIgnoresRotationsRewrittenByVanilla()
        {
            var setup = new EngineInterface.MultiplayerSetupData();
            var overwrittenSlots = new[] { 2 };
            string source = MissionLifecycleService.MultiplayerRestartSetupIdentity(setup, overwrittenSlots);
            string coop = MissionLifecycleService.MultiplayerRestartSetupIdentity(setup, Array.Empty<int>());

            setup.preferredAIVs[1] = -3;
            Assert.AreEqual(source, MissionLifecycleService.MultiplayerRestartSetupIdentity(setup, overwrittenSlots));
            Assert.AreNotEqual(coop, MissionLifecycleService.MultiplayerRestartSetupIdentity(setup, Array.Empty<int>()));
            setup.preferredAIVs[0] = -2;
            Assert.AreNotEqual(source, MissionLifecycleService.MultiplayerRestartSetupIdentity(setup, overwrittenSlots));
            setup.preferredAIVs[0] = 0;
            setup.start_keep_location_order[1] = 3;
            Assert.AreNotEqual(source, MissionLifecycleService.MultiplayerRestartSetupIdentity(setup, overwrittenSlots));
        }

        [TestMethod]
        public void NativeAdmissionAbortUnwindsTheWholeStartAndDoesNotHideUnrelatedExceptions()
        {
            int originalCalls = 0, postLoadCalls = 0;
            int result = MissionLifecycleService.InvokeNativeAdmission<int>(() => {
                originalCalls++;
                Action nativeLoad = () => throw new MissionLifecycleService.NativeAdmissionAbort("changed file");
                nativeLoad();
                postLoadCalls++; return 1;
            }, out bool normal);
            Assert.IsFalse(normal); Assert.AreEqual(0, result);
            Assert.AreEqual(1, originalCalls); Assert.AreEqual(0, postLoadCalls);
            Assert.AreEqual(7, MissionLifecycleService.InvokeNativeAdmission(() => 7, out normal));
            Assert.IsTrue(normal);
            Assert.ThrowsExactly<InvalidOperationException>(() => MissionLifecycleService.InvokeNativeAdmission<int>(
                () => throw new InvalidOperationException("original failed"), out _));
        }
        private static MissionContext Seed(MissionStartKind kind) => new MissionContext(0, kind, default,
            kind == MissionStartKind.EditorCreated ? null : "same.map", "same map", false, 160, 1, 1);

        [TestMethod]
        public void ReplacementPreservesSessionIdentityAndTransitionOrder()
        {
            foreach (MissionStartKind first in Enum.GetValues(typeof(MissionStartKind)))
            foreach (MissionStartKind next in Enum.GetValues(typeof(MissionStartKind)))
            {
                var events = new List<MissionLifecycleNotification>();
                var state = new MissionLifecycleState(_ => { });
                state.Register("mod", "observer", events.Add);
                long a = state.Begin(Seed(first));
                state.Checkpoint(a, Seed(first), MissionInitializationPhase.BeforeLoad);
                state.Checkpoint(a, Seed(first), MissionInitializationPhase.BeforeLoad);
                state.Finish(a, Seed(first), true, true, true, false);
                state.Ready(a, Seed(first));
                long b = state.Begin(Seed(next));
                Assert.IsTrue(state.Current == null, "replacement retained an old ready session");
                state.Finish(a, Seed(first), true, true, true, false);
                state.Finish(b, Seed(next), true, true, true, false);
                state.End(MissionEndReason.SceneChanged);
                state.End(MissionEndReason.Unloaded);
                Assert.IsTrue(events.Select(e => e.Kind).SequenceEqual(new[] { MissionLifecycleKind.Initialization,
                    MissionLifecycleKind.Start, MissionLifecycleKind.End, MissionLifecycleKind.Start, MissionLifecycleKind.End }),
                    "duplicate/reordered transition for " + first + " -> " + next);
                Assert.IsTrue(events[2].Context.SessionId == a && events[2].Context.StartKind == first &&
                    events[3].Context.SessionId == b && b > a && events[4].Context.StartKind == next,
                    "End lost its original context or same-size/player replacement reused an identity");
            }
        }

        [TestMethod]
        public void InitializationRequiresCompletionAndWaitsOnlyForDelayedClients()
        {
            foreach (bool normal in new[] { true, false })
            foreach (bool native in new[] { true, false })
            foreach (bool managed in new[] { true, false })
            foreach (bool client in new[] { true, false })
            {
                var events = new List<MissionLifecycleNotification>();
                var state = new MissionLifecycleState(_ => { });
                state.Register("matrix", "observer", events.Add);
                long id = state.Begin(Seed(MissionStartKind.LoadedSave));
                bool waiting = state.Finish(id, Seed(MissionStartKind.LoadedSave), normal, native, managed, client);
                Assert.IsTrue(waiting == (normal && native && !managed && client), "incorrect delayed-client decision");
                Assert.IsTrue((state.Current != null) == (normal && native && managed), "Ready published for failed/incomplete initialization");
                if (!waiting && state.Current == null)
                    Assert.IsTrue(events.Count == 1 && events[0].Kind == MissionLifecycleKind.End && !events[0].HasStarted &&
                        events[0].EndReason == (normal ? MissionEndReason.Failed : MissionEndReason.Exception),
                        "failed attempt did not end exactly once with its failure reason");
                if (waiting)
                {
                    state.Finish(id, Seed(MissionStartKind.LoadedSave), true, true, true, true);
                    state.Finish(id, Seed(MissionStartKind.LoadedSave), true, true, true, true);
                    Assert.IsTrue(events.Count == 1 && events[0].Kind == MissionLifecycleKind.Start, "client completion was missing or duplicated");
                }
            }
        }

        [TestMethod]
        public void LateObserversReplayOnlyTheActiveSessionAndRejectDuplicateIds()
        {
            var replayState = new MissionLifecycleState(_ => { });
            long readyId = replayState.Begin(Seed(MissionStartKind.EditorLoaded));
            replayState.Ready(readyId, Seed(MissionStartKind.EditorLoaded));
            var replay = new List<MissionLifecycleNotification>();
            Assert.IsTrue(replayState.Register("owner", "stable", replay.Add), "valid registration rejected");
            Assert.IsTrue(!replayState.Register("owner", "stable", replay.Add), "duplicate owner-local ID accepted");
            Assert.IsTrue(replay.Count == 1 && replay[0].IsReplay && replay[0].Context.SessionId == readyId,
                "late observer did not receive exactly one ready replay");
            replayState.End(MissionEndReason.Unloaded);
            replayState.Register("late", "after-end", replay.Add);
            Assert.IsTrue(replay.Count == 2 && replay[1].Kind == MissionLifecycleKind.End, "ended session was replayed");
        }

        [TestMethod]
        public void ObserverAndLoggerFailuresDoNotStarveOtherObservers()
        {
            int failures = 0, survivors = 0;
            var isolated = new MissionLifecycleState(_ => { failures++; throw new Exception("logger"); });
            isolated.Register("bad", "one", _ => throw new Exception("observer"));
            isolated.Register("good", "one", _ => survivors++);
            long isolationId = isolated.Begin(Seed(MissionStartKind.NewGame));
            isolated.Ready(isolationId, Seed(MissionStartKind.NewGame));
            isolated.End(MissionEndReason.Unloaded);
            Assert.IsTrue(failures == 2 && survivors == 2, "observer/logger failure escaped or starved another observer");
        }

        [TestMethod]
        public void ReentrantEndIsDeliveredAfterEveryStartObserver()
        {
            var order = new List<string>();
            var reentrant = new MissionLifecycleState(_ => { });
            reentrant.Register("first", "one", e =>
            {
                order.Add("first:" + e.Kind);
                if (e.Kind == MissionLifecycleKind.Start) reentrant.End(MissionEndReason.Replaced);
            });
            reentrant.Register("second", "one", e => order.Add("second:" + e.Kind));
            long reentrantId = reentrant.Begin(Seed(MissionStartKind.NewGame));
            reentrant.Ready(reentrantId, Seed(MissionStartKind.NewGame));
            Assert.IsTrue(order.SequenceEqual(new[] { "first:Start", "second:Start", "first:End", "second:End" }),
                "reentrant End overtook Start for another observer");
        }

        [TestMethod, DoNotParallelize]
        public void UnityQuittingUsesTheOwnedEndPathAndOverlappingSignalsEndEachSessionOnce()
        {
            const BindingFlags shared = BindingFlags.Static | BindingFlags.NonPublic;
            // Invoke Unity's actual managed event dispatcher, never Application.Quit/native exit.
            // Isolate and restore its process-wide event so unrelated test subscriptions cannot run.
            // These private Unity members are the installed-assembly fixture boundary, not service names.
            var handlers = typeof(UnityEngine.Application).GetField("quitting", shared);
            var quit = typeof(UnityEngine.Application).GetMethod("Internal_ApplicationQuit", shared);
            Assert.IsNotNull(handlers); Assert.IsNotNull(quit);
            object previousHandlers = handlers.GetValue(null);
            try
            {
                handlers.SetValue(null, null);
                for (int signal = 0; signal < 3; signal++) // Unity first, existing retirement first, Unity during Start.
                {
                    int failures = 0;
                    var state = new MissionLifecycleState(_ => failures++);
                    var service = new MissionLifecycleService(null, state);
                    IMissionLifecycleCapability capability = service.Bind("quit-fixture");
                    var notifications = new List<MissionLifecycleNotification>();
                    var cleared = new List<bool>();
                    Action raiseQuit = () => quit.Invoke(null, null);
                    Action retire = () => state.End(MissionEndReason.ApplicationExit);
                    Action<MissionLifecycleNotification> first = e =>
                    {
                        notifications.Add(e);
                        if (e.Kind == MissionLifecycleKind.Start && signal == 2) raiseQuit();
                        if (e.Kind != MissionLifecycleKind.End) return;
                        cleared.Add(state.Context == null && capability.Current == null && state.NativeClock == null);
                        raiseQuit(); retire(); state.End(MissionEndReason.Unloaded);
                        throw new InvalidOperationException("A failing observer must not escape Unity's quitting callback.");
                    };
                    Assert.IsTrue(capability.TryRegisterObserver("first", first, first, null, out _));
                    Assert.IsTrue(capability.TryRegisterObserver("second", notifications.Add, notifications.Add, null, out _));
                    try
                    {
                        service.Subscribe();
                        var seed = Seed(MissionStartKind.NewGame);
                        long id = state.Begin(seed);
                        state.BeginNativeLoad(id); state.CompleteNativeLoad(id, true);
                        state.Ready(id, seed);
                        if (signal == 1) retire(); else raiseQuit();
                        Assert.IsNull(capability.Current,
                            "Unity's actual quitting dispatcher did not retire the active mission.");
                        raiseQuit(); retire(); state.End(MissionEndReason.Unloaded);
                        Assert.IsTrue(notifications.Select(e => e.Kind).SequenceEqual(new[] {
                            MissionLifecycleKind.Start, MissionLifecycleKind.Start,
                            MissionLifecycleKind.End, MissionLifecycleKind.End }),
                            "Overlapping/reentrant quit signals duplicated End or overtook a queued Start.");
                        Assert.IsTrue(notifications.All(e => e.Context.SessionId == id));
                        Assert.IsTrue(notifications.Where(e => e.Kind == MissionLifecycleKind.End)
                            .All(e => e.EndReason == MissionEndReason.ApplicationExit && e.HasStarted));
                        Assert.IsTrue(cleared.SequenceEqual(new[] { true }),
                            "Quit observers saw a retained session/native clock or the failing observer was repeated.");
                        Assert.AreEqual(1, failures, "The failing observer was lost or delivered more than once.");
                        Assert.IsNull(state.Context);
                    }
                    finally { service.RollbackSubscriptions(); }
                    Assert.IsNull(handlers.GetValue(null), "The fixture retained its Unity quit subscription.");
                }
            }
            finally { handlers.SetValue(null, previousHandlers); }
        }

        [TestMethod]
        public void RestartOutsideReadyGameplayKeepsVanillaInsteadOfThrowing()
        {
            var state = new MissionLifecycleState(_ => { });
            var gameplay = Seed(MissionStartKind.LoadedSave);
            long session = state.Begin(gameplay);
            state.Ready(session, gameplay);
            MissionContext current = state.Current;
            Assert.IsTrue(MissionLifecycleService.IsLifecycleRestart(false, current, true));
            Assert.IsFalse(MissionLifecycleService.IsLifecycleRestart(true, current, true), "running attempt");
            Assert.IsFalse(MissionLifecycleService.IsLifecycleRestart(false, current, false), "foreign thread");
            Assert.IsFalse(MissionLifecycleService.IsLifecycleRestart(false, null, true), "no session");
            var editorState = new MissionLifecycleState(_ => { });
            var editor = Seed(MissionStartKind.EditorLoaded);
            long editorSession = editorState.Begin(editor);
            editorState.Ready(editorSession, editor);
            Assert.IsFalse(MissionLifecycleService.IsLifecycleRestart(false, editorState.Current, true), "editor");

            Assert.AreEqual(MissionLifecycleService.ConfirmedRestart.Lifecycle,
                MissionLifecycleService.DecideConfirmedRestart(current.SessionId, current, true));
            Assert.AreEqual(MissionLifecycleService.ConfirmedRestart.Stale,
                MissionLifecycleService.DecideConfirmedRestart(current.SessionId + 1, current, true));
            // "Yes" without a tracked gameplay mission must still restart through Vanilla.
            Assert.AreEqual(MissionLifecycleService.ConfirmedRestart.Vanilla,
                MissionLifecycleService.DecideConfirmedRestart(null, current, true));
            Assert.AreEqual(MissionLifecycleService.ConfirmedRestart.Vanilla,
                MissionLifecycleService.DecideConfirmedRestart(current.SessionId, null, true));
            Assert.AreEqual(MissionLifecycleService.ConfirmedRestart.Vanilla,
                MissionLifecycleService.DecideConfirmedRestart(editorState.Current.SessionId, editorState.Current, true));
            Assert.AreEqual(MissionLifecycleService.ConfirmedRestart.Vanilla,
                MissionLifecycleService.DecideConfirmedRestart(current.SessionId, current, false));
        }

        [TestMethod]
        public void ReplacementCarriesImmutableRestartOwnershipBeforeCleanup()
        {
            var events = new List<MissionLifecycleNotification>();
            var state = new MissionLifecycleState(_ => { });
            state.Register("settings", "ownership", events.Add);
            var original = Seed(MissionStartKind.LoadedSave);
            long source = state.Begin(original);
            state.Ready(source, original);
            var restart = new MissionContext(0, MissionStartKind.NewGame, default,
                "same.map", "same map", true).AsRestartOf(source);
            long destination = state.Begin(restart);
            var end = events.Last();
            Assert.AreEqual(MissionEndReason.Replaced, end.EndReason);
            Assert.AreEqual(source, end.ReplacementContext.RestartedFromSessionId);
            Assert.AreEqual(destination, end.ReplacementContext.SessionId);
            Assert.IsFalse(end.ReplacementContext.IsSave);
            state.Ready(destination, restart);
            Assert.AreEqual(source, state.Current.RestartedFromSessionId);
            state.End(MissionEndReason.SceneChanged);
            Assert.IsNull(events.Last().ReplacementContext);
            Assert.AreEqual(destination, end.ReplacementContext.SessionId, "retained notification changed after completion");
        }

        [TestMethod]
        public void StaleClientCompletionAndFailureCannotReplaceTheCurrentSession()
        {
            var replaced = new MissionLifecycleState(_ => { });
            long stale = replaced.Begin(Seed(MissionStartKind.LoadedSave));
            Assert.IsTrue(replaced.Finish(stale, Seed(MissionStartKind.LoadedSave), true, true, false, true), "client did not wait");
            long current = replaced.Begin(Seed(MissionStartKind.NewGame));
            replaced.Ready(stale, Seed(MissionStartKind.LoadedSave));
            Assert.IsTrue(replaced.Current == null && replaced.IsPending(current), "obsolete client completion activated a replaced mission");
            replaced.End(MissionEndReason.Exception, stale);
            Assert.IsTrue(replaced.IsPending(current), "obsolete failure ended a newer attempt");
        }
    }
}
