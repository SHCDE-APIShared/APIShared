using APIShared.ModSettings;
using ExtendedData.Core;
using MessagePack;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;

namespace ExtendedData
{
    internal partial class ExtendedDataSettingsViewModel
    {
        private readonly TrailRules rules = new TrailRules();
        private readonly Dictionary<string, TrailModCompatibilityInfo> participants =
            new Dictionary<string, TrailModCompatibilityInfo>(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, byte[]>> defaults =
            new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
        internal bool TryGetDefault(string id, IModSettingsWorkingCopyEndpoint source, string name, out byte[] value)
        {
            if (!defaults.TryGetValue(id, out var snapshot)) defaults[id] = snapshot = source.System_CreateModDefaultSnapshot();
            return snapshot.TryGetValue(name, out value);
        }
        internal event Action RuleChanged;
        internal bool Authoring { get; private set; }
        internal string Incompatible { get; private set; }
        public string TrailCompatibility => Authoring && !string.IsNullOrEmpty(Incompatible)
            ? APIShared.Localization.UiText.Get("ExtendedData.IncompatibleTrailMods") + " " + Incompatible : string.Empty;
        private bool imported;

        [PresetLocal]
        public string[] TrailPreferences
        {
            get => rules.Export();
            set { rules.Import(value); imported = value?.Length > 0; }
        }

        internal void SetAuthoring(bool value)
        {
            if (Authoring == value) return;
            if (!value) defaults.Clear();
            Authoring = value;
            OnPropertyChanged(nameof(TrailCompatibility));
            RuleChanged?.Invoke();
        }

        internal TrailSettingMode PreferredMode(string mod, string property) => rules.Preferred(mod, property);
        internal TrailSettingMode GetTrailPropertyMode(string mod, string property) => rules.Current(mod, property);
        internal void ApplyTrailSettingModes(ModSettingsDefinition source, bool fresh)
        {
            rules.Load(source, fresh);
            RuleChanged?.Invoke();
        }
        internal void ApplyTrailSettingModesForMod(string mod, ModSettingsDefinition source)
        {
            rules.Load(source, false, mod);
            RuleChanged?.Invoke();
        }

        internal void ChangeRules(string mod, string[] properties, TrailSettingMode mode)
        {
            if (!Authoring || properties.Length == 0) return;
            rules.Select(mod, properties, mode);
            OnPropertyChanged(nameof(TrailPreferences));
            RuleChanged?.Invoke();
        }

        internal bool IsWritableRule(object endpoint, string name) =>
            !(Attribute.GetCustomAttribute(endpoint.GetType().GetProperty(name) ?? (System.Reflection.MemberInfo)endpoint.GetType(),
                typeof(BrowsableAttribute)) is BrowsableAttribute visible) || visible.Browsable;

        internal TrailModCompatibilityInfo Participant(string id) =>
            participants.TryGetValue(id, out var item) ? item : null;

        internal void RefreshModCompatibility(IEnumerable<TrailModCompatibilityInfo> entries)
        {
            var next = entries.Where(x => x.IsCompatible).ToArray();
            string failures = string.Join(", ", entries.Where(x => !x.IsCompatible).Select(x => x.DisplayName));
            if (Incompatible == failures && participants.Count == next.Length &&
                next.All(x => ReferenceEquals(Participant(x.ModId)?.Endpoint, x.Endpoint) &&
                    Participant(x.ModId).Properties.Select(p => p.Name).SequenceEqual(x.Properties.Select(p => p.Name)))) return;
            defaults.Clear();
            participants.Clear();
            foreach (var item in next) participants.Add(item.ModId, item);
            Incompatible = failures;
            OnPropertyChanged(nameof(TrailCompatibility));
            RuleChanged?.Invoke();
        }

        // Import before the first manual edit. Earlier files contain no list of
        // explicitly defaulted names, so only unambiguous Host/Fixed entries transfer.
        internal void ImportLegacy(BepInEx.Logging.ManualLogSource log)
        {
            if (imported) return;
            try
            {
                var path = new PersonalSettingsPaths(GetType().Assembly.Location, "ExtendedData_Serp").SettingsFile;
                if (!File.Exists(path)) return;
                var data = MessagePackSerializer.Deserialize<Dictionary<string, byte[]>>(File.ReadAllBytes(path));
                if (data.TryGetValue("__SerpPresetSchemaVersion", out var version))
                {
                    var key = MessagePackSerializer.Deserialize<int>(version) >= 3 ? "__SerpCurrentSettings" :
                        data.TryGetValue("__SerpActivePreset", out var active) && MessagePackSerializer.Deserialize<int>(active) == 1
                            ? "__SerpPreset2" : "__SerpPreset1";
                    data = MessagePackSerializer.Deserialize<Dictionary<string, byte[]>>(data[key]);
                }
                var entries = new List<string>();
                foreach (var key in new[] { "PlayerTrailPropertyIds", "FixedTrailPropertyIds" })
                    if (data.TryGetValue(key, out var raw))
                        entries.AddRange(MessagePackSerializer.Deserialize<string[]>(raw).Select(x => (key[0] == 'P' ? "1" : "2") + x));
                if (entries.Count > 0)
                {
                    TrailPreferences = entries.ToArray();
                    OnPropertyChanged(nameof(TrailPreferences));
                }
            }
            catch (Exception ex) { TrailLog.Warning(log, "Import old Trail preferences", ex); }
        }
    }
}
