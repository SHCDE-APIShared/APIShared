using APIShared.Buildings.Variants;
using APIShared.Units;

namespace APIShared
{
    /// <summary>Classification of a caller-validated object in the current world.</summary>
    public enum VariantKind
    {
        /// <summary>The identity cannot be determined at this boundary.</summary>
        Unknown,
        /// <summary>No registered variant owns this instance.</summary>
        Original,
        /// <summary>Recruitment has been marked but has not finished.</summary>
        Pending,
        /// <summary>The object belongs to a variant.</summary>
        Variant
    }

    /// <summary>Shared classification of exact objects. Supply the one-based ID and nonzero GlobalId
    /// from the same current object. These methods do not validate native pointers or object lifetime.
    /// Recheck before mutation. A missing registration for a whole object family requires no world lookup.</summary>
    public static class VariantIdentity
    {
        /// <summary>Any-thread snapshot for presentation. Use LiveUnit for simulation decisions.</summary>
        public static VariantKind Unit(int id, uint globalId, out UnitIdentitySnapshot identity)
        {
            identity = default;
            if (id <= 0 || globalId == 0) return VariantKind.Unknown;
            var runtime = UnitIdentityRuntime.Instance;
            if (runtime.Catalog.Length == 0) return VariantKind.Original;
            if (!runtime.IsCurrentWorldReady) return VariantKind.Unknown;
            if (UnitCatalog.TryGet(id, globalId, out identity))
                return identity.IsPendingRecruitment ? VariantKind.Pending : VariantKind.Variant;
            return runtime.IsCurrentWorldReady ? VariantKind.Original : VariantKind.Unknown;
        }

        /// <summary>Simulation only, under the engine monitor. An unverified mark never becomes Original.</summary>
        public static VariantKind LiveUnit(int id, uint globalId, out UnitIdentitySnapshot identity)
        {
            identity = default;
            var runtime = UnitIdentityRuntime.Instance;
            if (runtime.Catalog.Length != 0 && !runtime.CanReadLive) return VariantKind.Unknown;
            VariantKind kind = Unit(id, globalId, out identity);
            if (kind == VariantKind.Unknown || kind == VariantKind.Original) return kind;
            if (!UnitCatalog.TryGetLive(id, globalId, out identity)) return VariantKind.Unknown;
            return identity.IsPendingRecruitment ? VariantKind.Pending : VariantKind.Variant;
        }

        /// <summary>Current published building mark. Any thread. For a build in progress use the
        /// order identity until the mark is committed. Never infer the order from a local UI selection.</summary>
        public static VariantKind Building(int id, uint globalId, out BuildingVariantMark mark)
        {
            mark = default;
            if (id <= 0 || globalId == 0) return VariantKind.Unknown;
            if (BuildingVariants.Entries.Count == 0) return VariantKind.Original;
            if (BuildingVariants.Current.TryGet(id, globalId, out mark)) return VariantKind.Variant;
            return BuildingVariants.WorldReady ? VariantKind.Original : VariantKind.Unknown;
        }

        /// <summary>True only for a confirmed original building.</summary>
        public static bool IsOriginalBuilding(int id, uint globalId) => Building(id, globalId, out _) == VariantKind.Original;

        /// <summary>Simulation only. True only for a confirmed original unit.</summary>
        public static bool IsOriginalUnit(int id, uint globalId) => LiveUnit(id, globalId, out _) == VariantKind.Original;
    }
}
