using APIShared.ModSettings;
using ExtendedData.Core;
using MessagePack;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using APIShared.Internal;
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
            if (!defaults.TryGetValue(id, out var snapshot)) defaults[id] = snapshot = source.System_CreateDisabledMissionPresetSnapshot();
            return snapshot.TryGetValue(name, out value);
        }
        // Only the open draft owns these serialized copies. Saving, previewing and
        // returning from a test must not promote them to personal preferences.
        private readonly Dictionary<string, Dictionary<string, byte[]>> authors =
            new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);

        internal void ForgetDraft() => authors.Clear();

        internal void RefreshDraftValues()
        {
            foreach (var item in participants.Values.ToArray())
                if (item.Endpoint is IModSettingsWorkingCopyEndpoint source)
                {
                    var updates = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                    Project(item.ModId, source, item.Properties.Select(p => p.Name), updates);
                    if (updates.Count != 0) source.System_ApplyMissionPresetSnapshot(updates, "Trail");
                }
        }

        private void Project(string mod, IModSettingsWorkingCopyEndpoint source, IEnumerable<string> names,
            Dictionary<string, byte[]> updates, TrailSettingMode? selected = null)
        {
            Dictionary<string, byte[]> player = null;
            foreach (var name in names)
            {
                if (!IsWritableRule(source, name)) continue;
                var mode = selected ?? rules.Current(mod, name);
                if (mode == TrailSettingMode.Player)
                {
                    if (player == null) player = source.System_CreatePlayerMissionPresetSnapshot();
                    if (player.TryGetValue(name, out var own)) updates[name] = own;
                }
                else if (mode == TrailSettingMode.ModDefault && TryGetDefault(mod, source, name, out var standard))
                    updates[name] = standard;
            }
        }

        internal void ProtectPreset(string mod, Dictionary<string, byte[]> updates)
        {
            if (Authoring && Participant(mod)?.Endpoint is IModSettingsWorkingCopyEndpoint endpoint)
                Project(mod, endpoint, updates.Keys.ToArray(), updates);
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
            if (!(Participant(mod)?.Endpoint is IModSettingsWorkingCopyEndpoint source)) return;
            var current = source.System_CreateCurrentWorkingSnapshot();
            if (!authors.TryGetValue(mod, out var saved))
                authors[mod] = saved = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var updates = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (string name in properties)
            {
                var old = rules.Current(mod, name);
                if (old == mode) continue;
                if (old == TrailSettingMode.Fixed && current.TryGetValue(name, out var value) && value != null)
                    saved[name] = (byte[])value.Clone();
                if (mode == TrailSettingMode.Fixed && saved.TryGetValue(name, out var previous))
                    updates[name] = (byte[])previous.Clone();
            }
            Project(mod, source, properties, updates, mode);
            if (updates.Count != 0) source.System_ApplyMissionPresetSnapshot(updates, "Trail");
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
                // The old settings file can live under the same long Documents root as current presets.
                var bytes = PersonalDataIO.ReadOptional(PersonalDataIO.Normalize(path), int.MaxValue);
                if (bytes == null) return;
                var data = MessagePackSerializer.Deserialize<Dictionary<string, byte[]>>(bytes);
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

namespace APIShared.ModSettings
{
    internal sealed partial class LobbyPresetController
    {
        // Restrict preset imports to author-controlled fields while editing.
        partial void ProtectTrailFields(Dictionary<PresetPropertyAccessor, byte[]> prepared)
        {
            if (!owner.IsMissionPresetSelected || !owner.MissionPresetEditable ||
                ExtendedData.TrailIntegration.Settings?.Authoring != true) return;
            var values = prepared.ToDictionary(p => p.Key.Name, p => p.Value, StringComparer.Ordinal);
            ExtendedData.TrailIntegration.Settings.ProtectPreset(targetGuid, values);
            foreach (var property in prepared.Keys.ToArray()) prepared[property] = values[property.Name];
        }
    }
}
