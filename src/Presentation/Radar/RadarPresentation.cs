using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.NativeSites;
using BepInEx.Logging;
using HarmonyLib;
using RedBird.Abstractions.Hooks;
using RedBird.Backends.NativeX64;
using SHCDESE.API.LowLevel;

namespace APIShared.Presentation
{
    /// <summary>One owner's process-lifetime minimap refresh request.</summary>
    public sealed class RadarRefreshRegistration
    {
        internal int Interval, NormalTicks;
        internal bool Fallback;
        internal int PanInterval;

        /// <summary>Opt in to grouping small, continuous camera moves for up to 1-50 ms.
        /// Zero restores immediate draws (default). Any thread. All active normal requests
        /// must agree. Zoom, rotation, pause, jumps and accelerated mode stay immediate.</summary>
        public void SetPanInterval(int milliseconds) => RadarPresentation.SetPanInterval(this, milliseconds);

        /// <summary>Requests a draw every 1-200 ordinary singleplayer ticks, independent
        /// of this registration's accelerated interval. Zero withdraws it. Any thread.</summary>
        public void SetNormalTickInterval(int ticks) => RadarPresentation.SetNormalTicks(this, ticks);
        internal readonly bool AcceleratedOnly;
        internal bool ObserveProjection, PaceUploads;

        /// <summary>Opt in to coalescing accelerated singleplayer draws until Unity uploads
        /// the previous image. Any thread. All applicable nonzero requests must opt in.
        /// Layout changes and a 100 ms retry bypass the wait. Does not change the interval.</summary>
        public void SetUploadPacing(bool enabled) => RadarPresentation.SetUploadPacing(this, enabled);

        internal RadarRefreshRegistration(bool acceleratedOnly) => AcceleratedOnly = acceleratedOnly;

        /// <summary>Sets the preferred interval in real milliseconds. Zero withdraws the request. May be called from any thread.</summary>
        public void SetInterval(int milliseconds) => RadarPresentation.SetInterval(this, milliseconds);

        /// <summary>Replaces this owner's time request with a fallback. Only used when no
        /// explicit time request applies in the current mode. Zero withdraws it. Any thread.</summary>
        public void SetFallbackInterval(int milliseconds) => RadarPresentation.SetInterval(this, milliseconds, true);

        /// <summary>Requests projection samples for the next uploaded draw. May be called from any thread.</summary>
        public void SetProjectionObservation(bool enabled) => RadarPresentation.SetObservation(this, enabled);
    }

    /// <summary>Five native tile samples belonging to the exact square minimap image uploaded on Unity.</summary>
    public readonly struct RadarProjectionSamples
    {
        internal RadarProjectionSamples(long sequence, int width, int a, int b, int c, int d, int e)
        {
            Sequence = sequence; Width = width; TopLeft = a; TopRight = b;
            BottomLeft = c; BottomRight = d; OddRowCenter = e;
        }

        /// <summary>Process-local increasing identifier of the completed native draw.</summary>
        public long Sequence { get; }
        /// <summary>Image width and height in pixels.</summary>
        public int Width { get; }
        /// <summary>Tile at the upper-left projection sample.</summary>
        public int TopLeft { get; }
        /// <summary>Tile at the upper-right projection sample.</summary>
        public int TopRight { get; }
        /// <summary>Tile at the lower-left projection sample.</summary>
        public int BottomLeft { get; }
        /// <summary>Tile at the lower-right projection sample.</summary>
        public int BottomRight { get; }
        /// <summary>Tile at the odd-row center sample.</summary>
        public int OddRowCenter { get; }
    }

    /// <summary>Coordinates native minimap refresh and publishes the projection of the uploaded image.</summary>
    public static class RadarPresentation
    {
        internal const int Rva = 0xF5A40, CallRva = 0x86B9B;
        private const string Feature = "Presentation.Radar";
        private const string AuditedHash = "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2";
        private static readonly byte[] Entry = { 0x48, 0x89, 0x5C, 0x24, 0x10, 0x55 };
        private static readonly byte[] Call = { 0xE8, 0xA0, 0xEE, 0x06, 0x00 };
        private static readonly object Gate = new object();
        private static readonly Dictionary<(string Owner, string Id), RadarRefreshRegistration> Requests =
            new Dictionary<(string, string), RadarRefreshRegistration>();
        private static readonly ConditionalWeakTable<byte[], Stamp> Stamps = new ConditionalWeakTable<byte[], Stamp>();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void DrawRadar(IntPtr radar, IntPtr ret, IntPtr pixels, int x, int y, int wide, int high,
            int width, int height, int zoom, int reserved);

        private static readonly DrawRadar Callback = Draw;
        private static NativeDetour<DrawRadar> hook;
        private static CrusaderLibraryLoadContext context;
        private static ManualLogSource log;
        private static Exception failure;
        private static bool published;
        private static volatile bool ready;
        private static int interval, acceleratedInterval, epoch, drawnEpoch = -1;
        private static int observers, observationRevision, drawnObservationRevision;
        private static long sequence, lastDraw, lastCall;
        private static long uploadedSequence, stagedSequence;
        private static bool paceUploads;
        private const int RotationRva = 0x60AD40C;
        private static int normalTicks, elapsedTicks, panInterval, tickPanInterval;
        private static int previousX, previousY;
        private static bool movedLastCall;
        private static AccessTools.FieldRef<Director, double> secondsPerTick;
        private static (int, int, int, int, int, int, int, int, bool, bool) lastLayout;
        private static byte[] staged;
        private static RadarProjectionSamples pending, displayed;
        private static GameMap stagedFor, displayedFor;
        private static int pendingEpoch, displayedEpoch;
        [ThreadStatic] private static IntPtr resultAddress;
        [ThreadStatic] private static RadarProjectionSamples result;
        [ThreadStatic] private static int resultEpoch;
        [ThreadStatic] private static bool drew;

        internal static void Initialize(CrusaderLibraryLoadContext loadContext, string hash, ManualLogSource logger)
        {
            log = logger;
            if (string.Equals(AuditedHash, hash, StringComparison.OrdinalIgnoreCase)) context = loadContext;
        }

        /// <summary>Registers a unique owner and ID on Unity during native initialization or after readiness.
        /// A registration starts withdrawn. With no interval requests every native draw is allowed.</summary>
        public static bool TryRegister(string ownerGuid, string id, out RadarRefreshRegistration registration, out string reason,
            bool acceleratedOnly = false)
        {
            registration = null;
            reason = null;
            lock (Gate)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(ownerGuid) || string.IsNullOrWhiteSpace(id))
                        throw new ArgumentException("Owner GUID and registration ID are required.");
                    if (Requests.ContainsKey((ownerGuid, id))) throw new ArgumentException("Duplicate radar registration.");
                    EnsureInstalled();
                    registration = new RadarRefreshRegistration(acceleratedOnly);
                    Requests.Add((ownerGuid, id), registration);
                    return true;
                }
                catch (Exception error) { reason = error.GetBaseException().Message; return false; }
            }
        }

        /// <summary>Reads the most recently uploaded square image's sample points on Unity. False before a valid upload or after a map reset.</summary>
        public static bool TryGetDisplayedProjection(out RadarProjectionSamples samples)
        {
            samples = displayed;
            return ready && ReferenceEquals(displayedFor, GameMap.instance) &&
                displayedEpoch == Volatile.Read(ref epoch) && samples.Sequence != 0;
        }

        internal static void SetNormalTicks(RadarRefreshRegistration registration, int ticks)
        {
            if (ticks < 0 || ticks > 200) throw new ArgumentOutOfRangeException(nameof(ticks));
            lock (Gate)
            {
                registration.NormalTicks = ticks;
                int shortest = 0;
                foreach (var request in Requests.Values) shortest = Shorter(shortest, request.NormalTicks);
                Volatile.Write(ref tickPanInterval, ResolvePan(Requests.Values, true));
                Volatile.Write(ref normalTicks, shortest);
            }
        }

        /// <summary>During the writing returnBuffer prefix, after APIShared stamps the
        /// incoming slot, merge its radar into an older unread slot. The caller must exclusively
        /// own both slots and exclude readers until publication. Swaps the arrays so the writer
        /// cannot reuse the displayed pixels. A verified skipped draw keeps the older picture.
        /// False means incompatible slots and the caller must publish them separately.</summary>
        public static bool TryMergeRadar(MemoryBuffers.MemBuffer older, MemoryBuffers.MemBuffer incoming)
        {
            if (older == null || incoming == null || older.locked || older.processed || !older.gotData ||
                older.beingFilled || !incoming.beingFilled || !incoming.locked || incoming.gotData ||
                older.radarMap == null || incoming.radarMap == null || older.radarMap.Length != incoming.radarMap.Length ||
                ReferenceEquals(older.radarMap, incoming.radarMap)) return false;
            if (Stamps.TryGetValue(incoming.radarMap, out var stamp) && stamp.Verified)
            {
                if (stamp.Epoch != Volatile.Read(ref epoch)) return false;
                if (!stamp.Drawn) return true;
            }
            var previous = older.radarMap;
            older.radarMap = incoming.radarMap;
            incoming.radarMap = previous;
            return true;
        }

        internal static void SetInterval(RadarRefreshRegistration registration, int milliseconds, bool fallback = false)
        {
            if (milliseconds < 0 || milliseconds > 1000) throw new ArgumentOutOfRangeException(nameof(milliseconds));
            lock (Gate)
            {
                if (registration.Interval == milliseconds && registration.Fallback == fallback) return;
                registration.Interval = milliseconds;
                registration.Fallback = fallback;
                Volatile.Write(ref paceUploads, CanPaceUploads(Requests.Values));
                PublishPanIntervals();
                var resolved = ResolveIntervals(Requests.Values);
                Volatile.Write(ref interval, resolved.Normal);
                Volatile.Write(ref acceleratedInterval, resolved.Accelerated);
            }
        }

        internal static void SetPanInterval(RadarRefreshRegistration registration, int milliseconds)
        {
            if (milliseconds < 0 || milliseconds > 50) throw new ArgumentOutOfRangeException(nameof(milliseconds));
            lock (Gate)
            {
                registration.PanInterval = milliseconds;
                PublishPanIntervals();
            }
        }

        private static void PublishPanIntervals()
        {
            Volatile.Write(ref panInterval, ResolvePan(Requests.Values));
            Volatile.Write(ref tickPanInterval, ResolvePan(Requests.Values, true));
        }

        // Tick-only SP owners also have a vote when that cadence actually applies.
        // They never constrain multiplayer or a mode with tick pacing suspended.
        internal static int ResolvePan(IEnumerable<RadarRefreshRegistration> requests, bool useTicks = false)
        {
            int result = 0;
            foreach (var request in requests)
            {
                if ((request.AcceleratedOnly || request.Interval == 0) &&
                    (!useTicks || request.NormalTicks == 0)) continue;
                if (request.PanInterval == 0) return 0;
                result = Shorter(result, request.PanInterval);
            }
            return result;
        }

        internal static bool SmallPan(int x, int y, int lastX, int lastY) =>
            Math.Abs((long)x - lastX) <= 16 && Math.Abs((long)y - lastY) <= 16;

        internal static void SetUploadPacing(RadarRefreshRegistration registration, bool enabled)
        {
            lock (Gate)
            {
                registration.PaceUploads = enabled;
                Volatile.Write(ref paceUploads, CanPaceUploads(Requests.Values));
            }
        }

        internal static bool CanPaceUploads(IEnumerable<RadarRefreshRegistration> requests)
        {
            bool any = false;
            foreach (var request in requests)
            {
                if (request.Interval == 0) continue;
                if (!request.PaceUploads) return false;
                any = true;
            }
            return any;
        }

        internal static bool AwaitingUpload(long drawn, long uploaded, long age, long frequency) =>
            drawn != uploaded && age < frequency / 10;

        internal static (int Normal, int Accelerated) ResolveIntervals(IEnumerable<RadarRefreshRegistration> requests)
        {
            int normal = 0, fast = 0, normalDefault = 0, fastDefault = 0;
            foreach (var request in requests)
            {
                if (request.Fallback)
                {
                    if (request.AcceleratedOnly) fastDefault = Shorter(fastDefault, request.Interval);
                    else normalDefault = Shorter(normalDefault, request.Interval);
                }
                else if (request.AcceleratedOnly) fast = Shorter(fast, request.Interval);
                else normal = Shorter(normal, request.Interval);
            }
            int accelerated = Shorter(normal, fast);
            return (normal != 0 ? normal : normalDefault,
                accelerated != 0 ? accelerated : Shorter(normalDefault, fastDefault));
        }

        internal static void SetObservation(RadarRefreshRegistration registration, bool enabled)
        {
            if (Volatile.Read(ref registration.ObserveProjection) == enabled) return;
            lock (Gate)
            {
                if (registration.ObserveProjection == enabled) return;
                Volatile.Write(ref registration.ObserveProjection, enabled);
                int count = enabled ? observers + 1 : observers - 1;
                Volatile.Write(ref observers, count);
                if (enabled && count == 1) Interlocked.Increment(ref observationRevision);
            }
        }

        private static int Shorter(int first, int second) =>
            first == 0 || (second > 0 && second < first) ? second : first;

        private static void EnsureInstalled()
        {
            if (ready) return;
            if (failure != null) throw new InvalidOperationException("Radar service unavailable.", failure);
            var ownership = ApiSharedRuntime.ProcessInstance.NativeOwnership;
            bool claimed = false;
            try
            {
                if (context == null || !context.Memory.Slice(Rva, Entry.Length).SequenceEqual(Entry) ||
                    !context.Memory.Slice(CallRva, Call.Length).SequenceEqual(Call))
                    throw new InvalidOperationException("Radar requires the audited native DLL and LibraryLoaded.");
                secondsPerTick = AccessTools.FieldRefAccess<Director, double>("engineFrameTime");
                var target = context.ModuleHandle + Rva;
                NativeForeignPatchGuard.RequireUnpatched(unchecked((ulong)target.ToInt64()), Entry.Length, "radar entry", Feature);
                NativeForeignPatchGuard.RequireUnpatched(unchecked((ulong)(context.ModuleHandle + CallRva).ToInt64()), Call.Length, "radar caller", Feature);
                NativeIndirectEntry.VerifyBytes(target, Entry);
                NativeIndirectEntry.VerifyBytes(context.ModuleHandle + CallRva, Call);
                ApiSharedNativeSites.Claim(ownership, Feature, new[]
                {
                    new NativeSiteSpan(Rva, Entry.Length, NativeSiteMode.Exclusive),
                    new NativeSiteSpan(CallRva, Call.Length, NativeSiteMode.Observe)
                }, reason => new InvalidOperationException(reason));
                claimed = true;
                InstallManaged();
                var options = new NativeDetourOptions
                {
                    AllowedSchemes = DetourScheme.Indirect, FollowCalls = false, FollowJumps = false,
                    SuspendThreadsDuringPatch = NativeStartupPatchWindow.SuspendThreads
                };
                var request = new DetourRequest<DrawRadar>
                {
                    Name = "APIShared radar", TargetAddress = unchecked((ulong)target.ToInt64()), Callback = Callback
                };
                hook = new NativeDetourBackend(options).CreateDetour(in request) as NativeDetour<DrawRadar>;
                NativeIndirectEntry.Validate(hook, target, Entry, Entry.Length, false);
                NativeForeignPatchGuard.RequireUnpatched(hook, Feature);
                published = true;
                hook.Enable();
                NativeIndirectEntry.Validate(hook, target, Entry, Entry.Length, true);
                NativeForeignPatchGuard.Watch(hook, Feature);
                NativeForeignPatchGuard.Watch(unchecked((ulong)(context.ModuleHandle + CallRva).ToInt64()),
                    Call.Length, "radar caller", Feature);
                ready = true;
            }
            catch (Exception error)
            {
                failure = error;
                if (!published)
                {
                    hook?.Dispose();
                    hook = null;
                    if (claimed) ApiSharedNativeSites.Release(ownership, Feature);
                }
                NativeApiLog.Error(log, $"{Feature} unavailable at 0x{Rva:X}/0x{CallRva:X}: {error}");
                throw;
            }
        }

        private static void InstallManaged()
        {
            var radarField = AccessTools.DeclaredField(typeof(GameMap), "lastRadarMap");
            if (radarField == null || radarField.IsStatic || radarField.FieldType != typeof(byte[]))
                throw new MissingFieldException("GameMap.lastRadarMap");
            var harmony = new Harmony(APISharedPlugin.PluginGuid + ".radar");
            Patch(harmony, typeof(EngineInterface), nameof(EngineInterface.run), new[] { typeof(bool) }, nameof(ResetResult), null);
            Patch(harmony, typeof(MemoryBuffers), nameof(MemoryBuffers.returnBuffer), new[] { typeof(MemoryBuffers.MemBuffer) }, nameof(StampBuffer), null);
            Patch(harmony, typeof(MemoryBuffers), nameof(MemoryBuffers.resetBuffers), Type.EmptyTypes, null, nameof(ResetEpoch));
            Patch(harmony, typeof(MemoryBuffers), nameof(MemoryBuffers.GenerateRadarBuffers), new[] { typeof(int) }, null, nameof(ResetEpoch));
            Patch(harmony, typeof(GameMap), nameof(GameMap.processTestMap),
                new[] { typeof(short[]), typeof(int), typeof(EngineInterface.PlayState), typeof(byte[]) },
                nameof(BeforeProcess), nameof(AfterProcess), nameof(ProcessFailed));
            Patch(harmony, typeof(GameMap), nameof(GameMap.ApplyRadarMap), Type.EmptyTypes,
                nameof(BeforeUpload), nameof(AfterUpload), nameof(UploadFailed));
        }

        private static void Patch(Harmony harmony, Type owner, string method, Type[] parameters,
            string before, string after, string finalize = null)
        {
            var target = AccessTools.DeclaredMethod(owner, method, parameters) ?? throw new MissingMethodException(owner.Name, method);
            harmony.Patch(target, prefix: before == null ? null : new HarmonyMethod(typeof(RadarPresentation), before) { priority = before == nameof(StampBuffer) ? Priority.First : Priority.Normal },
                postfix: after == null ? null : new HarmonyMethod(typeof(RadarPresentation), after) { priority = Priority.Last },
                finalizer: finalize == null ? null : new HarmonyMethod(typeof(RadarPresentation), finalize));
        }

        private static void Draw(IntPtr radar, IntPtr ret, IntPtr pixels, int x, int y, int wide, int high,
            int width, int height, int zoom, int reserved)
        {
            int requested = Volatile.Read(ref interval);
            int accelerated = Volatile.Read(ref acceleratedInterval);
            var director = Director.instance;
            bool fast = accelerated != 0 && SinglePlayerTickScheduling.IsAccelerated(director);
            if (fast) requested = accelerated;
            int steps = Volatile.Read(ref normalTicks);
            if (fast || steps == 0 || ReferenceEquals(director, null) || !director.SimRunning ||
                director.MultiplayerGame || secondsPerTick(director) < 1.0 / 90.5) steps = 0;
            int revision = Volatile.Read(ref observationRevision);
            bool observe = Volatile.Read(ref observers) != 0;
            if (!ready || pixels == IntPtr.Zero || (requested == 0 && steps == 0 && !observe))
            {
                drawnEpoch = -1;
                hook.Original(radar, ret, pixels, x, y, wide, high, width, height, zoom, reserved);
                return;
            }
            resultAddress = pixels;
            resultEpoch = Volatile.Read(ref epoch);
            drew = false;
            var layout = (x, y, wide, high, width, height, zoom,
                Marshal.ReadInt32(context.ModuleHandle, RotationRva), !ReferenceEquals(director, null) && director.Paused, fast);
            long now = Stopwatch.GetTimestamp();
            bool changed = drawnEpoch != resultEpoch || layout != lastLayout ||
                (observe && revision != drawnObservationRevision);
            // Only group consecutive position changes. A stopped camera with a pending
            // displacement gets the exact final frame on the next call. The same draw
            // always produces both the pixel array and the native click table.
            bool moving = previousX != x || previousY != y;
            int pan = steps > 0 ? Volatile.Read(ref tickPanInterval) : Volatile.Read(ref panInterval);
            if (changed && moving && movedLastCall && pan > 0 && !fast && !layout.Item9 &&
                drawnEpoch == resultEpoch && (!observe || revision == drawnObservationRevision) &&
                SmallPan(x, y, lastLayout.Item1, lastLayout.Item2) &&
                (lastLayout.Item1, lastLayout.Item2, wide, high, width, height, zoom,
                 layout.Item8, layout.Item9, fast) == lastLayout)
            {
                changed = false;
                requested = Shorter(requested, pan);
            }
            previousX = x;
            previousY = y;
            movedLastCall = moving;
            bool due = ShouldDrawWithTicks(requested, now, Stopwatch.Frequency, lastCall, lastDraw,
                changed, steps, ++elapsedTicks);
            lastCall = now;
            if (!due || (fast && !changed && Volatile.Read(ref paceUploads) &&
                AwaitingUpload(sequence, Volatile.Read(ref uploadedSequence), now - lastDraw, Stopwatch.Frequency))) return;
            hook.Original(radar, ret, pixels, x, y, wide, high, width, height, zoom, reserved);
            elapsedTicks = 0;
            drawnEpoch = resultEpoch;
            lastDraw = now;
            lastLayout = layout;
            drew = true;
            ++sequence;
            if (observe)
            {
                drawnObservationRevision = revision;
                result = ReadProjection(radar, width, height, sequence);
            }
            else result = default;
        }

        internal static bool ShouldDrawWithTicks(int requested, long now, long frequency, long previousCall,
            long previousDraw, bool changed, int steps, int elapsed) =>
            steps > 0 && requested == 0 ? changed || elapsed >= steps || now - previousCall >= frequency :
            (steps > 0 && elapsed >= steps) || ShouldDraw(requested, now, frequency, previousCall, previousDraw, changed);

        internal static bool ShouldDraw(int requested, long now, long frequency, long previousCall,
            long previousDraw, bool changed) => requested == 0 || changed ||
            now - previousCall >= frequency || now - previousDraw >= requested * frequency / 1000;

        private static unsafe RadarProjectionSamples ReadProjection(IntPtr radar, int width, int height, long id)
        {
            if (radar == IntPtr.Zero || width != height || width < 8 || width > 800 || Marshal.ReadInt32(radar, 0x44) != width)
                return default;
            int* lookup = (int*)Marshal.ReadIntPtr(radar, 0x70);
            if (lookup == null) return default;
            int left = width / 8, right = width * 3 / 8;
            int top = width / 4 & ~1, bottom = width * 3 / 4 & ~1;
            int middle = width / 2 | 1;
            return new RadarProjectionSamples(id, width, lookup[top * width + left], lookup[top * width + right],
                lookup[bottom * width + left], lookup[bottom * width + right], lookup[middle * width + width / 4]);
        }

        private static void ResetResult() => resultAddress = IntPtr.Zero;
        private static void ResetEpoch() => Interlocked.Increment(ref epoch);

        private static unsafe void StampBuffer(MemoryBuffers.MemBuffer __0)
        {
            if (!ready || __0 == null || !__0.beingFilled || __0.radarMap == null) return;
            var pixels = __0.radarMap;
            if (resultAddress == IntPtr.Zero)
            {
                if (Stamps.TryGetValue(pixels, out var previous)) previous.Verified = false;
                return;
            }
            fixed (byte* address = pixels)
            {
                var stamp = Stamps.GetOrCreateValue(pixels);
                stamp.Epoch = resultEpoch;
                stamp.Verified = resultAddress != IntPtr.Zero && resultAddress == (IntPtr)address;
                stamp.Drawn = drew;
                stamp.Sequence = sequence;
                stamp.Projection = result;
            }
            ResetResult();
        }

        private static void BeforeProcess(byte[] ___lastRadarMap, out byte[] __state) => __state = ___lastRadarMap;

        private static Exception ProcessFailed(byte[] __3, ref byte[] ___lastRadarMap, byte[] __state, Exception __exception)
        {
            if (ready && __exception != null && __3 != null && ReferenceEquals(__3, ___lastRadarMap))
                ___lastRadarMap = __state;
            return __exception;
        }

        private static void AfterProcess(GameMap __instance, byte[] __3, ref byte[] ___lastRadarMap, byte[] __state, bool __runOriginal)
        {
            if (!ready || !__runOriginal || __3 == null || !ReferenceEquals(__3, ___lastRadarMap)) return;
            int current = Volatile.Read(ref epoch);
            bool verified = Stamps.TryGetValue(__3, out var stamp) && stamp.Verified;
            if (verified && (!stamp.Drawn || stamp.Epoch != current))
            {
                ___lastRadarMap = pendingEpoch == current && ReferenceEquals(stagedFor, __instance) ? __state : null;
                return;
            }
            if (!verified) return;
            // The producer cannot recycle the source until Director returns this buffer.
            // Unity owns the copy, including when another mod defers ApplyRadarMap.
            if (staged == null || staged.Length != __3.Length || !ReferenceEquals(stagedFor, __instance))
                staged = new byte[__3.Length];
            stagedFor = __instance;
            Buffer.BlockCopy(__3, 0, staged, 0, __3.Length);
            pendingEpoch = current;
            pending = stamp.Projection;
            stagedSequence = stamp.Sequence;
            ___lastRadarMap = staged;
        }

        private static void BeforeUpload(GameMap __instance, ref byte[] ___lastRadarMap, out byte[] __state)
        {
            if (ready && ___lastRadarMap != null && ReferenceEquals(___lastRadarMap, staged) &&
                (!ReferenceEquals(__instance, stagedFor) || pendingEpoch != Volatile.Read(ref epoch)))
                ___lastRadarMap = null;
            __state = ready ? ___lastRadarMap : null;
        }

        private static void AfterUpload(byte[] __state, bool __runOriginal, byte[] ___lastRadarMap)
        {
            if (!ready || !__runOriginal || __state == null || ___lastRadarMap != null) return;
            displayed = ReferenceEquals(__state, staged) ? pending : default;
            displayedEpoch = pendingEpoch;
            displayedFor = stagedFor;
            // Sequence numbers span epochs. An old upload cannot acknowledge a newer draw.
            if (ReferenceEquals(__state, staged)) Volatile.Write(ref uploadedSequence, stagedSequence);
        }

        private static Exception UploadFailed(byte[] __state, Exception __exception)
        {
            if (ready && __state != null && __exception != null) displayed = default;
            return __exception;
        }

        private sealed class Stamp
        {
            public Stamp() { }
            internal int Epoch;
            internal bool Verified, Drawn;
            internal long Sequence;
            internal RadarProjectionSamples Projection;
        }
    }
}
