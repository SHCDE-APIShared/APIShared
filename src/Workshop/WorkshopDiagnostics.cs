using RuntimeFile = global::APIShared.Internal.RuntimeFile;
using RuntimeDirectory = global::APIShared.Internal.RuntimeDirectory;
using RuntimeFileInfo = global::APIShared.Internal.RuntimeFileInfo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace APIShared.Workshop
{
    // Diagnostic metadata never changes the public exception type or update policy.
    internal enum WorkshopDiagnosticLevel { Info, Warning, Error }
    internal sealed class WorkshopOwnershipConflict
    {
        internal string Guid, Kind, Path, AllowedRoots;
        internal string Message => "An installed " + Kind + " outside this payload already owns GUID: " + Guid;
        public override string ToString() => "guid=" + Guid + "; kind=" + Kind + "; existingPath=" + Path + "; allowedRoots=" + AllowedRoots;
    }
    internal static class WorkshopDiagnostics
    {
        // SHCDE-SE 2.15.2 rebuilds staging before checking its consecutive attempt counter.
        // Never reset the counter or deploy a second installer over pending changes.
        internal static string StagingReason(string seRoot)
        {
            const string ordinary = "Script Extender staging directory exists";
            string staging = WorkshopPaths.Inside(seRoot, ".staging");
            if (!RuntimeDirectory.Exists(staging)) return null;
            try {
                string counter = Path.Combine(seRoot, ".deploy_attempts");
                if (!RuntimeFile.Exists(counter) || (RuntimeFile.GetAttributes(counter) & FileAttributes.ReparsePoint) != 0 ||
                    new RuntimeFileInfo(counter).Length > 64 || !int.TryParse(RuntimeFile.ReadAllText(counter).Trim(), out int attempts) ||
                    attempts < 3 || !RuntimeDirectory.EnumerateFileSystemEntries(staging).Any()) return ordinary;
                return "SE_DEPLOYMENT_PENDING: Script Extender has staged changes after " + attempts +
                    " deployment attempts. APIShared updates are paused. Check LogOutput.log for the Script Extender deployment error. " +
                    "Close the game, back up your settings and resolve the installation problem before retrying. " +
                    "If Script Extender reports that it stopped retrying, follow its _SE/.deploy_attempts instructions.";
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                return ordinary + " (could not inspect deployment state: " + ex.Message + ")";
            }
        }

        private const string BlockKey = "APIShared.Workshop.Blocked";
        private const string ConflictKey = "APIShared.Workshop.Conflicts";
        internal static void MarkBlocked(Exception exception) => exception.Data[BlockKey] = true;
        internal static InvalidOperationException Blocked(string message)
        {
            var exception = new InvalidOperationException(message);
            MarkBlocked(exception);
            return exception;
        }
        internal static WorkshopDiagnosticLevel Level(Exception exception) => exception.Data.Contains(BlockKey) ? WorkshopDiagnosticLevel.Warning : WorkshopDiagnosticLevel.Error;
        // Startup shows a modal notice only for error-level failures. Blocked conditions
        // (pending downloads, Extender staging, active mission, external management)
        // are routine, logged as warnings and retried on the next start.
        internal static bool UserVisible(Exception exception) => Level(exception) == WorkshopDiagnosticLevel.Error;
        internal static void Failure(Action<WorkshopDiagnosticLevel, string> write, string context, Exception exception)
        {
            if (OwnershipConflicts(exception) is IReadOnlyList<WorkshopOwnershipConflict> conflicts) {
                ReportOwnership(write, context, conflicts);
            } else write(Level(exception), context + "; " + (Level(exception) == WorkshopDiagnosticLevel.Error ? exception.ToString() : exception.Message));
        }
        internal static IReadOnlyList<WorkshopOwnershipConflict> OwnershipConflicts(Exception exception) =>
            exception.Data[ConflictKey] as IReadOnlyList<WorkshopOwnershipConflict>;

        internal static void ReportOwnership(Action<WorkshopDiagnosticLevel, string> write, string context, IReadOnlyList<WorkshopOwnershipConflict> conflicts)
        {
            if (conflicts.Count == 0) return;
            write(WorkshopDiagnosticLevel.Warning, context +
                "; package mods are registered outside the package roots. Possible cause: standalone or manual test installation while subscribed.");
            foreach (var conflict in conflicts) write(WorkshopDiagnosticLevel.Warning, context + "; " + conflict);
        }

        internal static string InstallationContext(WorkshopCatalogItem item, string bootstrap, string phase) =>
            Context(item.WorkshopId, item.Title, item.InstalledVersion, item.Package?.Version, phase) +
            "; steamSource=" + (item.ContentRoot ?? "unavailable") + "; receiptVersion=" + (item.InstalledVersion ?? "none") +
            "; bootstrapReceiptVersion=" + bootstrap;
        internal static WorkshopOwnershipConflict Conflict(string game, IReadOnlyList<string> roots, string guid, string path, bool asset)
        {
            path = RuntimeFile.FullPath(path);
            if (asset) path = path.TrimEnd(Path.DirectorySeparatorChar);
            var allowed = roots.Select(root => WorkshopPaths.Inside(game, root)).ToArray();
            if (allowed.Any(root => asset && path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) return null;
            return new WorkshopOwnershipConflict { Guid = guid, Kind = asset ? "asset mod" : "plugin", Path = path, AllowedRoots = string.Join(" | ", allowed) };
        }
        internal static void RejectConflicts(IReadOnlyList<WorkshopOwnershipConflict> conflicts)
        {
            if (conflicts.Count == 0) return;
            var exception = Blocked(conflicts[0].Message);
            exception.Data[ConflictKey] = conflicts;
            throw exception;
        }
        internal static string Context(ulong id, string package, string installed, string available, string step) =>
            "Workshop step=" + step + "; item=" + id + "; package=" + (package ?? "unknown") + "; installed=" + (installed ?? "none") + "; available=" + (available ?? "unknown");

        internal static void ReportStartupCatalog(Action<WorkshopDiagnosticLevel, string> write,
            IReadOnlyList<WorkshopCatalogItem> catalog, out bool blocked, out int failures)
        {
            blocked = false;
            failures = 0;
            int unidentifiedSubscriptions = 0;
            foreach (var item in catalog) {
                if (item.IsSubscribed && item.Package == null && item.InstalledVersion == null &&
                    item.Receipt == null && item.DiagnosticError == null) {
                    unidentifiedSubscriptions++;
                    continue;
                }
                var diagnostic = Catalog(write, item);
                if (diagnostic == WorkshopDiagnosticLevel.Error) failures++;
                else if (diagnostic == WorkshopDiagnosticLevel.Warning) blocked = true;
            }
            if (unidentifiedSubscriptions > 0)
                write(WorkshopDiagnosticLevel.Info, "Workshop step=catalog; skipped " + unidentifiedSubscriptions +
                    " subscription(s) without a recognized mod package or installation record.");
        }

        internal static WorkshopDiagnosticLevel? Catalog(Action<WorkshopDiagnosticLevel, string> write, WorkshopCatalogItem item)
        {
            string context = Context(item.WorkshopId, item.Title, item.InstalledVersion, item.Package?.Version, "catalog");
            if (item.DiagnosticError != null) {
                Failure(write, context, item.DiagnosticError);
                return Level(item.DiagnosticError);
            }
            if (item.ManagedBy != null && item.Package != null) {
                // Deliberately taken over by an external mod manager: expected, not a blocker.
                write(WorkshopDiagnosticLevel.Info, context + "; managed by external mod manager " + item.ManagedBy + "; APIShared changes nothing.");
                return null;
            }
            if (item.IsSubscribed && (item.Package == null || !item.CanInstall)) {
                write(WorkshopDiagnosticLevel.Warning, context + "; reason=" + item.Status + "; source=" + item.ContentRoot +
                    "; subscribed=" + item.IsSubscribed + "; packagePresent=" + (item.Package != null) +
                    "; canInstall=" + item.CanInstall + "; action=skip-this-item; subscription alone does not confirm an installable mod package");
                return WorkshopDiagnosticLevel.Warning;
            }
            return null;
        }
        internal static string NoChangesResult(bool blocked, int failures) => failures > 0 ? "failed" : blocked ? "blocked" : "current";
        internal static void Outcome(Action<WorkshopDiagnosticLevel, string> write, string result, bool blocked, int failures) =>
            write(failures > 0 ? WorkshopDiagnosticLevel.Error : blocked && result != "externally-managed" ? WorkshopDiagnosticLevel.Warning : WorkshopDiagnosticLevel.Info,
                "Workshop startup result=" + result + "; blocked=" + blocked + "; technicalErrors=" + failures + ".");
    }
}
