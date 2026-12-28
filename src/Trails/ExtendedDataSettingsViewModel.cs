using APIShared.ModSettings;
using ExtendedData.Core;
using Noesis;
using SHCDESE.API;
using SHCDESE.API.Components.ModManager;
using SHCDESE.API.Components.Network;
using SHCDESE.NoesisUtil;
using SHCDESE.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Windows.Input;

namespace ExtendedData
{
    internal partial class ExtendedDataSettingsViewModel : APIShared.ModSettings.PresetLobbyModSettingsViewModel
    {
        internal const string ErrorStatusPrefix = CoopPackageStatusCodes.ErrorPrefix;
        internal const string MissingStatus = CoopPackageStatusCodes.Missing;
        internal const string MismatchStatus = CoopPackageStatusCodes.Mismatch;
        internal const string InvalidStatusPrefix = CoopPackageStatusCodes.InvalidPrefix;
        internal const string DisabledStatus = CoopPackageStatusCodes.Disabled;
        internal const string WaitingStatus = CoopPackageStatusCodes.Waiting;

        private string activeCoopPackageId = string.Empty;
        private string activeCoopPackageFingerprint = string.Empty;
        private int activeCoopPackageMissionCount;
        private string activeCoopPackageDescriptor = string.Empty;
        private ComboBoxItem[] coopPackageOptions = Array.Empty<ComboBoxItem>();
        private string[] coopPackageIds = Array.Empty<string>();
        private string coopPackageStatus = string.Empty;
        private string lordDataSnapshot = string.Empty;
        private string lordDataStatus = "NONE";
        private string lordPackageManifest = string.Empty;
        private string lordPackageStatus = string.Empty;

        public ExtendedDataSettingsViewModel()
        {
            coopPackageOptions = new[]
            {
                new ComboBoxItem { Content = APIShared.Localization.UiText.Get("ExtendedData.VanillaPackage") },
            };
            coopPackageIds = new[] { string.Empty };
        }

        protected override string ResolveSettingsUiText(string key, string fallback) =>
            APIShared.Localization.UiText.Get(key);

        protected override void ConfigurePerPlayerLobbySettings(
            APIShared.ModSettings.PerPlayerLobbySettingsBuilder settings)
        {
            // The standalone provider publishes its own reports. The integrated
            // runtime never starts in that layout and cannot supply a second set.
            if (!TrailIntegration.Available) return;

            settings
                .ResetSlotsWith(nameof(CoopPackageStatus), () => null)
                .RequireReport(
                    nameof(CoopPackageStatus),
                    value => !string.IsNullOrEmpty(value as string))
                .ResetSlotsWith(nameof(LordDataStatus), () => null)
                .RequireReport(nameof(LordDataStatus), value => !string.IsNullOrEmpty(value as string))
                .ResetSlotsWith(nameof(LordPackageStatus), () => null)
                .WhenLobbyChanged(snapshot => LordDataLobbyChanged?.Invoke(snapshot))
                .WhenRemoteDataChanged(propertyName =>
                {
                    if (string.Equals(propertyName, nameof(CoopPackageStatusData), StringComparison.Ordinal))
                        CoopPackageRemoteStatusChanged?.Invoke();
                    if (string.Equals(propertyName, nameof(LordDataStatusData), StringComparison.Ordinal))
                        LordDataRemoteStatusChanged?.Invoke();
                    if (string.Equals(propertyName, nameof(LordPackageStatusData), StringComparison.Ordinal))
                        LordDataRemoteStatusChanged?.Invoke();
                });
        }

        public event Action ActiveCoopPackageChanged;
        public event Action<string> LordDataSnapshotChanged;
        public event Action<string> LordPackageManifestChanged;
        internal event Action<APIShared.ModSettings.PerPlayerLobbySnapshot> LordDataLobbyChanged;
        internal event Action CoopPackageRemoteStatusChanged;
        internal event Action LordDataRemoteStatusChanged;
        internal event Action<int> LordDataSnapshotMutationRejected;
        internal event Action<string> LordDataLocalStatusChanged;

        public string CoopPackageText => APIShared.Localization.UiText.Get("ExtendedData.CoopPackage");
        public string CoopPackageHelpText => APIShared.Localization.UiText.Get("ExtendedData.CoopPackageHelp");
        public string CoopPackageStatusLabel => APIShared.Localization.UiText.Get("ExtendedData.CoopPackageStatusLabel");
        public bool CanEditCoopPackage => CanEditHostSettings;
        internal ExtendedDataFeatureActivation FeatureActivation =>
            new ExtendedDataFeatureActivation(true, true, true, true, true, true, true);

        public ComboBoxItem[] CoopPackageOptions => coopPackageOptions;

        public string CoopPackageStatusText
        {
            get
            {
                string status = GetLocalStatus();
                if (string.IsNullOrEmpty(ActiveCoopPackageId))
                    return APIShared.Localization.UiText.Get("ExtendedData.StatusVanilla");
                if (status.StartsWith("OK|", StringComparison.Ordinal))
                    return APIShared.Localization.UiText.Get("ExtendedData.StatusReady");
                if (string.Equals(status, MissingStatus, StringComparison.Ordinal))
                    return APIShared.Localization.UiText.Get("ExtendedData.ErrorPackageMissing") + " " + ActiveCoopPackageId;
                if (string.Equals(status, MismatchStatus, StringComparison.Ordinal))
                    return APIShared.Localization.UiText.Get("ExtendedData.ErrorFingerprintMismatch");
                if (status.StartsWith(InvalidStatusPrefix, StringComparison.Ordinal))
                    return APIShared.Localization.UiText.Get("ExtendedData.ErrorPackageInvalid") + " " + status.Substring(InvalidStatusPrefix.Length);
                if (string.Equals(status, DisabledStatus, StringComparison.Ordinal))
                    return APIShared.Localization.UiText.Get("ExtendedData.ErrorModDisabled");
                return APIShared.Localization.UiText.Get("ExtendedData.StatusChecking");
            }
        }

        [SyncHostOnly]
        public string ActiveCoopPackageId
        {
            get => activeCoopPackageId;
            set
            {
                value = value ?? string.Empty;
                if (!CanMutateSetting(nameof(ActiveCoopPackageId)) || string.Equals(activeCoopPackageId, value, StringComparison.OrdinalIgnoreCase))
                    return;
                activeCoopPackageId = value;
                OnPropertyChanged(nameof(ActiveCoopPackageId));
                OnPropertyChanged(nameof(SelectedCoopPackage));
                ActiveCoopPackageChanged?.Invoke();
            }
        }

        [SyncHostOnly, DoNotPersist]
        public string ActiveCoopPackageFingerprint
        {
            get => activeCoopPackageFingerprint;
            set
            {
                value = value ?? string.Empty;
                if (!CanMutateSetting(nameof(ActiveCoopPackageFingerprint)) || string.Equals(activeCoopPackageFingerprint, value, StringComparison.OrdinalIgnoreCase))
                    return;
                activeCoopPackageFingerprint = value;
                OnPropertyChanged(nameof(ActiveCoopPackageFingerprint));
                ActiveCoopPackageChanged?.Invoke();
            }
        }

        [SyncHostOnly, DoNotPersist]
        public int ActiveCoopPackageMissionCount
        {
            get => activeCoopPackageMissionCount;
            set
            {
                value = Math.Max(0, Math.Min(40, value));
                if (!CanMutateSetting(nameof(ActiveCoopPackageMissionCount)) || activeCoopPackageMissionCount == value)
                    return;
                activeCoopPackageMissionCount = value;
                OnPropertyChanged(nameof(ActiveCoopPackageMissionCount));
                ActiveCoopPackageChanged?.Invoke();
            }
        }

        [SyncHostOnly, DoNotPersist]
        public string ActiveCoopPackageDescriptor
        {
            get => activeCoopPackageDescriptor;
            set
            {
                value = value ?? string.Empty;
                if (!CanMutateSetting(nameof(ActiveCoopPackageDescriptor)) || string.Equals(activeCoopPackageDescriptor, value, StringComparison.Ordinal))
                    return;
                activeCoopPackageDescriptor = value;
                OnPropertyChanged(nameof(ActiveCoopPackageDescriptor));
                ActiveCoopPackageChanged?.Invoke();
            }
        }

        [SyncPerPlayer, DoNotPersist]
        public string CoopPackageStatus
        {
            get => coopPackageStatus;
            set
            {
                value = value ?? string.Empty;
                if (string.Equals(coopPackageStatus, value, StringComparison.Ordinal))
                    return;
                coopPackageStatus = value;
                OnPropertyChanged(nameof(CoopPackageStatus));
                OnPropertyChanged(nameof(CoopPackageStatusText));
            }
        }

        [DoNotPersist]
        public string[] CoopPackageStatusData { get; } = new string[9];

        [SyncHostOnly, DoNotPersist]
        public string LordDataSnapshot
        {
            get => lordDataSnapshot;
            set
            {
                value = value ?? string.Empty;
                if (!CanMutateSetting(nameof(LordDataSnapshot)))
                {
                    LordDataSnapshotMutationRejected?.Invoke(value.Length);
                    return;
                }
                if (string.Equals(lordDataSnapshot, value, StringComparison.Ordinal))
                    return;
                lordDataSnapshot = value;
                OnPropertyChanged(nameof(LordDataSnapshot));
                LordDataSnapshotChanged?.Invoke(value);
            }
        }

        [SyncPerPlayer, DoNotPersist]
        public string LordDataStatus
        {
            get => lordDataStatus;
            set
            {
                value = value ?? string.Empty;
                if (string.Equals(lordDataStatus, value, StringComparison.Ordinal))
                    return;
                lordDataStatus = value;
                OnPropertyChanged(nameof(LordDataStatus));
                LordDataLocalStatusChanged?.Invoke(value);
            }
        }

        public string[] LordDataStatusData { get; } = new string[9];

        // An identical setting may last have been broadcast before the peer joined.
        // Repeat only the outbound notification, never reset or mutate the saved values.
        internal void RepublishSavedLordSetting(string property)
        {
            if (CanMutateSetting(property)) OnPropertyChanged(property);
        }

        [SyncHostOnly, DoNotPersist]
        public string LordPackageManifest
        {
            get => lordPackageManifest;
            set
            {
                value = value ?? string.Empty;
                if (!CanMutateSetting(nameof(LordPackageManifest)))
                    return;
                if (string.Equals(lordPackageManifest, value, StringComparison.Ordinal))
                    return;
                lordPackageManifest = value;
                OnPropertyChanged(nameof(LordPackageManifest));
                LordPackageManifestChanged?.Invoke(value);
            }
        }

        [SyncPerPlayer, DoNotPersist]
        public string LordPackageStatus
        {
            get => lordPackageStatus;
            set
            {
                value = value ?? string.Empty;
                if (string.Equals(lordPackageStatus, value, StringComparison.Ordinal))
                    return;
                lordPackageStatus = value;
                OnPropertyChanged(nameof(LordPackageStatus));
            }
        }

        public string[] LordPackageStatusData { get; } = new string[9];

        public ComboBoxItem SelectedCoopPackage
        {
            get
            {
                int index = Array.FindIndex(coopPackageIds, id => string.Equals(id, activeCoopPackageId, StringComparison.OrdinalIgnoreCase));
                return coopPackageOptions[index >= 0 ? index : 0];
            }
            set
            {
                if (value == null)
                    return;
                int index = Array.IndexOf(coopPackageOptions, value);
                if (index >= 0 && index < coopPackageIds.Length)
                    ActiveCoopPackageId = coopPackageIds[index];
            }
        }

        public void RefreshPackages(IEnumerable<CoopTrailPackage> packages)
            => RefreshPackageManifests((packages ?? Enumerable.Empty<CoopTrailPackage>()).Select(item => item.Manifest));

        internal void RefreshPackageOverviews(IEnumerable<CoopTrailPackageOverview> packages)
            => RefreshPackageManifests(packages.GroupBy(item => item.Manifest.PackageId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First().Manifest));

        private void RefreshPackageManifests(IEnumerable<CoopTrailPackageManifest> packages)
        {
            var options = new List<ComboBoxItem>
            {
                new ComboBoxItem { Content = APIShared.Localization.UiText.Get("ExtendedData.VanillaPackage") },
            };
            var ids = new List<string> { string.Empty };
            foreach (CoopTrailPackageManifest package in packages
                .OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            {
                options.Add(new ComboBoxItem { Content = package.DisplayName + " (" + package.MissionCount + ")" });
                ids.Add(package.PackageId);
            }
            ComboBoxItem[] refreshedOptions = options.ToArray();
            string[] refreshedIds = ids.ToArray();
            bool unchanged = coopPackageIds.SequenceEqual(refreshedIds, StringComparer.OrdinalIgnoreCase) &&
                coopPackageOptions.Select(option => option.Content?.ToString() ?? string.Empty)
                    .SequenceEqual(refreshedOptions.Select(option => option.Content?.ToString() ?? string.Empty), StringComparer.Ordinal);
            if (unchanged)
            {
                OnPropertyChanged(nameof(SelectedCoopPackage));
                return;
            }

            coopPackageOptions = refreshedOptions;
            coopPackageIds = refreshedIds;
            OnPropertyChanged(nameof(CoopPackageOptions));
            OnPropertyChanged(nameof(SelectedCoopPackage));
        }

        public void SetLocalPackageStatus(string value) => CoopPackageStatus = value;

        public void RefreshRoleState()
        {
            System_RefreshSettingsAccess();
            OnPropertyChanged(nameof(CanEditCoopPackage));
        }

        private string GetLocalStatus() => coopPackageStatus;
    }

}
