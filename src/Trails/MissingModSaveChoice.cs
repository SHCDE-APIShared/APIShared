using APIShared.Localization;
using CrusaderDE;
using ExtendedData.Core;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Noesis;

namespace ExtendedData
{
    // Owned by the save request, not by the editable settings registry. A detached
    // entry can be retained even though no mod exists to interpret its properties.
    internal sealed class MissingModSaveChoice : INotifyPropertyChanged
    {
        internal sealed class Choice
        {
            public string Help => UiText.Get("Trail.Missing.Help");
            public string Name { get; set; }
            public bool Keep { get; set; } = true;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        public Choice[] Entries { get; private set; } = Array.Empty<Choice>();
        public Visibility ListVisibility => Entries.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        private int generation;

        private void Set(Choice[] choices)
        {
            Entries = choices ?? Array.Empty<Choice>();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Entries)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ListVisibility)));
        }

        internal static void Merge(ModSettingsDefinition target, ModSettingsDefinition source, IEnumerable<Choice> choices)
        {
            foreach (var choice in choices)
                if (choice.Keep && source.Mods.TryGetValue(choice.Name, out var entry))
                    target.Mods[choice.Name] = entry;
        }

        internal void Ask(ModSettingsDefinition original, bool include, bool multiplayerDialog,
            Action<Choice[]> save, Action cancel)
        {
            var ids = original == null ? Array.Empty<string>() :
                TrailMissionSettingsCoordinator.GetMissingMentionedMods(original);
            if (ids.Length == 0) { save(Array.Empty<Choice>()); return; }
            int request = ++generation;
            var choices = include ? ids.Select(id => new Choice { Name = id }).ToArray() : Array.Empty<Choice>();
            Set(choices);
            void Finish(bool confirmed)
            {
                if (generation != request) return;
                generation++;
                Set(null);
                if (confirmed) save(choices); else cancel();
            }
            HUD_ConfirmationPopup.ShowConfirmationMessage(UiText.Get("Trail.Missing.Title"),
                () => Finish(true), () => Finish(false),
                UiText.Get(include ? "Trail.Missing.Keep" : "Trail.Missing.RemoveAll") + "\n" + string.Join(", ", ids),
                MPConf: multiplayerDialog, tall: true);
        }
    }
}
