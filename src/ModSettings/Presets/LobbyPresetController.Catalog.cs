using RuntimeFile = global::APIShared.Internal.RuntimeFile;
using RuntimeDirectory = global::APIShared.Internal.RuntimeDirectory;
using APIShared.Internal;
using BepInEx.Logging;
using MessagePack;
using SHCDESE.API;
using SHCDESE.API.Components.ModManager;
using SHCDESE.API.Components.Network;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace APIShared.ModSettings
{
    /// <summary>Personal preset discovery, publication, deletion and migration; stable identities and format validation.</summary>
    internal sealed partial class LobbyPresetController
    {
        private readonly List<PublishedModSettingsPreset> personalPresetCopies = new List<PublishedModSettingsPreset>();

        private void ValidateCatalogPreset(PublishedModSettingsPreset preset)
        {
            // Keep shadowed and locally duplicated copies for an explicit delete action.
            if (preset.SourceKind == ModSettingsPresetSourceKind.Personal) personalPresetCopies.Add(preset);
            ValidatePublishedPreset(preset);
        }

        public void RefreshCatalog()
        {
            personalPresetCopies.Clear();
            if (persistedProperties.Length == 0)
            {
                publishedPresets.Clear();
                return;
            }

            EnsurePersonalDirectory();
            var refreshed = new List<PublishedModSettingsPreset>();
            foreach (PublishedModSettingsPreset preset in ModSettingsPresetCatalog.Discover(
                targetGuid,
                targetVersion,
                pluginDirectory,
                personalPresetDirectory,
                log, legacyPersonalPresetDirectory, ValidateCatalogPreset))
            {
                try
                {
                    ValidatePublishedPreset(preset);
                    refreshed.Add(preset);
                }
                catch (Exception exception)
                {
                    NativeApiLog.Error(log, $"Published preset [{preset.SourcePath}] is incompatible with [{modName}]: {exception.Message}");
                }
            }
            publishedPresets.Clear();
            publishedPresets.AddRange(refreshed);
            activePublishedPreset = publishedPresets.FirstOrDefault(item =>
                string.Equals(item.StableId, basedOnStableId, StringComparison.OrdinalIgnoreCase));
            if (activePublishedPreset != null)
            {
                basedOnName = activePublishedPreset.Name;
                basedOnSource = DescribeSource(activePublishedPreset);
            }
            bool clearedMissingSource = active && basedOnStableId.Length != 0 && activePublishedPreset == null;
            if (clearedMissingSource)
            {
                LogRoutine($"[{modName}] Preset source [{SanitizeLogValue(basedOnStableId)}] is unavailable; retained the materialized working settings.");
                basedOnStableId = string.Empty;
                basedOnName = string.Empty;
                basedOnSource = string.Empty;
                presetDirty = false;
            }
            if (clearedMissingSource && active)
                WriteCombinedPayload();
        }

        public string CreateUniquePersonalPresetId(string name)
        {
            string baseId = CreatePersonalPresetId(name);
            string candidate = baseId;
            int suffix = 2;
            var occupied = new HashSet<string>(
                publishedPresets.Where(item => item.SourceKind == ModSettingsPresetSourceKind.Personal)
                    .Select(item => item.Id),
                StringComparer.OrdinalIgnoreCase);
            while (occupied.Contains(candidate) || PersonalDataIO.Exists(Path.Combine(personalPresetDirectory, "preset_" + candidate + ".json")))
                candidate = baseId + "-" + suffix++;
            return candidate;
        }

        private static string CreatePersonalPresetId(string name)
        {
            string trimmed = (name ?? string.Empty).Trim();
            if (trimmed.Length == 0)
                throw new InvalidDataException("A preset name is required.");
            var result = new System.Text.StringBuilder(trimmed.Length);
            bool separator = false;
            foreach (char character in trimmed.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(character) || character == '-' || character == '_')
                {
                    result.Append(character);
                    separator = false;
                }
                else if (!separator)
                {
                    result.Append('-');
                    separator = true;
                }
            }
            string id = result.ToString().Trim('-');
            if (id.Length == 0)
                throw new InvalidDataException("The preset name does not contain a usable id.");
            return id.Length <= 128 ? id : id.Substring(0, 128).TrimEnd('-');
        }

        private bool MigrateStagedExports()
        {
            string staged = Path.Combine(
                pluginDirectory,
                LobbyModSettingsStorage.STORAGE_FOLDER_NAME,
                "PresetExports",
                "Override",
                targetGuid);
            if (!PersonalDataIO.Exists(staged, directory: true))
                return true;
            EnsurePersonalDirectory();
            bool succeeded = true;
            foreach (string source in RuntimeDirectory.GetFiles(staged, "preset_*.json", SearchOption.TopDirectoryOnly))
            {
                string destination = Path.Combine(personalPresetDirectory, Path.GetFileName(source));
                if (PersonalDataIO.Exists(destination))
                    continue;
                try
                {
                    PublishPresetJson(destination, PersonalDataIO.ReadAllText(source), overwrite: false);
                    LogRoutine($"[{modName}] Imported staged personal preset [{source}] to [{destination}].");
                }
                catch (Exception exception)
                {
                    succeeded = false;
                    NativeApiLog.Error(
                        log,
                        $"[{modName}] Could not import staged personal preset [{source}]: {exception.Message}");
                }
            }
            return succeeded;
        }

        private void SaveLegacySnapshotAsPersonalPreset(
            string id,
            string name,
            Dictionary<string, byte[]> snapshot)
        {
            EnsurePersonalDirectory();
            string path = Path.Combine(personalPresetDirectory, "preset_" + id + ".json");
            var settings = new Dictionary<string, PublishedPresetSetting>(StringComparer.Ordinal);
            foreach (PresetPropertyAccessor property in persistedProperties)
            {
                if (snapshot == null || !snapshot.TryGetValue(property.Name, out byte[] bytes) || bytes == null)
                    continue;
                object value = MessagePackSerializer.Deserialize(property.PropertyType, bytes);
                settings[property.Name] = new PublishedPresetSetting
                {
                    Mode = PublishedPresetValueMode.Fixed,
                    Value = ModSettingsPresetJson.ToJsonValue(property.PropertyType, value),
                };
            }
            string json = ModSettingsPresetJson.Serialize(
                targetGuid,
                id,
                name,
                "Migrated from the previous local Preset 1/2 storage.",
                string.Empty,
                string.Empty,
                settings);
            if (PersonalDataIO.Exists(path))
            {
                string existing = PersonalDataIO.ReadAllText(path);
                if (string.Equals(existing, json, StringComparison.Ordinal))
                    return;
                throw new InvalidDataException(
                    $"The migration target [{path}] already exists with different contents.");
            }
            PublishPresetJson(path, json, overwrite: false);
        }

        private PresetPropertyAccessor[] descriptorOrder;
        public IReadOnlyList<PresetSettingDescriptor> GetSettingDescriptors()
        {
            if (descriptorOrder == null)
                descriptorOrder = persistedProperties.OrderBy(p => IsHostProperty(p) ? PresetSettingScope.Host :
                    p.GetCustomAttribute<SyncPerPlayerAttribute>() != null ? PresetSettingScope.Player : PresetSettingScope.Local)
                    .ThenBy(p => p.Name, StringComparer.Ordinal).ToArray();
            // Return fresh descriptors; capabilities remain live and callers cannot mutate the cache.
            return
            descriptorOrder.Select(property => new PresetSettingDescriptor
            {
                PropertyName = property.Name,
                PropertyType = property.PropertyType,
                Group = property.Group,
                DisplayName = property.DisplayName,
                RequiresRestart = property.RequiresRestart,
                MissionIndependent = property.MissionIndependent,
                Scope = IsHostProperty(property)
                    ? PresetSettingScope.Host
                    : property.GetCustomAttribute<SyncPerPlayerAttribute>() != null
                        ? PresetSettingScope.Player
                        : PresetSettingScope.Local,
            }).ToArray();
        }

        public string SavePersonalPreset(
            string id,
            string name,
            string description,
            IEnumerable<PresetSaveSelection> selections,
            bool overwrite)
        {
            // An explicit save also stores the working settings that are still pending.
            FlushPersonalStorage();
            PresetSaveSelection[] selectedSettings = (selections ?? Enumerable.Empty<PresetSaveSelection>()).ToArray();
            if (selectedSettings.Length == 0)
                throw new InvalidDataException("At least one setting must be selected for saving.");
            IGrouping<string, PresetSaveSelection> duplicate = selectedSettings
                .GroupBy(item => item?.PropertyName ?? string.Empty, StringComparer.Ordinal)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate != null)
                throw new InvalidDataException($"Setting [{duplicate.Key}] was selected more than once.");

            var exported = new Dictionary<string, PublishedPresetSetting>(StringComparer.Ordinal);
            foreach (PresetSaveSelection selection in selectedSettings)
            {
                if (selection == null || !persistedPropertiesByName.TryGetValue(selection.PropertyName, out PresetPropertyAccessor property))
                    throw new InvalidDataException($"Unknown persistent setting [{selection?.PropertyName}].");
                object value = null;
                if (selection.Mode == PublishedPresetValueMode.Fixed)
                {
                    object currentValue = property.GetValue(owner.SettingsTarget);
                    if (IsHostProperty(property) && !owner.IsLocalHost)
                    {
                        Dictionary<string, byte[]> ownedPreset = preset1 ?? defaults;
                        if (!ownedPreset.TryGetValue(property.Name, out byte[] ownedBytes) || ownedBytes == null)
                            throw new InvalidDataException($"Locally owned value for [{property.Name}] is unavailable.");
                        currentValue = MessagePackSerializer.Deserialize(property.PropertyType, ownedBytes);
                    }
                    value = ModSettingsPresetJson.ToJsonValue(property.PropertyType, currentValue);
                }
                exported.Add(property.Name, new PublishedPresetSetting { Mode = selection.Mode, Value = value });
            }

            string json = ModSettingsPresetJson.Serialize(targetGuid, id, name, description, string.Empty, string.Empty, exported);
            string safeId = string.Concat(id.Split(Path.GetInvalidFileNameChars()));
            if (string.IsNullOrWhiteSpace(safeId))
                throw new InvalidDataException("Preset id has no safe filename characters.");
            string path = Path.Combine(
                personalPresetDirectory,
                "preset_" + safeId + ".json");
            if (!overwrite && publishedPresets.Any(item => item.SourceKind == ModSettingsPresetSourceKind.Personal &&
                string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)))
                throw new PresetSaveFileExistsException(path);
            PublishPresetJson(path, json, overwrite);
            RefreshCatalog();
            LogRoutine(
                $"[{modName}] {(overwrite ? "Overwrote" : "Saved")} personal preset [{id}] at [{path}].");
            return path;
        }

        public string ImportPresetJson(string json)
        {
            PublishedModSettingsPreset imported = ModSettingsPresetJson.Parse(json, targetGuid, modName, targetGuid, "");
            ValidatePublishedPreset(imported);
            string safeId = string.Concat(imported.Id.Split(Path.GetInvalidFileNameChars()));
            if (string.IsNullOrWhiteSpace(safeId)) throw new InvalidDataException("Invalid preset id.");
            string path = Path.Combine(personalPresetDirectory, "preset_" + safeId + ".json");
            if (publishedPresets.Any(item => item.SourceKind == ModSettingsPresetSourceKind.Personal &&
                string.Equals(item.Id, imported.Id, StringComparison.OrdinalIgnoreCase)))
                throw new PresetSaveFileExistsException(path);
            PublishPresetJson(path, ModSettingsPresetJson.Serialize(targetGuid, imported.Id, imported.Name,
                imported.Description, imported.MinimumTargetVersion, imported.MaximumTargetVersion, imported.Settings), false);
            RefreshCatalog();
            return path;
        }

        internal void ImportSharedPresetJson(string json, string name)
        {
            PublishedModSettingsPreset imported = ModSettingsPresetJson.Parse(
                json, "personal:" + targetGuid, "Personal", targetGuid, "");
            if (!ModSettingsPresetCatalog.MatchesVersion(
                targetVersion, imported.MinimumTargetVersion, imported.MaximumTargetVersion))
                throw new InvalidDataException("The preset is incompatible with this mod version.");
            ValidatePublishedPreset(imported);

            EnsurePersonalDirectory();
            if (publishedPresets.Count >= ModSettingsPresetCatalog.MaximumPresetsPerTarget ||
                RuntimeDirectory.EnumerateFiles(personalPresetDirectory, "preset_*.json")
                    .Take(ModSettingsPresetCatalog.MaximumFilesPerProvider).Count() >=
                    ModSettingsPresetCatalog.MaximumFilesPerProvider)
                throw new InvalidDataException("The personal preset catalog is full.");

            // An offered name and ID never select an existing file or working source.
            imported.Id = Guid.NewGuid().ToString("N");
            imported.Name = name?.Trim() ?? string.Empty;
            imported.SourceKind = ModSettingsPresetSourceKind.Personal;
            imported.SourcePath = Path.Combine(personalPresetDirectory, "preset_" + imported.Id + ".json");
            string copy = ModSettingsPresetJson.Serialize(targetGuid, imported.Id, imported.Name,
                imported.Description, imported.MinimumTargetVersion, imported.MaximumTargetVersion, imported.Settings);
            PublishPresetJson(imported.SourcePath, copy, overwrite: false);

            personalPresetCopies.Add(imported);
            int index = publishedPresets.FindIndex(preset => preset.SourceKind != ModSettingsPresetSourceKind.Personal ||
                StringComparer.CurrentCultureIgnoreCase.Compare(preset.Name, imported.Name) > 0);
            publishedPresets.Insert(index < 0 ? publishedPresets.Count : index, imported);
        }

        public void LogPresetOperationCancelled(string operation, string id)
        {
            LogRoutine(
                $"[{modName}] Personal preset operation [{operation}] for [{id ?? string.Empty}] was cancelled.");
        }

        public void LogPresetOperationFailure(string operation, string id, Exception exception)
        {
            NativeApiLog.Error(
                log,
                $"[{modName}] Personal preset operation [{operation}] for [{id ?? string.Empty}] failed: {exception}");
        }

        public void DeletePersonalPreset(PublishedModSettingsPreset preset)
        {
            if (preset == null ||
                preset.SourceKind != ModSettingsPresetSourceKind.Personal ||
                !publishedPresets.Contains(preset))
            {
                throw new InvalidDataException("Only an available personal preset can be deleted.");
            }

            string path = RuntimeFile.FullPath(preset.SourcePath ?? string.Empty);
            ValidatePersonalSourcePath(path);
            if (!PersonalDataIO.Exists(path))
                throw new FileNotFoundException("The selected personal preset no longer exists.", path);

            string stableId = preset.StableId;
            var copies = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path };
            foreach (PublishedModSettingsPreset copy in personalPresetCopies)
                if (string.Equals(copy.StableId, stableId, StringComparison.OrdinalIgnoreCase))
                    copies.Add(copy.SourcePath);
            var failures = new List<Exception>();
            foreach (string copy in copies)
            {
                try
                {
                    ValidatePersonalSourcePath(copy);
                    PublishedModSettingsPreset current = ModSettingsPresetJson.Parse(
                        PersonalDataIO.ReadAllText(copy), "personal:" + targetGuid, "Personal", targetGuid, copy);
                    if (!string.Equals(current.StableId, stableId, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Personal preset identity changed since discovery: " + copy);
                    PersonalDataIO.Delete(copy);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (Exception exception) { failures.Add(exception); }
            }
            RefreshCatalog();
            if (failures.Count != 0)
                throw new IOException("Could not delete all personal copies of preset [" + stableId + "].",
                    new AggregateException(failures));

            bool metadataChanged = false;
            if (string.Equals(basedOnStableId, stableId, StringComparison.OrdinalIgnoreCase))
            {
                activePublishedPreset = null;
                basedOnStableId = string.Empty;
                basedOnName = string.Empty;
                basedOnSource = string.Empty;
                presetDirty = false;
                metadataChanged = true;
            }
            if (string.Equals(suspendedBasedOnStableId, stableId, StringComparison.OrdinalIgnoreCase))
            {
                suspendedPublishedPreset = null;
                suspendedBasedOnStableId = string.Empty;
                suspendedBasedOnName = string.Empty;
                suspendedBasedOnSource = string.Empty;
                suspendedPresetDirty = false;
                metadataChanged = true;
            }

            RefreshCatalog();
            if (metadataChanged && active)
                WriteCombinedPayload();
            LogRoutine($"[{modName}] Deleted personal preset [{SanitizeLogValue(stableId)}].");
        }

        private void ValidatePersonalSourcePath(string path)
        {
            string prefix = RuntimeFile.FullPath(personalPresetDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            bool isNew = RuntimeFile.FullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            ModSettingsPresetCatalog.ValidatePersonalWritePath(
                isNew ? personalStorageRoot : pluginDirectory,
                isNew ? personalPresetDirectory : legacyPersonalPresetDirectory, path);
        }

        internal string PreparePersonalPresetDirectory()
        {
            EnsurePersonalDirectory();
            return personalPresetDirectory;
        }

        private void EnsurePersonalDirectory()
        {
            string probe = Path.Combine(personalPresetDirectory, "preset_path-validation.json");
            ModSettingsPresetCatalog.ValidatePersonalWritePath(personalStorageRoot, personalPresetDirectory, probe);
            PersonalDataIO.EnsureDirectory(personalPresetDirectory);
            ModSettingsPresetCatalog.ValidatePersonalWritePath(personalStorageRoot, personalPresetDirectory, probe);
        }

        private void PublishPresetJson(string path, string json, bool overwrite)
        {
            string directory = RuntimeFile.Parent(path);
            // Keep staging names independent of preset names and reserve them without overwriting another writer.
            string temporaryPath = Path.Combine(directory, Guid.NewGuid().ToString("N").Substring(0, 12) + ".tmp");
            bool ownsTemporaryFile = false;
            string stage = "validate-target";
            try
            {
                ModSettingsPresetCatalog.ValidatePersonalWritePath(personalStorageRoot, personalPresetDirectory, path);
                stage = "create-directory";
                PersonalDataIO.EnsureDirectory(directory);
                stage = "validate-created-directory";
                ModSettingsPresetCatalog.ValidatePersonalWritePath(personalStorageRoot, personalPresetDirectory, path);
                stage = "write-staging-file";
                using (var stream = PersonalDataIO.CreateNew(temporaryPath))
                {
                    ownsTemporaryFile = true;
                    using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
                        writer.Write(json);
                }
                stage = overwrite ? "replace-existing-preset" : "publish-new-preset";
                if (!overwrite)
                {
                    try
                    {
                        PersonalDataIO.PublishMove(temporaryPath, path, false);
                    }
                    catch (IOException)
                    {
                        if (PersonalDataIO.Exists(path))
                            throw new PresetSaveFileExistsException(path);
                        throw;
                    }
                }
                else
                {
                    PresetAtomicPublishResult publish = PresetAtomicFilePublisher.Publish(temporaryPath, path);
                    if (!publish.Succeeded) throw publish.Error;
                }
            }
            catch (PresetSaveFileExistsException) { throw; } // Expected UI conflict retains its typed contract.
            catch (Exception error)
            {
                try { NativeApiLog.Error(log, $"[{modName}] " + DescribePublicationFailure(stage, path, temporaryPath, error)); }
                catch { /* Preserve the original publication exception if a logger fails. */ }
                throw;
            }
            finally
            {
                try
                {
                    if (ownsTemporaryFile && PersonalDataIO.Exists(temporaryPath))
                        PersonalDataIO.Delete(temporaryPath);
                }
                catch (Exception exception)
                {
                    NativeApiLog.Warning(
                        log,
                        $"[{modName}] Could not remove temporary preset file [{temporaryPath}]: {exception.Message}");
                }
            }
        }

        internal static string DescribePublicationFailure(string stage, string targetPath, string temporaryPath, Exception error) =>
            $"PRESET_PUBLICATION_FAILED: stage={stage}, targetPath={targetPath}, targetPathLength={targetPath?.Length ?? 0}, " +
            $"temporaryPath={temporaryPath}, temporaryPathLength={temporaryPath?.Length ?? 0}, " +
            $"errorType={error.GetType().FullName}, hresult=0x{error.HResult:X8}; {error.Message}";

    }
}
