using System;
using System.Collections.Generic;
using System.Linq;
using APIShared.Events;
using BepInEx.Logging;
using Microsoft.Extensions.Logging;
using RedBird.Abstractions.Hooks;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.Backends.NativeX64;
using RedBird.Core.Memory;
using RedBird.X64.Hooks.Transaction;

namespace APIShared.NativeSites
{
    /// <summary>Cooperative function entries. Existing APIShared services retain priority.
    /// No implicit adoption of external patches. Registration requires the synchronous
    /// LibraryLoaded startup thread after APIShared initialization.</summary>
    public static class SharedDetours
    {
        private static volatile DetourHub current;
        private static readonly RefusalLog history = new RefusalLog();
        internal static void Bind(ScanRegion region, string hash, ManualLogSource log)
        {
            if (current != null) throw new InvalidOperationException("Shared detours already initialized.");
            current = new DetourHub(region, hash, ApiSharedRuntime.ProcessInstance.NativeOwnership,
                () => SHCDESE.BepInEx.Bootstrap.Plugin.Instance.LoggerFactory, log, history);
        }

        /// <summary>Register one or more entries together. IDs are ordinal, stable and unique
        /// per mod. On refusal no member is activated. Keep the handle to toggle the group.</summary>
        public static bool TryRegisterGroup(this ModApiClient client, string groupId,
            DetourRegistration[] entries, out DetourGroup group, out string reason)
        {
            var hub = current;
            group = null;
            if (hub == null || !NativeStartupPatchWindow.IsOpen || !NativeForeignPatchGuard.IsBound ||
                !hub.IsBound)
            {
                reason = "Requires APIShared native initialization and the LibraryLoaded startup thread.";
                if (hub == null) history.Record(client?.OwnerGuid, groupId, entries, reason);
                else hub.RecordRefusal(client?.OwnerGuid, groupId, entries, reason);
                return false;
            }
            return hub.Register(client?.OwnerGuid, groupId, entries, out group, out reason);
        }

        /// <summary>Any thread. Sorted, immutable diagnostic copy including the first 256 refused
        /// participants. Describes logical participation, not proof of a native invocation.</summary>
        public static IReadOnlyList<DetourStatus> GetSnapshot() =>
            GetDiagnostics().Entries;

        /// <summary>Immutable process snapshot including totals and bounded refusal details. Any thread.</summary>
        public static DetourDiagnostics GetDiagnostics() =>
            current?.Diagnostics() ?? history.Combine(Array.Empty<DetourStatus>(), 0);

        internal static void Report() => current?.Report();
    }

    internal sealed class DetourHub
    {
        internal readonly object Sync = new object();
        private readonly ScanRegion image;
        private readonly string hash;
        private readonly NativeOwnershipRegistry registry;
        private readonly Func<ILoggerFactory> factory;
        private readonly ManualLogSource log;
        private readonly Lazy<NativePeImage> pe;
        private readonly Lazy<IReadOnlyList<KeyValuePair<string, NativeSiteSpan[]>>> builtIns;
        private readonly Dictionary<int, DetourSite> sites = new Dictionary<int, DetourSite>();
        private readonly List<Participant> members = new List<Participant>();
        internal readonly RefusalLog History;
        private bool registering;
        internal readonly int ImageLength;
        internal volatile Participant[][] Active = Array.Empty<Participant[]>();
        internal bool IsBound => registry.IsBound;
        internal IntPtr Module => new IntPtr(unchecked((long)image.BaseAddress));

        internal DetourHub(ScanRegion image, string hash, NativeOwnershipRegistry registry,
            Func<ILoggerFactory> factory, ManualLogSource log, RefusalLog history = null)
        {
            History = history ?? new RefusalLog();
            this.image = image;
            ImageLength = image.Span.Length;
            this.hash = hash;
            this.registry = registry;
            this.factory = factory;
            this.log = log;
            pe = new Lazy<NativePeImage>(() => NativePeImage.Parse(image.Span));
            builtIns = new Lazy<IReadOnlyList<KeyValuePair<string, NativeSiteSpan[]>>>(ApiSharedNativeSites.All);
        }

        internal void Error(string message)
        {
            try { NativeApiLog.Error(log, "Shared detours: " + message); } catch { }
        }

        internal bool Register(string owner, string id, DetourRegistration[] requested,
            out DetourGroup group, out string reason)
        {
            group = null;
            reason = "Missing owner, group, or entries.";
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id) ||
                requested == null || requested.Length == 0) return Refuse(owner, id, requested, reason);
            var candidate = new DetourGroup(this, owner, id);
            var entries = (DetourRegistration[])requested.Clone();
            if (entries.Any(e => e == null))
            {
                reason = "Null registration.";
                return Refuse(owner, id, entries, reason);
            }
            var additions = entries.Select(e => new Participant(candidate, e)).ToArray();
            lock (Sync)
            {
                if (registering) { reason = "Nested registration."; RecordRefusal(owner, id, entries, reason); return false; }
                registering = true;
                try
                {
                    if (members.Any(p => p.Group.Owner == owner && p.Group.Id == id))
                        throw new InvalidOperationException("Duplicate group ID.");
                    var ids = new HashSet<string>(members.Where(p => p.Group.Owner == owner).Select(p => p.Entry.Id));
                    var pending = new Dictionary<int, DetourTarget>();
                    foreach (var entry in entries)
                    {
                        if (!ids.Add(entry.Id)) throw new InvalidOperationException("Duplicate registration ID: " + entry.Id);
                        try { CheckTarget(entry.Target, pending); }
                        catch (Exception ex) { throw new InvalidOperationException($"{entry.Id} at 0x{entry.Target.Rva:X}: {ex.Message}", ex); }
                    }
                    if (pending.Count != 0) Install(pending.Values.ToArray());
                    members.AddRange(additions);
                    SetEnabled(candidate, true);
                    group = candidate;
                    reason = string.Empty;
                    return true;
                }
                catch (Exception ex)
                {
                    reason = ex.Message;
                    return Refuse(owner, id, entries, reason);
                }
                finally { registering = false; }
            }
        }

        internal int RecordRefusal(string owner, string id, DetourRegistration[] entries, string reason)
        {
            lock (Sync) return History.Record(owner, id, entries, reason, sites);
        }

        private bool Refuse(string owner, string id, DetourRegistration[] entries, string reason)
        {
            int number = RecordRefusal(owner, id, entries, reason);
            if (number <= 256) Error($"{owner}/{id}: {reason}");
            return false;
        }

        private void CheckTarget(DetourTarget target, Dictionary<int, DetourTarget> pending)
        {
            int rva = target.Rva, size = target.Bytes.Length;
            if (!string.Equals(target.ImageSha256, hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Image hash mismatch.");
            pe.Value.RequireExecutableRange(rva, size, "Shared detour");
            if (!image.Span.Slice(rva, size).SequenceEqual(target.Bytes))
                throw new InvalidOperationException("Original image mismatch.");
            if (sites.TryGetValue(rva, out var existing))
            {
                Compatible(existing.Target, target);
                if (!existing.Ready) throw new InvalidOperationException("Publication failed. Restart required.");
                existing.Validate(true);
                return;
            }
            if (pending.TryGetValue(rva, out var prior)) { Compatible(prior, target); return; }
            bool Overlaps(int start, int length) => start < rva + size && rva < (long)start + length;
            foreach (var reserved in builtIns.Value)
                foreach (var span in reserved.Value)
                    if (span.Mode != NativeSiteMode.CallOnly && Overlaps(span.Rva, span.Length))
                        throw new InvalidOperationException("Reserved for " + reserved.Key);
            if (sites.Values.Any(s => Overlaps(s.Target.Rva, s.Target.Bytes.Length)) ||
                pending.Values.Any(t => Overlaps(t.Rva, t.Bytes.Length)))
                throw new InvalidOperationException("Overlapping shared entries.");
            NativeForeignPatchGuard.RequireUnpatched(image.BaseAddress + (uint)rva, size, "entry", "Shared detours");
            NativeIndirectEntry.VerifyBytes(Module + rva, target.Bytes);
            pending.Add(rva, target);
        }

        private static void Compatible(DetourTarget first, DetourTarget next)
        {
            if (first.Signature != next.Signature || !first.Bytes.SequenceEqual(next.Bytes))
                throw new InvalidOperationException("Incompatible signature or displacement.");
        }

        private void Install(DetourTarget[] targets)
        {
            const string owner = "APIShared.SharedDetours";
            string name = "Entries." + targets[0].Rva.ToString("X");
            var spans = targets.Select(t => new NativeSiteSpan(t.Rva, t.Bytes.Length, NativeSiteMode.Exclusive)).ToArray();
            var state = new NativeHookPublicationState();
            var prepared = targets.Select((t, i) => new DetourSite(this, t, sites.Count + i, state)).ToArray();
            HookTransaction transaction = null;
            var claim = registry.RegisterSites(owner, name, spans);
            if (claim.Status != NativeSiteRegistrationStatus.Accepted) throw new InvalidOperationException(claim.Reason);
            try
            {
                var backend = new NativeDetourBackend(new NativeDetourOptions
                    { AllowedSchemes = DetourScheme.Indirect, FollowJumps = false });
                transaction = new HookTransaction(image, factory(), new HookTransactionOptions {
                    FailureMode = TransactionFailureMode.RollbackAndThrow, OwnsHooks = true,
                    InstallOnCommit = false, Backend = NativeStartupPatchWindow.Backend(backend) });
                foreach (var site in prepared) site.Prepare(transaction);
                var result = transaction.Commit();
                if (!result.IsCompleteSuccess || result.Installed.Count != prepared.Length)
                    throw new InvalidOperationException("Incomplete preparation.");
                foreach (var site in prepared) site.Validate(false);
                // Reserve slots before publication. Failed published slots remain permanently dormant.
                foreach (var site in prepared) sites.Add(site.Target.Rva, site);
                NativeHookPublication.Enable(transaction, result, state, prepared, () =>
                {
                    foreach (var site in prepared) site.Validate(true);
                });
            }
            catch
            {
                state.RollbackUnpublished(transaction, () =>
                {
                    foreach (var site in prepared) sites.Remove(site.Target.Rva);
                    registry.UnregisterSites(owner, name);
                });
                throw;
            }
        }

        // A single volatile publication covers every entry. No registry lock on the native path.
        internal void SetEnabled(DetourGroup group, bool enabled)
        {
            lock (Sync)
            {
                if (group.Active == enabled) return;
                var next = new Participant[sites.Count][];
                foreach (var site in sites.Values)
                {
                    var items = members.Where(p => p.Entry.Target.Rva == site.Target.Rva &&
                        (p.Group == group ? enabled : p.Group.Active)).ToArray();
                    Array.Sort(items, (a, b) => RegistrationKey.Compare(a.Key, b.Key));
                    next[site.Slot] = items;
                }
                group.Active = enabled;
                Active = next;
            }
        }

        private DetourStatus Status(Participant p, string reason) => new DetourStatus(p,
            sites.TryGetValue(p.Entry.Target.Rva, out var site) && site.Ready, reason);

        internal DetourDiagnostics Diagnostics()
        {
            lock (Sync)
                return History.Combine(members.Select(p => Status(p, string.Empty)).ToArray(),
                    sites.Values.Count(site => site.Ready));
        }

        internal void Report()
        {
            var report = Diagnostics();
            if (report.Entries.Count == 0 && report.RefusedGroups == 0) return;
            NativeApiLog.Info(log, $"Shared detours: {report.ActiveGroups} active groups, {report.SharedEntries} shared entries, " +
                $"{report.RefusedGroups} refused groups, {report.InstalledEntries} installed entries, {report.Owners} mods, " +
                $"{report.Registrations} registrations, {report.Callbacks} callbacks, {report.InactiveGroups} inactive groups.");
            if (Internal.DebugLogHelper.DiagnosticsEnabled)
                foreach (var row in report.Entries) NativeApiLog.Info(log, row.ToString());
        }
    }

    // Records even calls before Bind, without retaining mod delegates. No hub lock is taken here.
    internal sealed class RefusalLog
    {
        private readonly List<DetourStatus> refused = new List<DetourStatus>();
        private int failures;

        internal int Record(string owner, string group, DetourRegistration[] entries, string reason,
            Dictionary<int, DetourSite> sites = null)
        {
            lock (refused)
            {
                if (entries == null || entries.Length == 0)
                {
                    if (refused.Count < 256) refused.Add(new DetourStatus(owner, group, null, false, reason));
                }
                else foreach (var entry in entries)
                {
                    if (refused.Count >= 256) break;
                    bool installed = entry != null && sites != null &&
                        sites.TryGetValue(entry.Target.Rva, out var site) && site.Ready;
                    refused.Add(new DetourStatus(owner, group, entry, installed, reason));
                }
                return ++failures;
            }
        }

        internal DetourDiagnostics Combine(DetourStatus[] accepted, int installed)
        {
            lock (refused) return new DetourDiagnostics(accepted, refused, failures, installed);
        }
    }

    /// <summary>Counts at observation time. Refused requests never count as registrations.</summary>
    public sealed class DetourDiagnostics
    {
        /// <summary>Validated physical sites, including dormant sites.</summary>
        public int InstalledEntries { get; }
        /// <summary>Sites with at least two distinct active owner GUIDs.</summary>
        public int SharedEntries { get; }
        /// <summary>Distinct owners including inactive registrations.</summary>
        public int Owners { get; }
        /// <summary>Accepted participants, one per owner and registration ID.</summary>
        public int Registrations { get; }
        /// <summary>Registered Pre, Post and cleanup delegates, including inactive groups.</summary>
        public int Callbacks { get; }
        /// <summary>Enabled groups.</summary>
        public int ActiveGroups { get; }
        /// <summary>Disabled groups.</summary>
        public int InactiveGroups { get; }
        /// <summary>Rejected attempts including invalid and late requests, even beyond the detail limit.</summary>
        public int RefusedGroups { get; }
        /// <summary>Accepted participants plus the first 256 refusal rows, sorted by site and callback order.</summary>
        public IReadOnlyList<DetourStatus> Entries { get; }

        internal DetourDiagnostics(DetourStatus[] accepted, List<DetourStatus> refused, int failures, int installed)
        {
            Entries = Array.AsReadOnly(accepted.Concat(refused).OrderBy(x => x.Rva).ThenBy(x => x.Order)
                .ThenBy(x => x.Owner, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray());
            InstalledEntries = installed;
            Registrations = accepted.Length;
            Callbacks = accepted.Sum(x => x.Callbacks);
            Owners = accepted.Select(x => x.Owner).Distinct().Count();
            var groups = accepted.GroupBy(x => (x.Owner, x.Group)).ToArray();
            ActiveGroups = groups.Count(g => g.First().Enabled);
            InactiveGroups = groups.Length - ActiveGroups;
            SharedEntries = accepted.Where(x => x.Enabled).GroupBy(x => x.Rva)
                .Count(g => g.Select(x => x.Owner).Distinct().Skip(1).Any());
            RefusedGroups = failures;
        }
    }
}
