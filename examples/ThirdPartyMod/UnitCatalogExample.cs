using System;
using System.Collections.Generic;
using APIShared.Units;

namespace ThirdPartyMod
{
    // A balance file stores canonical keys such as "xcara.sultansbarracks:mamluk".
    // For interactive entry, resolve a typed name with TryResolve and save the selected entry's Key.
    // Keep saved keys for absent mods and retry when UnitCatalog.Count changes.
    internal sealed class UnitCatalogExample
    {
        private readonly Dictionary<string, int> configured = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly HashSet<string> reported = new HashSet<string>(StringComparer.Ordinal);
        private readonly Action<string> log;
        private int resolvedAt = -1;

        internal UnitCatalogExample(Action<string> log) { this.log = log; }

        // From the mod's own file. Unresolved keys stay here and may resolve on a later call.
        internal void Configure(string key, int value) => configured[key] = value;

        // Call from a read site (e.g. a damage event) with the unit's exact identity.
        internal bool TryGetValue(int unitId, uint globalId, out int value)
        {
            value = 0;
            if (UnitCatalog.Count != resolvedAt) Resolve();
            return UnitCatalog.TryGet(unitId, globalId, out UnitIdentitySnapshot identity) &&
                byKey.TryGetValue(UnitCatalog.KeyOf(identity.OwnerGuid, identity.VariantId), out value);
        }

        private void Resolve()
        {
            resolvedAt = UnitCatalog.Count;
            byKey.Clear();
            foreach (var item in configured)
            {
                if (UnitCatalog.TryResolveKey(item.Key, out _))
                    byKey[item.Key] = item.Value;
                else if (resolvedAt > 0 && reported.Add(item.Key))
                    log("No registered unit variant matches the key '" + item.Key + "'.");
            }
        }
    }
}
