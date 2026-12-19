using Noesis;
using APIShared;
using System.ComponentModel;

namespace ExtendedData
{
    internal sealed class EditorModSettingsSaveOptionsViewModel : INotifyPropertyChanged
    {
        private bool enabled;
        private int selection;
        private bool hasEntry;
        private bool includeTrailModSettings = true;
        private Visibility mapOptionVisibility = Visibility.Collapsed;

        public event PropertyChangedEventHandler PropertyChanged;

        public string[] MapChoices { get; private set; }
        public int MapSelection
        {
            get => selection;
            set
            {
                if (value < 0 || MapChoices == null || value >= MapChoices.Length || selection == value) return;
                selection = value;
                Changed(nameof(MapSelection));
            }
        }
        internal bool PreserveMapSettings => hasEntry && selection == 0;
        internal bool IncludeMapModSettings => selection < (hasEntry ? 2 : 1);

        public bool IncludeTrailModSettings
        {
            get => includeTrailModSettings;
            set
            {
                if (includeTrailModSettings == value)
                    return;
                includeTrailModSettings = value;
                Changed(nameof(IncludeTrailModSettings));
            }
        }

        public Visibility MapOptionVisibility => enabled ? mapOptionVisibility : Visibility.Collapsed;
        public Visibility TrailOptionVisibility => enabled ? Visibility.Visible : Visibility.Collapsed;
        public string IncludeText => APIShared.Localization.UiText.Get("EditorSave.IncludeModSettings");
        public string MapTitle => APIShared.Localization.UiText.Get("Savegames.SettingsTitle");
        public string MapHelpText => APIShared.Localization.UiText.Get("EditorSave.IncludeMapModSettingsHelp");
        public string TrailHelpText => APIShared.Localization.UiText.Get("EditorSave.IncludeTrailModSettingsHelp");
        public string CoopAdvancedOptionsHint => enabled ? APIShared.Localization.UiText.Get("ExtendedData.CoopAdvancedOptionsHint") : string.Empty;

        internal void SetEnabled(bool value)
        {
            if (enabled == value)
                return;
            enabled = value;
            Changed(nameof(MapOptionVisibility));
            Changed(nameof(TrailOptionVisibility));
            Changed(nameof(CoopAdvancedOptionsHint));
        }

        internal void OpenMap(bool hasExistingEntry)
        {
            hasEntry = hasExistingEntry;
            string current = APIShared.Localization.UiText.Get("EditorSave.Current");
            string none = APIShared.Localization.UiText.Get("EditorSave.None");
            MapChoices = hasEntry ? new[] { APIShared.Localization.UiText.Get("EditorSave.Keep"), current, none }
                                  : new[] { current, none };
            Changed(nameof(MapChoices));
            selection = hasEntry ? 0 : 1;
            Changed(nameof(MapSelection));
            mapOptionVisibility = Visibility.Visible;
            Changed(nameof(MapOptionVisibility));
        }

        internal void CloseMap()
        {
            if (mapOptionVisibility == Visibility.Collapsed)
                return;
            mapOptionVisibility = Visibility.Collapsed;
            Changed(nameof(MapOptionVisibility));
        }

        private void Changed(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    }
}
