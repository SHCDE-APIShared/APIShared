using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using APIShared.Presentation;
using HarmonyLib;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    [DoNotParallelize]
    public sealed class PresentationPipelineTests
    {
        private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;

        [TestMethod]
        public void ClockCreditsElapsedTimeAndExpiresExcessWithoutReplay()
        {
            var clock = new TickCredit();
            Assert.AreEqual(1, clock.Take(0, 1000, 1000, 100, 0));
            Assert.AreEqual(4, clock.Take(4, 1000, 1000, 100, 1));
            Assert.AreEqual(1, clock.Take(1004, 1000, 1000, 100, 99));
            Assert.AreEqual(0, clock.Take(1004, 1000, 1000, 100, 0));
            Assert.AreEqual(1, clock.Take(1005, 1000, 1000, 100, 0));
            Assert.AreEqual(1, clock.Take(1035, 1000, 300, 100, 0));
            clock.Reset();
            Assert.AreEqual(1, clock.Take(5000, 1000, 300, 100, 0));
        }

        [TestMethod]
        public void ClockChargesForcedTicksAndDoesNotReplayAnOlderTimestamp()
        {
            foreach (int rate in new[] { 40, 90, 250, 500, 1200 })
            {
                var clock = new TickCredit();
                int issued = clock.Take(0, 1000000, rate, 100, 0);
                for (long now = 1000; now <= 15000000; now += 1000)
                {
                    if (now % 100000 == 0) { clock.Advance(); ++issued; }
                    issued += clock.Take(now, 1000000, rate, 100, 0);
                    issued += clock.Take(now - 1000, 1000000, rate, 100, 0);
                }
                Assert.AreEqual(1 + 15 * rate, issued);
            }
        }

        [TestMethod]
        public void InstalledDirectorEditsPreserveTimerNetworkCallWorkerCheckpointAndRelease()
        {
            var scheduler = typeof(SinglePlayerTickScheduling);
            var queue = AccessTools.DeclaredField(typeof(Director), "FramesToProcess");
            scheduler.GetField("queueField", PrivateStatic).SetValue(null, queue);
            scheduler.GetField("inEngineField", PrivateStatic).SetValue(null, AccessTools.DeclaredField(typeof(Director), "InEngine"));
            var transform = scheduler.GetMethod("EditClock", PrivateStatic);
            foreach (string name in new[] { "MyFixedUpdate", "forceEarlyEngine", "startSimThread", "stopSimThread", "runSimTickTest", "Update" })
            {
                var target = AccessTools.DeclaredMethod(typeof(Director), name);
                var original = PatchProcessor.GetOriginalInstructions(target);
                var result = ((IEnumerable<CodeInstruction>)transform.Invoke(null, new object[] { original, target })).ToList();
                Assert.IsTrue(result.Any(i => i.operand is MethodInfo m && m.DeclaringType == scheduler), name);
                Assert.IsFalse(result.Any(i => i.opcode == OpCodes.Stfld && Equals(i.operand, queue)), name);
                if (name == "MyFixedUpdate")
                {
                    Assert.IsTrue(result.Any(i => i.operand is MethodInfo m && m.Name == "UpdateMultiplayer"));
                    Assert.IsTrue(result.Any(i => i.operand is MethodInfo m && m.Name == "Change"));
                }
                if (name == "runSimTickTest")
                {
                    Assert.AreEqual(1, result.Count(i => i.operand is MethodInfo m && m.Name == "SleepWhenIdle"));
                    int load = result.FindIndex(i => i.LoadsField(queue));
                    Assert.IsTrue(load > 0 && result[load - 1].opcode == OpCodes.Ldarg_0);
                    Assert.IsTrue(result[load + 1].opcode == OpCodes.Ldc_I4_0 && result[load + 2].opcode == OpCodes.Ble);
                    var claim = result.FindIndex(i => i.operand is MethodInfo m && m.Name == "ClaimTick");
                    Assert.AreEqual(result[load + 2].operand, result[claim + 1].operand);
                }
                if (name == "Update")
                {
                    Assert.IsTrue(result.Any(i => i.operand is MethodInfo m && m.Name == "returnBuffer"));
                    var compare = result.FindIndex(i => i.operand is MethodInfo m && m.Name == "RenderLimit");
                    Assert.IsTrue(compare > 0 && (result[compare + 1].opcode == OpCodes.Bge_S || result[compare + 1].opcode == OpCodes.Bge));
                    var changed = original.Select(i => new CodeInstruction(i)).ToList();
                    changed.Insert(0, new CodeInstruction(OpCodes.Ldc_I4_3));
                    var failure = Assert.ThrowsExactly<TargetInvocationException>(() =>
                        transform.Invoke(null, new object[] { changed, target }));
                    Assert.IsInstanceOfType<InvalidOperationException>(failure.InnerException);
                }
            }
        }

        [TestMethod]
        public void HighSpeedAdmissionAndSafeSaveSerializeQueueWrites()
        {
            var scheduler = typeof(SinglePlayerTickScheduling);
            var director = (Director)FormatterServices.GetUninitializedObject(typeof(Director));
            var memory = (MemoryBuffers)FormatterServices.GetUninitializedObject(typeof(MemoryBuffers));
            var slot = new MemoryBuffers.MemBuffer { locked = true };
            AccessTools.DeclaredField(typeof(MemoryBuffers), "bufferPool").SetValue(memory, new List<MemoryBuffers.MemBuffer> { slot });
            MemoryBuffers previous = MemoryBuffers.instance;
            var queue = AccessTools.FieldRefAccess<Director, int>("FramesToProcess");
            var inEngine = AccessTools.FieldRefAccess<Director, bool>("InEngine");
            var settings = new SinglePlayerTickRegistration();
            settings.Configure(true, 100, true);
            try
            {
                MemoryBuffers.instance = memory;
                AccessTools.DeclaredField(typeof(Director), "engineRunning").SetValue(director, true);
                AccessTools.DeclaredField(typeof(Director), "engineFrameTime").SetValue(director, 1.0 / 300);
                Set("queue", queue);
                Set("inEngine", inEngine);
                Set("running", AccessTools.FieldRefAccess<Director, bool>("engineRunning"));
                Set("frameTime", AccessTools.FieldRefAccess<Director, double>("engineFrameTime"));
                Set("pool", AccessTools.FieldRefAccess<MemoryBuffers, List<MemoryBuffers.MemBuffer>>("bufferPool"));
                Set("owner", settings);
                Set("clockMask", 63);
                Set("installed", true);
                queue(director) = 2;
                Assert.AreEqual(false, Invoke("ClaimTick", director));
                Assert.AreEqual(2, queue(director));
                slot.locked = false;
                Assert.AreEqual(true, Invoke("ClaimTick", director));
                Assert.AreEqual(1, queue(director));
                Assert.IsTrue(inEngine(director));
                object[] save = { director, false };
                Invoke("BeginSave", save);
                Assert.AreEqual(true, save[1]);
                Assert.AreEqual(0, queue(director));
                Invoke("CreditTick", director);
                Invoke("ForceTick", director);
                Assert.AreEqual(false, Invoke("ClaimTick", director));
                Assert.AreEqual(0, queue(director));
                Assert.IsTrue(inEngine(director));
                var error = new InvalidOperationException("save failed");
                Assert.AreSame(error, Invoke("EndSave", true, error));
                Invoke("CreditTick", director);
                Assert.AreEqual(1, queue(director));

                settings.Configure(true, 100, true, clockCredit: false);
                int consumed = 0;
                Parallel.Invoke(
                    () => { for (int i = 0; i < 500; i++) Invoke("CreditTick", director); },
                    () => { for (int i = 0; i < 500; i++) Invoke("CreditTick", director); },
                    () => { for (int i = 0; i < 500; i++) if ((bool)Invoke("ClaimTick", director)) consumed++; });
                Assert.AreEqual(1001, consumed + queue(director));
                AccessTools.DeclaredField(typeof(Director), "multiplayerGame").SetValue(director, true);
                Assert.IsFalse(SinglePlayerTickScheduling.IsAccelerated(director));
            }
            finally
            {
                Invoke("EndWorker", director, null);
                Set("installed", false);
                Set("owner", null);
                Set("clockMask", 0);
                Set("clockDirector", null);
                Set("saveDirector", null);
                Set("saveDepth", 0);
                MemoryBuffers.instance = previous;
            }

            void Set(string name, object value) => scheduler.GetField(name, PrivateStatic).SetValue(null, value);
            object Invoke(string name, params object[] arguments) => scheduler.GetMethod(name, PrivateStatic).Invoke(null, arguments);
        }

        [TestMethod]
        public void InputAdvanceSpendsOnlyPublishedCreditAndDoesNotBlockNormalSaveDrain()
        {
            var director = (Director)FormatterServices.GetUninitializedObject(typeof(Director));
            var memory = (MemoryBuffers)FormatterServices.GetUninitializedObject(typeof(MemoryBuffers));
            var slot = new MemoryBuffers.MemBuffer { locked = true };
            AccessTools.DeclaredField(typeof(MemoryBuffers), "bufferPool").SetValue(memory, new List<MemoryBuffers.MemBuffer> { slot });
            MemoryBuffers previous = MemoryBuffers.instance;
            var queue = AccessTools.FieldRefAccess<Director, int>("FramesToProcess");
            var inEngine = AccessTools.FieldRefAccess<Director, bool>("InEngine");
            var rate = AccessTools.FieldRefAccess<Director, double>("engineFrameTime");
            var registration = new InputTickAdvanceRegistration();
            registration.SetEnabled(true);
            try
            {
                MemoryBuffers.instance = memory;
                AccessTools.DeclaredField(typeof(Director), "engineRunning").SetValue(director, true);
                rate(director) = 1.0 / 40;
                Set("queue", queue);
                Set("inEngine", inEngine);
                Set("frameTime", rate);
                Set("running", AccessTools.FieldRefAccess<Director, bool>("engineRunning"));
                Set("pool", AccessTools.FieldRefAccess<MemoryBuffers, List<MemoryBuffers.MemBuffer>>("bufferPool"));
                Set("inputRegistration", registration);
                Set("clockMask", 63);
                Set("installed", true);
                Set("renderReleaseReady", true);

                Assert.AreEqual(false, Call("TryQueueInputAdvance", director));
                slot.locked = false;
                inEngine(director) = true;
                Assert.AreEqual(false, Call("TryQueueInputAdvance", director));
                registration.ConfigurePresentation(true, 8);
                Assert.AreEqual(true, Call("TryQueueInputAdvance", director));
                inEngine(director) = false;
                Assert.AreEqual(false, Call("TryQueueInputAdvance", director));
                Call("CreditTick", director);
                Assert.AreEqual(1, queue(director), "An unclaimed advance becomes the ordinary timer tick.");
                var signal = typeof(SinglePlayerTickScheduling).GetField("publication", PrivateStatic);
                int before = (int)signal.GetValue(null);
                Assert.AreEqual(true, Call("ClaimTick", director));
                Call("AfterFreeBuffer", true, slot);
                slot.gotData = true;
                Call("ReleaseSlot", slot, false);
                Call("AfterRun", new object[] { null });
                Assert.AreEqual(before + 1, (int)signal.GetValue(null), "A timer arriving before the claim must still wake the late reader.");
                slot.gotData = false;
                Assert.AreEqual(0, queue(director));
                inEngine(director) = false;

                var pacing = new SinglePlayerTickRegistration();
                pacing.SetNormalSpeedPacing(true);
                pacing.Configure(true, 100, true, clockCredit: false);
                Set("owner", pacing);
                Assert.AreEqual(true, Call("TryQueueInputAdvance", director));
                Assert.AreEqual(true, Call("ClaimTick", director));
                Call("AfterFreeBuffer", true, null);
                Call("AfterRun", new object[] { null });
                Assert.AreEqual(0, queue(director), "An unpublished advance cannot turn into an extra regular tick.");

                Assert.AreEqual(true, Call("TryQueueInputAdvance", director));
                Call("CreditTick", director);
                slot.locked = true;
                Assert.AreEqual(false, Call("ClaimTick", director));
                Assert.AreEqual(1, queue(director), "The timer has paid for this step, so backpressure must preserve it.");
                slot.locked = false;
                Assert.AreEqual(true, Call("ClaimTick", director));
                Call("CreditTick", director);
                Call("AfterFreeBuffer", true, null);
                Call("AfterRun", new object[] { null });
                Assert.AreEqual(2, queue(director), "Retry the paid step and keep the following tick.");
                Call("ResetQueue", director);

                Assert.AreEqual(true, Call("TryQueueInputAdvance", director));
                Call("CreditTick", director);
                Call("PauseInput", director, true);
                Assert.AreEqual(1, queue(director), "Cancelling the click must preserve ordinary work.");
                Call("ResetQueue", director);
                Set("owner", null);
                inEngine(director) = false;

                Assert.AreEqual(true, Call("TryQueueInputAdvance", director));
                Assert.AreEqual(true, Call("ClaimTick", director));
                Call("CreditTick", director);
                Call("FinishInputRun", true);
                Assert.AreEqual(0, queue(director), "The timer credit already queued during publication pays the advance.");
                inEngine(director) = false;

                Assert.AreEqual(true, Call("TryQueueInputAdvance", director));
                Assert.AreEqual(true, Call("ClaimTick", director));
                Call("FinishInputRun", false);
                inEngine(director) = false;
                Call("CreditTick", director);
                Assert.AreEqual(1, queue(director), "An unpublished tick owes no credit.");

                object[] save = { director, false };
                Call("BeginSave", save);
                Assert.AreEqual(true, save[1]);
                Assert.AreEqual(true, Call("ClaimTick", director), "Normal saves can drain regular work.");
                inEngine(director) = false;
                Call("EndSave", true, null);
                Assert.AreEqual(true, Call("TryQueueInputAdvance", director));
                rate(director) = 1.0 / 250;
                Assert.AreEqual(false, Call("ClaimTick", director));
                Assert.AreEqual(0, queue(director));
                AccessTools.DeclaredField(typeof(Director), "multiplayerGame").SetValue(director, true);
                rate(director) = 1.0 / 40;
                Assert.AreEqual(false, Call("TryQueueInputAdvance", director));
            }
            finally
            {
                Call("EndWorker", director, null);
                Call("ClearInputAdvance");
                Set("owner", null);
                Set("inputRegistration", null);
                Set("installed", false);
                Set("renderReleaseReady", false);
                Set("clockMask", 0);
                Set("saveDirector", null);
                Set("saveDepth", 0);
                Set("savePausesClaims", false);
                MemoryBuffers.instance = previous;
            }
        }

        [TestMethod]
        public void ReleaseStoreDropsLeaseBeforeEvenAnImmediatelyReusedSlot()
        {
            var memory = (MemoryBuffers)FormatterServices.GetUninitializedObject(typeof(MemoryBuffers));
            var slot = new MemoryBuffers.MemBuffer { locked = true };
            var source = PatchProcessor.GetOriginalInstructions(AccessTools.DeclaredMethod(typeof(MemoryBuffers), "returnBuffer"));
            var edited = ((IEnumerable<CodeInstruction>)Call("EditBufferRelease", source)).ToList();
            Assert.AreEqual("ReleaseSlot", ((MethodInfo)edited[edited.Count - 2].operand).Name);
            Set("installed", true);
            Set("renderReleaseReady", true);
            object[] frame = { null };
            Call("BeginUpdate", frame);
            try
            {
                Call("AfterClaimRead", memory, slot);
                Call("ReleaseSlot", slot, false);
                Assert.IsFalse(slot.locked);
                slot.locked = true; // the worker reserved the freed slot but has not written beingFilled
                var error = new InvalidOperationException("foreign postfix failed");
                Assert.AreSame(error, Call("EndUpdate", frame[0], error));
                Assert.IsTrue(slot.locked);
            }
            finally
            {
                Set("installed", false);
                Set("renderReleaseReady", false);
            }
        }

        private static void Set(string name, object value) =>
            typeof(SinglePlayerTickScheduling).GetField(name, PrivateStatic).SetValue(null, value);

        private static object Call(string name, params object[] arguments) =>
            typeof(SinglePlayerTickScheduling).GetMethod(name, PrivateStatic).Invoke(null, arguments);

        [TestMethod]
        public void RadarFallbackRespectsExplicitRequestsInEachModeAndWithdrawal()
        {
            var host = new RadarRefreshRegistration(false);
            var speed = new RadarRefreshRegistration(true) { Interval = 17, Fallback = true };
            var other = new RadarRefreshRegistration(true);
            var requests = new[] { host, speed, other };
            Assert.AreEqual((0, 17), RadarPresentation.ResolveIntervals(requests));
            host.Interval = 100;
            Assert.AreEqual((100, 100), RadarPresentation.ResolveIntervals(requests));
            other.Interval = 50;
            Assert.AreEqual((100, 50), RadarPresentation.ResolveIntervals(requests));
            speed.Fallback = false;
            Assert.AreEqual((100, 17), RadarPresentation.ResolveIntervals(requests));
            host.Fallback = true;
            speed.Interval = 0;
            Assert.AreEqual((100, 50), RadarPresentation.ResolveIntervals(requests));
            other.Interval = 0;
            Assert.AreEqual((100, 100), RadarPresentation.ResolveIntervals(requests));
        }

        [TestMethod]
        public void RadarCadenceRedrawsForNewLayoutOrSessionEvenInsideInterval()
        {
            Assert.IsFalse(RadarPresentation.ShouldDraw(50, 49, 1000, 48, 0, false));
            Assert.IsTrue(RadarPresentation.ShouldDraw(50, 50, 1000, 49, 0, false));
            Assert.IsTrue(RadarPresentation.ShouldDraw(50, 49, 1000, 48, 0, true));
            Assert.IsTrue(RadarPresentation.ShouldDraw(50, 1050, 1000, 50, 1040, false));
            Assert.IsTrue(RadarPresentation.ShouldDraw(0, 49, 1000, 48, 48, false));
        }

        [TestMethod]
        public void PendingUploadIsBoundedAndOtherRefreshOwnersKeepTheirCadence()
        {
            var fast = new RadarRefreshRegistration(true) { Interval = 17, Fallback = true, PaceUploads = true };
            var other = new RadarRefreshRegistration(false) { Interval = 100 };
            Assert.IsFalse(RadarPresentation.CanPaceUploads(new[] { fast, other }));
            other.Interval = 0;
            Assert.IsTrue(RadarPresentation.CanPaceUploads(new[] { fast, other }));
            Assert.IsTrue(RadarPresentation.AwaitingUpload(8, 7, 99, 1000));
            Assert.IsFalse(RadarPresentation.AwaitingUpload(8, 8, 20, 1000));
            Assert.IsFalse(RadarPresentation.AwaitingUpload(8, 7, 100, 1000));
        }

        [TestMethod]
        public void IdleScanTracksLiveZoneMembership()
        {
            var zones = new System.Collections.Generic.Dictionary<int, object>();
            Assert.IsFalse(APIShared.ScriptExtenderFixes.IdleTriggerScan.ShouldScan(zones));
            zones.Add(9, new object());
            Assert.IsTrue(APIShared.ScriptExtenderFixes.IdleTriggerScan.ShouldScan(zones));
            zones.Clear();
            Assert.IsFalse(APIShared.ScriptExtenderFixes.IdleTriggerScan.ShouldScan(zones));
            Assert.IsTrue(APIShared.ScriptExtenderFixes.IdleTriggerScan.ShouldScan(null));
        }

        [TestMethod]
        public void CameraGroupingRequiresAllNormalOwnersAndRejectsJumps()
        {
            var a = new RadarRefreshRegistration(false) { Interval = 100, PanInterval = 33 };
            var b = new RadarRefreshRegistration(false) { Interval = 50 };
            var requests = new[] { a, b, new RadarRefreshRegistration(true) { Interval = 17 } };
            Assert.AreEqual(0, RadarPresentation.ResolvePan(requests));
            b.PanInterval = 16;
            Assert.AreEqual(16, RadarPresentation.ResolvePan(requests));
            b.Interval = 0;
            Assert.AreEqual(33, RadarPresentation.ResolvePan(requests));
            var speed = requests[2];
            speed.NormalTicks = 16;
            Assert.AreEqual(0, RadarPresentation.ResolvePan(requests, true));
            Assert.AreEqual(33, RadarPresentation.ResolvePan(requests));
            speed.PanInterval = 25;
            Assert.AreEqual(25, RadarPresentation.ResolvePan(requests, true));
            a.Interval = 0;
            Assert.AreEqual(25, RadarPresentation.ResolvePan(requests, true));
            Assert.AreEqual(0, RadarPresentation.ResolvePan(requests));
            Assert.IsTrue(RadarPresentation.ShouldDrawWithTicks(25, 100, 1000, 98, 75, false, 16, 3));
            Assert.IsTrue(RadarPresentation.ShouldDrawWithTicks(25, 100, 1000, 98, 95, false, 16, 16));
            Assert.IsFalse(RadarPresentation.ShouldDrawWithTicks(25, 100, 1000, 98, 95, false, 16, 3));
            Assert.IsTrue(RadarPresentation.SmallPan(21, 14, 13, 30));
            Assert.IsFalse(RadarPresentation.SmallPan(21, 14, 13, 31));
            Assert.IsFalse(RadarPresentation.SmallPan(int.MinValue, 0, int.MaxValue, 0));
        }

        [TestMethod]
        public void RadarTickBudgetHonorsFasterTimeRequestAndLayoutInvalidation()
        {
            Assert.IsFalse(RadarPresentation.ShouldDrawWithTicks(0, 100, 1000, 98, 80, false, 16, 15));
            Assert.IsTrue(RadarPresentation.ShouldDrawWithTicks(0, 100, 1000, 98, 80, false, 16, 16));
            Assert.IsTrue(RadarPresentation.ShouldDrawWithTicks(0, 100, 1000, 98, 80, true, 16, 1));
            Assert.IsTrue(RadarPresentation.ShouldDrawWithTicks(20, 100, 1000, 98, 80, false, 16, 1));
            Assert.IsFalse(RadarPresentation.ShouldDrawWithTicks(21, 100, 1000, 98, 80, false, 16, 1));
        }

        [TestMethod]
        public void ContinuousWorkerPausesAtBudgetOrStalledFrame()
        {
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldPauseWorker(99, 1000, 98, 85, 15, true));
            Assert.IsTrue(SinglePlayerTickScheduling.ShouldPauseWorker(100, 1000, 98, 85, 15, true));
            Assert.IsTrue(SinglePlayerTickScheduling.ShouldPauseWorker(100, 1000, 50, 50, 15, true));
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldPauseWorker(100, 1000, 50, 99, 15, true));
            Assert.IsTrue(SinglePlayerTickScheduling.ShouldPauseWorker(114, 1000, 50, 99, 15, true));
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldPauseWorker(100, 1000, 50, 99, 0, true));
        }

        [TestMethod]
        public void RadarMergeExchangesExclusiveArraysAndRejectsClaimedReaders()
        {
            var a = new MemoryBuffers.MemBuffer { gotData = true, radarMap = new byte[] { 1 } };
            var b = new MemoryBuffers.MemBuffer { locked = true, beingFilled = true, radarMap = new byte[] { 2 } };
            Assert.IsTrue(RadarPresentation.TryMergeRadar(a, b));
            b.radarMap[0] = 3;
            Assert.AreEqual((byte)2, a.radarMap[0]);
            a.locked = true;
            Assert.IsFalse(RadarPresentation.TryMergeRadar(a, b));
        }

        [TestMethod]
        public void WorkerYieldsOnlyWhileUnityHasFallenBehind()
        {
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldYield(100, 1000, 96, 0, 15));
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldYield(100, 1000, 51, 0, 15));
            Assert.IsTrue(SinglePlayerTickScheduling.ShouldYield(100, 1000, 50, 0, 15));
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldYield(100, 1000, 50, 90, 15));
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldYield(100, 1000, 0, 0, 15));
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldYield(100, 1000, 50, 0, 0));
        }

        [TestMethod]
        public void DirectorUpdateReturnsClaimedReaderWhenDrawingThrows()
        {
            Type scheduler = typeof(SinglePlayerTickScheduling);
            var installed = scheduler.GetField("installed", PrivateStatic);
            var memory = (MemoryBuffers)FormatterServices.GetUninitializedObject(typeof(MemoryBuffers));
            var slot = new MemoryBuffers.MemBuffer { locked = true, processed = true };
            object[] state = { null };
            var error = new InvalidOperationException("render failed");
            try
            {
                installed.SetValue(null, true);
                Set("renderReleaseReady", true);
                scheduler.GetMethod("BeginUpdate", PrivateStatic).Invoke(null, state);
                scheduler.GetMethod("AfterClaimRead", PrivateStatic).Invoke(null, new object[] { memory, slot });
                var result = scheduler.GetMethod("EndUpdate", PrivateStatic).Invoke(null, new[] { state[0], error });
                Assert.AreSame(error, result);
                Assert.IsFalse(slot.locked);
                Assert.IsFalse(slot.gotData);
                Assert.IsTrue(slot.processed);
            }
            finally
            {
                Set("renderReleaseReady", false);
                installed.SetValue(null, false);
            }
        }

        [TestMethod]
        public unsafe void RadarUploadRetainsExactPixelsAndSamplesAfterSlotReuse()
        {
            Type radar = typeof(RadarPresentation);
            byte[] rented = { 12, 34, 56, 78 };
            byte[] next = { 90, 91, 92, 93 };
            var sample = new RadarProjectionSamples(97, 8, 1, 2, 3, 4, 5);
            var memory = new MemoryBuffers.MemBuffer { beingFilled = true, radarMap = rented };
            try
            {
                Set("ready", true);
                fixed (byte* address = rented)
                {
                    Set("resultAddress", (IntPtr)address);
                    Set("resultEpoch", 0);
                    Set("result", sample);
                    Set("drew", true);
                    Invoke("StampBuffer", memory);
                }
                object[] process = { null, rented, rented, null, true };
                Invoke("AfterProcess", process);
                byte[] staged = (byte[])process[2];
                Assert.AreNotSame(rented, staged);
                rented[0] = 0;
                Assert.AreEqual((byte)12, staged[0]);
                Assert.IsFalse(RadarPresentation.TryGetDisplayedProjection(out _));

                memory.radarMap = next;
                fixed (byte* address = next)
                {
                    Set("resultAddress", (IntPtr)address);
                    Set("resultEpoch", 0);
                    Set("drew", false);
                    Invoke("StampBuffer", memory);
                }
                var unread = new MemoryBuffers.MemBuffer { gotData = true, radarMap = rented };
                memory.locked = true;
                Assert.IsTrue(RadarPresentation.TryMergeRadar(unread, memory));
                Assert.AreSame(rented, unread.radarMap, "Skipped draws must preserve the older image.");
                Assert.AreSame(next, memory.radarMap);
                process = new object[] { null, next, next, staged, true };
                Invoke("AfterProcess", process);
                Assert.AreSame(staged, process[2]);
                Invoke("AfterUpload", staged, false, null);
                Assert.IsFalse(RadarPresentation.TryGetDisplayedProjection(out _));
                Invoke("AfterUpload", staged, true, null);
                Assert.IsTrue(RadarPresentation.TryGetDisplayedProjection(out var uploaded));
                Assert.AreEqual(97L, uploaded.Sequence);
                Assert.AreEqual(5, uploaded.OddRowCenter);
                Invoke("ResetEpoch");
                Assert.IsFalse(RadarPresentation.TryGetDisplayedProjection(out _));
            }
            finally
            {
                Set("ready", false);
                Set("staged", null);
                Set("pending", default(RadarProjectionSamples));
                Set("displayed", default(RadarProjectionSamples));
                Set("epoch", 0);
                ClearResult();
            }

            void Set(string name, object value) => radar.GetField(name, PrivateStatic).SetValue(null, value);
            object Invoke(string name, params object[] arguments) => radar.GetMethod(name, PrivateStatic).Invoke(null, arguments);
            void ClearResult() => Invoke("ResetResult");
        }
    }
}
