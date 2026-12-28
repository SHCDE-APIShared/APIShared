using RuntimeFile = global::APIShared.Internal.RuntimeFile;
using APIShared.Internal;
using BepInEx.Logging;
using MessagePack;
using System;
using System.Collections.Generic;
using System.IO;

namespace APIShared.ModSettings
{
    /// <summary>Owns the binary personal settings file, atomic publication and corrupt-data backups. It has no UI, host or mission state.</summary>
    internal sealed class LobbyPresetStorage
    {
        private readonly string filePath;
        private readonly string legacyFilePath;
        private readonly string validationRoot;
        private readonly ManualLogSource log;
        private readonly string modName;
        internal string FilePath => filePath;
        internal long SuccessfulWrites { get; private set; }
        internal long FailedWrites { get; private set; }
        internal string LastWriteResult { get; private set; } = "not-attempted";

        internal LobbyPresetStorage(string filePath, ManualLogSource log, string modName,
            string legacyFilePath = null, string validationRoot = null)
        {
            this.filePath = filePath;
            this.legacyFilePath = legacyFilePath;
            this.validationRoot = validationRoot;
            this.log = log;
            this.modName = modName;
        }

        // A corrupt or inaccessible new file must never revive stale installation settings.
        private string ReadPath => ExistsAt(filePath) ? filePath : legacyFilePath ?? filePath;
        internal bool Exists => ExistsAt(ReadPath);
        internal bool NeedsRelocation => !ExistsAt(filePath) && legacyFilePath != null && ExistsAt(legacyFilePath);
        internal string DiagnosticPaths => $"workingSettingsPath={filePath}, legacySettingsPath={legacyFilePath ?? "none"}";

        private static bool ExistsAt(string path)
        {
            try
            {
                if ((PersonalDataIO.Attributes(path) & FileAttributes.Directory) != 0)
                    throw new IOException("Settings file path is a directory: " + path);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
#if API_SHARED_PRESET_TESTS
        internal int TestWriteCount { get; private set; }
#endif

        /// <summary>Atomically replaces the file; failures are logged and counted. Returns whether the payload was published.</summary>
        internal bool Write(Dictionary<string, byte[]> payload)
        {
            string directory = RuntimeFile.Parent(filePath);
            string temporaryPath = Path.Combine(directory, Guid.NewGuid().ToString("N").Substring(0, 12) + ".tmp");
            bool ownsTemporaryFile = false;
            int publishAttempts = 0;
            try
            {
                ValidateWritePath();
                PersonalDataIO.EnsureDirectory(directory);
                ValidateWritePath();
                byte[] bytes = MessagePackSerializer.Serialize(payload);
                using (var stream = PersonalDataIO.CreateNew(temporaryPath))
                {
                    ownsTemporaryFile = true;
                    stream.Write(bytes, 0, bytes.Length);
                }
                PresetAtomicPublishResult result =
                    PresetAtomicFilePublisher.Publish(temporaryPath, filePath);
                publishAttempts = result.Attempts;
                if (!result.Succeeded)
                {
                    FailedWrites++;
                    LastWriteResult = "atomic-publish-failed";
                    NativeApiLog.Error(
                        log,
                        $"[{modName}] Could not atomically publish lobby-settings presets to [{filePath}] " +
                        $"after {result.Attempts} attempts; hresult=0x{result.Error.HResult:X8}: {result.Error}");
                }
                else
                {
                    bool report = SuccessfulWrites == 0 || LastWriteResult != "published";
                    SuccessfulWrites++;
                    LastWriteResult = "published";
                    if (report)
                        NativeApiLog.Info(log,
                            $"SETTINGS_STORAGE: mod={modName}, result=published, path={filePath}, " +
                            $"bytes={bytes.Length}, attempts={result.Attempts}, successfulWrites={SuccessfulWrites}, " +
                            $"failedWrites={FailedWrites}; scope=personal. Subsequent successes are counted in the mission settings snapshot.");
#if API_SHARED_PRESET_TESTS
                    TestWriteCount++;
#endif
                    return true;
                }
            }
            catch (Exception exception)
            {
                FailedWrites++;
                LastWriteResult = "write-failed:" + exception.GetType().FullName;
                NativeApiLog.Error(
                    log,
                    $"[{modName}] Could not save lobby-settings presets to [{filePath}]; " +
                    $"publishAttempts={publishAttempts}, hresult=0x{exception.HResult:X8}: {exception}");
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
            return false;
        }

        private void ValidateWritePath()
        {
            if (validationRoot != null)
                ModSettingsPresetCatalog.ValidatePersonalWritePath(validationRoot, RuntimeFile.Parent(filePath), filePath);
        }

        internal bool TryRead(out Dictionary<string, byte[]> payload)
        {
            string readPath = ReadPath;
            payload = null;
            if (!ExistsAt(readPath))
                return false;

            try
            {
                payload = MessagePackSerializer.Deserialize<Dictionary<string, byte[]>>(
                    PersonalDataIO.IsLong(readPath)
                        ? PersonalDataIO.ReadOptional(PersonalDataIO.Normalize(readPath), int.MaxValue)
                            ?? throw new FileNotFoundException("Missing settings file.", readPath)
                        : RuntimeFile.ReadAllBytes(readPath));
                return payload != null;
            }
            catch (Exception exception)
            {
                NativeApiLog.Error(
                    log,
                    $"[{modName}] Could not read lobby-settings presets from [{readPath}]: {exception}");
                return false;
            }
        }

        internal bool BackupCorruptFile()
        {
            string readPath = ReadPath;
            if (!ExistsAt(readPath))
                return false;
            string temporary = Path.Combine(RuntimeFile.Parent(filePath), Guid.NewGuid().ToString("N").Substring(0, 12) + ".tmp");
            bool created = false;

            string backupPath = filePath + ".corrupt-" +
                DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
            try
            {
                ValidateWritePath();
                PersonalDataIO.EnsureDirectory(RuntimeFile.Parent(filePath));
                ValidateWritePath();
                // Publish only a complete backup before migration may replace the original.
                using (var source = PersonalDataIO.OpenRead(readPath))
                using (var backup = PersonalDataIO.CreateNew(temporary))
                {
                    created = true;
                    source.CopyTo(backup);
                    backup.Flush(true);
                }
                PersonalDataIO.Move(temporary, backupPath, false);
                created = false;
                NativeApiLog.Warning(
                    log,
                    $"[{modName}] Preserved invalid preset data at [{backupPath}].");
                return true;
            }
            catch (Exception exception)
            {
                NativeApiLog.Error(
                    log,
                    $"[{modName}] Could not preserve invalid preset data: {exception}");
                return false;
            }
            finally
            {
                if (created)
                {
                    try { PersonalDataIO.Delete(temporary); }
                    catch (Exception error) { NativeApiLog.Warning(log, $"[{modName}] Could not remove incomplete backup: {error.Message}"); }
                }
            }
        }

    }
}
