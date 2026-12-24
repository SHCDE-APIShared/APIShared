using System;
using System.Threading;
using APIShared.Events;

namespace APIShared.Pathfinding
{
    /// <summary>Observes the original tile-refresh coordinates after the native helper returns.
    /// Both arguments are the native values for the current invocation. A refresh is not a
    /// notification that a tile changed terrain or that the path-component grid was rebuilt.</summary>
    public delegate void TileRefreshHandler(int tileY, int tileId);

    /// <summary>Process-owned, ordered observers of the native tile-refresh helper.</summary>
    public static class TileRefreshBroker
    {
        private static readonly TileRefreshRegistry Registry = new TileRefreshRegistry(
            TileRefreshNative.EnsureInstalled, TileRefreshNative.SetDemand, TileRefreshNative.ReportFailure);

        /// <summary>Total isolated observer exceptions since APIShared loaded.</summary>
        public static long CallbackFailures => Registry.CallbackFailures;

        /// <summary>Registers an initially disabled observer with an exact owner GUID and ID.
        /// Register on the Unity thread during LibraryLoaded, after APIShared has initialized.
        /// The first registration acquires the exclusive native site for the process. An occupied
        /// entry, unsupported image, invalid arguments or duplicate identity returns false.
        /// Successful registration returns a handle and an empty reason.</summary>
        /// <remarks>Callbacks run synchronously on the native caller's thread, outside the registry
        /// lock, ordered by ascending order, then ordinal owner and ID. Each dispatch captures its
        /// enabled observers at entry. There is no replay, mutation, veto or thread dispatch.
        /// A refresh started from an observer still runs its original without observation.
        /// Do not block, call Unity APIs, or mutate the simulation from an observer. Use deterministic
        /// behavior and equivalent activation on peers if an observation feeds simulation work.</remarks>
        public static bool TryRegister(string ownerGuid, string registrationId, int order, TileRefreshHandler post,
            out TileRefreshRegistration registration, out string reason)
            => Registry.TryRegister(ownerGuid, registrationId, order, post, false, out registration, out reason);

        /// <summary>Registers an initially disabled edge adjustment with an exact owner GUID and ID; same
        /// registration rules, identity space and handle as <see cref="TryRegister"/>.</summary>
        /// <remarks>Vanilla's tile-refresh helper recomputes the path-edge (direction) byte of the refreshed
        /// tile and of its eight neighbours. An enabled adjustment runs synchronously right after the original
        /// returns, before every observer, ordered among adjustments like observers. It may change the path-edge
        /// bytes of exactly those nine tiles, for example to remove an edge its own feature added through tile
        /// flags. Results must follow only from synchronized simulation state so all peers compute the same bytes,
        /// and activation must be equivalent on all peers. Do not change other tiles or other simulation data,
        /// block, call Unity APIs or start another refresh; a refresh started inside an adjustment runs its
        /// original without adjustments or observers. Vanilla's full path-edge rebuild does not use this helper
        /// and is not covered. Exceptions are isolated and counted like observer failures.</remarks>
        public static bool TryRegisterEdgeAdjustment(string ownerGuid, string registrationId, int order, TileRefreshHandler adjust,
            out TileRefreshRegistration registration, out string reason)
            => Registry.TryRegister(ownerGuid, registrationId, order, adjust, true, out registration, out reason);

        internal static void Dispatch(IntPtr manager, int tileY, int tileId, TileRefreshNative.NativeCall original)
            => Registry.Invoke(manager, tileY, tileId, original);
    }

    /// <summary>Owns one tile-refresh observer. Dispose it when the owning feature is retired.</summary>
    public sealed class TileRefreshRegistration : IDisposable
    {
        private readonly TileRefreshRegistry registry;
        internal readonly RegistrationKey Key;
        internal readonly TileRefreshHandler Post;
        // True for edge adjustments: they run before every observer.
        internal readonly bool AdjustsEdges;
        internal int Failures;

        internal TileRefreshRegistration(TileRefreshRegistry registry, RegistrationKey key, TileRefreshHandler post, bool adjustsEdges)
        {
            this.registry = registry;
            Key = key;
            Post = post;
            AdjustsEdges = adjustsEdges;
        }

        /// <summary>Changes activation for future dispatches from any thread. An already captured
        /// dispatch may still invoke this observer. Calls after disposal have no effect.</summary>
        public void SetEnabled(bool enabled) => registry.SetEnabled(this, enabled);

        /// <summary>Idempotently removes the observer from future snapshots. Already captured
        /// snapshots can still invoke it. The shared native hook remains installed.</summary>
        public void Dispose() => registry.Remove(this);
    }

    internal sealed class TileRefreshRegistry
    {
        private static readonly Func<TileRefreshRegistration, RegistrationKey> KeyOf = item => item.Key;
        private readonly OrderedActivationSet<TileRefreshRegistration> registrations;
        private readonly Action<TileRefreshRegistration, Exception> reportFailure;
        private long failures;
        // A refresh started by an observer still gets its edge adjustments; one started by an adjustment
        // (forbidden by contract) gets neither, so a misbehaving adjustment cannot recurse.
        [ThreadStatic] private static bool notifying;
        [ThreadStatic] private static bool adjusting;

        internal TileRefreshRegistry(Action ensureInstalled, Action<bool> setDemand,
            Action<TileRefreshRegistration, Exception> reportFailure)
        {
            registrations = new OrderedActivationSet<TileRefreshRegistration>(KeyOf, ensureInstalled, setDemand);
            this.reportFailure = reportFailure;
        }

        internal long CallbackFailures => Interlocked.Read(ref failures);

        internal bool TryRegister(string owner, string id, int order, TileRefreshHandler post,
            out TileRefreshRegistration registration, out string reason)
            => TryRegister(owner, id, order, post, false, out registration, out reason);

        internal bool TryRegister(string owner, string id, int order, TileRefreshHandler post, bool adjustsEdges,
            out TileRefreshRegistration registration, out string reason)
        {
            registration = null;
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id) || post == null)
            {
                reason = "Owner GUID, registration ID and callback are required.";
                return false;
            }
            var candidate = new TileRefreshRegistration(this, new RegistrationKey(owner, id, order), post, adjustsEdges);
            if (!registrations.TryAdd(candidate, out reason)) return false;
            registration = candidate;
            return true;
        }

        internal void SetEnabled(TileRefreshRegistration registration, bool enabled) => registrations.SetEnabled(registration, enabled);

        internal void Remove(TileRefreshRegistration registration) => registrations.Remove(registration);

        internal void Invoke(IntPtr manager, int tileY, int tileId, TileRefreshNative.NativeCall original)
        {
            TileRefreshRegistration[] snapshot = registrations.Active;
            original(manager, tileY, tileId);
            if (snapshot.Length == 0 || adjusting) return;
            bool notify = !notifying;
            notifying = true;
            try
            {
                // Edge adjustments first, so observers see the final path-edge bytes; same snapshot order otherwise.
                for (int pass = 0; pass < 2; pass++)
                {
                    if (pass == 1 && !notify) break;
                    adjusting = pass == 0;
                    foreach (TileRefreshRegistration registration in snapshot)
                    {
                        if (registration.AdjustsEdges != (pass == 0)) continue;
                        try { registration.Post(tileY, tileId); }
                        catch (Exception error)
                        {
                            Interlocked.Increment(ref failures);
                            if (Interlocked.Increment(ref registration.Failures) != 1) continue;
                            try { reportFailure(registration, error); }
                            catch { /* Diagnostics must not interrupt simulation. */ }
                        }
                    }
                }
            }
            finally
            {
                adjusting = false;
                if (notify) notifying = false;
            }
        }
    }
}
