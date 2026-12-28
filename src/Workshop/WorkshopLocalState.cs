using RuntimeFile = global::APIShared.Internal.RuntimeFile;
using RuntimeDirectory = global::APIShared.Internal.RuntimeDirectory;
using RuntimeFileInfo = global::APIShared.Internal.RuntimeFileInfo;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using APIShared.Internal;

namespace APIShared.Workshop
{
    internal enum WorkshopLocalStatus { Missing, Modified, Verified }

    internal sealed class WorkshopLocalState
    {
        internal WorkshopLocalStatus Status { get; }
        internal string Difference { get; }

        private WorkshopLocalState(WorkshopLocalStatus status, string difference = null)
        {
            Status = status;
            Difference = difference;
        }

        internal static WorkshopLocalState Inspect(string game, WorkshopCatalogItem item)
        {
            if (item.Receipt == null) {
                bool present = item.Package != null && item.Package.Files.Any(file => RuntimeFile.Exists(WorkshopPaths.Inside(game, file.Path)));
                return new WorkshopLocalState(present ? WorkshopLocalStatus.Modified : WorkshopLocalStatus.Missing);
            }
            return InspectReceipt(game, item.Receipt);
        }

        internal static WorkshopLocalState InspectReceipt(string game, WorkshopReceipt receipt)
        {
            string difference = null;
            bool found = false;
            foreach (var file in receipt.Files) {
                string path = WorkshopPaths.Inside(game, file.Path);
                bool exists = RuntimeFile.Exists(path);
                found |= exists;
                if (difference == null) {
                    if (!exists) difference = "missing " + file.Path;
                    else if (new RuntimeFileInfo(path).Length != file.Size || WorkshopInventory.Hash(path) != file.Sha256)
                        difference = "changed " + file.Path;
                }
                if (difference != null && found) break;
            }
            if (!found) return new WorkshopLocalState(WorkshopLocalStatus.Missing, difference);
            return new WorkshopLocalState(difference == null ? WorkshopLocalStatus.Verified : WorkshopLocalStatus.Modified, difference);
        }

        internal static Version ReadInstalledPackageVersion(string game, WorkshopPackage package)
        {
            Dictionary<string, object> host = null;
            // Only declared root manifests can identify the package. Nested child versions
            // identify their own mods and may follow a completely different version sequence.
            foreach (string root in package.Roots) {
                string path = WorkshopPaths.Inside(game, root + "/info.json");
                Dictionary<string, object> info;
                try { info = WorkshopPackageCodec.Object(DependencyFreeJson.Parse(RuntimeFile.ReadAllText(path))); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException) { continue; }
                if (!info.TryGetValue("GUID", out object guid) ||
                    !string.Equals(guid as string, package.PackageId, StringComparison.OrdinalIgnoreCase)) continue;
                if (host != null) return null;
                host = info;
            }
            if (host == null) return null;
            try { return WorkshopPackageCodec.Version(WorkshopPackageCodec.Text(host, "Version")); }
            catch (InvalidDataException) { return null; }
        }

        internal static string StartupVersionBlock(WorkshopPackage package, WorkshopReceipt receipt, Version localVersion)
        {
            var available = WorkshopPackageCodec.Version(package.Version);
            var recorded = receipt == null ? null : WorkshopPackageCodec.Version(receipt.Version);
            if ((localVersion == null || available >= localVersion) && (recorded == null || available >= recorded))
                return null;
            return "Skipping older Workshop package at startup: " + package.PackageId +
                "; local=" + (localVersion?.ToString() ?? "unknown") +
                "; receipt=" + (receipt?.Version ?? "none") + "; available=" + package.Version + ".";
        }

        // Startup offers (the dialog remains the consent). An unsubscribed receipted installation
        // is removed. A subscribed receipted package is offered when a newer release exists, and
        // also when its delivered files are missing or changed: a clean installation from Steam
        // repairs it, for example after an interrupted installation of the former updater.
        // repair: the former external updater was interrupted while installing this item
        // (WorkshopStartup.InspectFormerUpdaterState); a clean installation is offered regardless
        // of disabled offers and of a missing receipt until the files match the package.
        // No automatic offer replaces a newer package on disk or in a receipt.
        internal static WorkshopAction? StartupAction(WorkshopCatalogItem item, WorkshopLocalStatus status,
            bool offersEnabled, bool repair = false, Version localVersion = null, Action<string> log = null)
        {
            // Taken over by an external mod manager: APIShared changes nothing for this item.
            if (item.ManagedBy != null) return null;
            // The catalog describes an unsubscribed installation by its receipt version only;
            // it attaches the receipt object to subscribed items alone.
            if (!item.IsSubscribed && item.InstalledVersion != null) return WorkshopAction.Remove;
            bool needsRepair = repair && item.IsSubscribed && status != WorkshopLocalStatus.Verified;
            if ((!offersEnabled && !needsRepair) || !item.CanInstall || item.Package == null) return null;
            string versionBlock = StartupVersionBlock(item.Package, item.Receipt, localVersion);
            if (versionBlock != null) {
                log?.Invoke(versionBlock);
                return null;
            }
            if (needsRepair) return ManualAction(item);
            // Subscribed, but not installed by APIShared yet: offer the first installation (it also
            // adopts files that already match). Folders owned by other mods block it in planning.
            if (item.Receipt == null) return item.IsSubscribed ? WorkshopAction.Install : (WorkshopAction?)null;
            if (status != WorkshopLocalStatus.Verified) return ManualAction(item);
            return WorkshopPackageCodec.Version(item.Package.Version) > WorkshopPackageCodec.Version(item.Receipt.Version) ? WorkshopAction.Update : (WorkshopAction?)null;
        }
        internal static WorkshopAction ManualAction(WorkshopCatalogItem item)
        {
            if (item.Receipt == null) return WorkshopAction.Install;
            int order = WorkshopPackageCodec.Version(item.Package.Version).CompareTo(WorkshopPackageCodec.Version(item.Receipt.Version));
            return order < 0 ? WorkshopAction.Downgrade : order > 0 ? WorkshopAction.Update : WorkshopAction.Reinstall;
        }

        // Comma-separated Workshop IDs in the APIShared configuration. Unparseable entries
        // and zero are ignored, so a hand-edited value can never select an item by accident.
        internal static HashSet<ulong> ParseIds(string value) => new HashSet<ulong>((value ?? string.Empty).Split(',')
            .Select(text => ulong.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong id) ? id : 0)
            .Where(id => id != 0));
        internal static string FormatIds(IEnumerable<ulong> ids) =>
            string.Join(",", ids.Distinct().OrderBy(id => id).Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        // Former transaction format: journal.log gains "applying" when files start to change and
        // "committed" or "restored" when finished; operations.tsv rows "receipt-write|receipt-delete
        // <tab> _APIShared/Workshop/Receipts/<id>.json ..." name the items. Null means the
        // old transaction could not be classified. Keep its backups.
        internal static IReadOnlyList<ulong> ReadFormerTransaction(string transaction)
        {
            try {
                string journal = Path.Combine(transaction, "journal.log"), operations = Path.Combine(transaction, "operations.tsv");
                if (!RuntimeFile.Exists(journal)) return null;
                var steps = RuntimeFile.ReadAllLines(journal);
                if (steps.Contains("committed") || steps.Contains("restored")) return Array.Empty<ulong>();
                if (!steps.Contains("applying")) return steps.Contains("prepared") ? Array.Empty<ulong>() : null;
                var ids = RuntimeFile.ReadAllLines(operations).Select(line => line.Split('\t'))
                    .Where(row => row.Length > 1 && row[0].StartsWith("receipt-", StringComparison.Ordinal))
                    .Select(row => ulong.TryParse(Path.GetFileNameWithoutExtension(row[1]), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong id) ? id : 0)
                    .ToArray();
                return ids.Length == 0 || ids.Contains(0ul) ? null : ids;
            } catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal static string RepairPath(string game) => Path.Combine(new Install.InstallPaths(game).Work, "repair.txt");

        internal static HashSet<ulong> ReadRepairs(string game)
        {
            string path = RepairPath(game);
            return RuntimeFile.Exists(path) ? ParseIds(RuntimeFile.ReadAllText(path)) : new HashSet<ulong>();
        }

        internal static void WriteRepairs(string game, HashSet<ulong> ids)
        {
            string path = RepairPath(game);
            if (ids.Count == 0) { Install.InstallTree.DeleteFileIfExists(path); return; }
            RuntimeDirectory.CreateDirectory(RuntimeFile.Parent(path));
            string temporary = path + ".tmp";
            Install.InstallTree.WriteDurable(temporary, FormatIds(ids) + "\r\n");
            if (RuntimeFile.Exists(path)) RuntimeFile.Replace(temporary, path, null);
            else RuntimeFile.Move(temporary, path);
        }

        internal static IReadOnlyList<string> ReceiptRoots(WorkshopReceipt receipt) =>
            receipt.Files.Select(file => string.Join("/", file.Path.Split('/').Take(3)))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
