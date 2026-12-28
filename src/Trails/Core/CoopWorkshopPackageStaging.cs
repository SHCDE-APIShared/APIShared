using RuntimeFile = global::APIShared.Internal.RuntimeFile;
using RuntimeDirectory = global::APIShared.Internal.RuntimeDirectory;
using System;
using System.Collections.Generic;
using System.IO;

namespace ExtendedData.Core
{
    internal static class CoopWorkshopPackageStaging
    {
        public static CoopTrailPackage Stage(
            CoopTrailPackage sourcePackage,
            string destination,
            string metadataFileName,
            bool includeModSettings,
            out int copiedModSettings)
        {
            if (sourcePackage == null)
                throw new ArgumentNullException(nameof(sourcePackage));
            CoopTrailPackageManifestJson.Validate(sourcePackage.Manifest);

            string source = RuntimeFile.FullPath(sourcePackage.RootPath);
            string target = RuntimeFile.FullPath(destination ?? throw new ArgumentNullException(nameof(destination)));
            EnsureSeparateRoots(source, target);
            EnsureSafeDirectory(source, "Coop package source");
            RuntimeDirectory.CreateDirectory(target);
            EnsureSafeDirectory(target, "Workshop staging destination");
            if (RuntimeDirectory.EnumerateFileSystemEntries(target).GetEnumerator().MoveNext())
                throw new InvalidDataException("Workshop staging destination is not empty.");

            copiedModSettings = 0;
            CopyDirectory(
                source,
                target,
                source,
                metadataFileName,
                includeModSettings,
                ref copiedModSettings);

            var fingerprintFiles = new List<string>();
            var loader = new MissionLoader();
            string missionsRoot = Path.Combine(target, "CoopMissions");
            for (int ordinal = 1; ordinal <= sourcePackage.Manifest.MissionCount; ordinal++)
            {
                string jsonPath = Path.Combine(missionsRoot, ordinal.ToString("00") + ".coopmission.json");
                LoadedMission loaded = loader.Load(jsonPath, ((ordinal - 1) / 10) + 1, ((ordinal - 1) % 10) + 1);
                fingerprintFiles.Add(loaded.JsonPath);
                fingerprintFiles.AddRange(loaded.BundledFiles);
                if (loaded.ModSettingsPath != null)
                    fingerprintFiles.Add(loaded.ModSettingsPath);
                if (loaded.LordRequirementsPath != null)
                    fingerprintFiles.Add(loaded.LordRequirementsPath);
            }

            var manifest = new CoopTrailPackageManifest
            {
                SchemaVersion = CoopTrailPackageManifestJson.CurrentSchemaVersion,
                PackageId = sourcePackage.Manifest.PackageId,
                DisplayName = sourcePackage.Manifest.DisplayName,
                MissionCount = sourcePackage.Manifest.MissionCount,
                ContentFingerprint = CoopTrailPackageFingerprint.Compute(target, fingerprintFiles),
            };
            CoopTrailPackageManifestJson.WriteAtomic(Path.Combine(target, "cooptrail.json"), manifest);
            return CoopTrailPackageCatalog.Load(target);
        }

        private static void CopyDirectory(
            string source,
            string destination,
            string sourceRoot,
            string metadataFileName,
            bool includeModSettings,
            ref int copiedModSettings)
        {
            bool atRoot = string.Equals(source, sourceRoot, StringComparison.OrdinalIgnoreCase);
            bool nestedMaker = atRoot && RuntimeDirectory.Exists(Path.Combine(source, CoopTrailPackagePublication.TrailMakerSourceDirectory));
            foreach (string file in RuntimeDirectory.GetFiles(source))
            {
                EnsureNotReparsePoint(file, "Coop package file");
                if (nestedMaker && string.Equals(Path.GetFileName(file), TrailAuthoringSetup.MediaExportMarker, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (atRoot && string.Equals(Path.GetFileName(file), metadataFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (file.EndsWith(".modjson", StringComparison.OrdinalIgnoreCase))
                    continue;
                bool modSettings = file.EndsWith(
                    MissionLoader.ModSettingsFileSuffix,
                    StringComparison.OrdinalIgnoreCase);
                if (modSettings && !includeModSettings)
                    continue;
                RuntimeFile.Copy(file, Path.Combine(destination, Path.GetFileName(file)), false);
                if (modSettings)
                    copiedModSettings++;
            }

            foreach (string directory in RuntimeDirectory.GetDirectories(source))
            {
                if (atRoot && APIShared.Internal.WorkshopUploadStaging.IsTemporaryExportDirectory(directory)) continue;
                // Current packages keep shared media under CoopMissions. Root media
                // belongs to a previous normal export or a legacy root-level Maker.
                if (nestedMaker && string.Equals(Path.GetFileName(directory), TrailLordMediaStore.DirectoryName, StringComparison.OrdinalIgnoreCase))
                    continue;
                EnsureSafeDirectory(directory, "Coop package directory");
                string childDestination = Path.Combine(destination, Path.GetFileName(directory));
                RuntimeDirectory.CreateDirectory(childDestination);
                CopyDirectory(
                    directory,
                    childDestination,
                    sourceRoot,
                    metadataFileName,
                    includeModSettings,
                    ref copiedModSettings);
            }
        }

        private static void EnsureSeparateRoots(string source, string destination)
        {
            string sourcePrefix = source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string destinationPrefix = destination.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase) ||
                source.StartsWith(destinationPrefix, StringComparison.OrdinalIgnoreCase) ||
                destination.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Coop package source and Workshop staging destination must be separate.");
            }
        }

        private static void EnsureSafeDirectory(string path, string label)
        {
            if (!RuntimeDirectory.Exists(path))
                throw new DirectoryNotFoundException(label + " was not found: " + path);
            EnsureNotReparsePoint(path, label);
        }

        private static void EnsureNotReparsePoint(string path, string label)
        {
            if ((RuntimeFile.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(label + " must not be a reparse point: " + path);
        }
    }
}
