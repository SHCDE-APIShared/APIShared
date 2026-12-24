using ExtendedData.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExtendedData
{
    // Null working set denotes a new mission. An omitted key in an existing mission
    // instead means ModDefault. Only an explicit user edit updates personal choices.
    internal sealed class TrailRules
    {
        private readonly Dictionary<string, TrailSettingMode> preferred = new Dictionary<string, TrailSettingMode>(StringComparer.Ordinal);
        private Dictionary<string, TrailSettingMode> working;
        private readonly HashSet<string> loaded = new HashSet<string>(StringComparer.Ordinal);
        private bool freshMission = true;
        private static string Key(string mod, string property) => mod + "\u001f" + property;
        internal TrailSettingMode Preferred(string mod, string property) =>
            preferred.TryGetValue(Key(mod, property), out var value) ? value : TrailSettingMode.Fixed;

        internal TrailSettingMode Current(string mod, string property) =>
            freshMission && !loaded.Contains(mod) ? Preferred(mod, property) :
            working.TryGetValue(Key(mod, property), out var value) ? value : TrailSettingMode.ModDefault;

        internal void Load(ModSettingsDefinition source, bool fresh, string only = null)
        {
            if (only == null)
            {
                loaded.Clear();
                freshMission = fresh;
                working = fresh ? null : new Dictionary<string, TrailSettingMode>(StringComparer.Ordinal);
            }
            else
            {
                loaded.Add(only);
                if (working == null) working = new Dictionary<string, TrailSettingMode>(StringComparer.Ordinal);
                foreach (string key in working.Keys.Where(k => k.StartsWith(only + "\u001f", StringComparison.Ordinal)).ToArray())
                    working.Remove(key);
            }
            if (working == null || source == null) return;
            foreach (var pair in source.Mods)
            {
                if (only != null && pair.Key != only) continue;
                foreach (string name in pair.Value.PlayerSettings ?? Array.Empty<string>())
                    working[Key(pair.Key, name)] = TrailSettingMode.Player;
                if (pair.Value.Overrides != null)
                    foreach (string name in pair.Value.Overrides.Keys) working[Key(pair.Key, name)] = TrailSettingMode.Fixed;
            }
        }

        internal void Select(string mod, IEnumerable<string> names, TrailSettingMode mode)
        {
            foreach (var name in names)
            {
                var key = Key(mod, name);
                preferred[key] = mode;
                if (working != null) working[key] = mode;
            }
        }

        internal string[] Export() => preferred.OrderBy(k => k.Key, StringComparer.Ordinal)
            .Select(k => ((int)k.Value).ToString() + k.Key).ToArray();

        internal void Import(string[] entries)
        {
            preferred.Clear();
            foreach (var entry in entries ?? Array.Empty<string>())
                if (entry?.Length > 3 && entry[0] >= '0' && entry[0] <= '2' && entry.IndexOf('\u001f') > 1)
                    preferred[entry.Substring(1)] = (TrailSettingMode)(entry[0] - '0');
        }
    }
}
