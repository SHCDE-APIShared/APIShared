using APIShared.Economy;
using SHCDESE.Interop;

namespace APIShared.Modifiers
{
    /// <summary>Shared starting sets. Logical variants join only through explicit TryAssign
    /// calls. All built-in assignments have minimum priority and can be overridden.</summary>
    public static class EffectCategories
    {
        /// <summary>Unit group for Infantry.</summary>
        public static readonly EffectKey Infantry = new EffectKey("APIShared", "category/Infantry");
        /// <summary>Unit group for Cavalry.</summary>
        public static readonly EffectKey Cavalry = new EffectKey("APIShared", "category/Cavalry");
        /// <summary>Unit group for European.</summary>
        public static readonly EffectKey European = new EffectKey("APIShared", "category/European");
        /// <summary>Unit group for Arabian.</summary>
        public static readonly EffectKey Arabian = new EffectKey("APIShared", "category/Arabian");
        /// <summary>Unit group for Bedouin.</summary>
        public static readonly EffectKey Bedouin = new EffectKey("APIShared", "category/Bedouin");
        /// <summary>Unit group for SiegeEngines.</summary>
        public static readonly EffectKey SiegeEngines = new EffectKey("APIShared", "category/SiegeEngines");
        /// <summary>Unit group for Lords.</summary>
        public static readonly EffectKey Lords = new EffectKey("APIShared", "category/Lords");
        /// <summary>Unit group for Healers.</summary>
        public static readonly EffectKey Healers = new EffectKey("APIShared", "category/Healers");
        /// <summary>Unit group for Civilians.</summary>
        public static readonly EffectKey Civilians = new EffectKey("APIShared", "category/Civilians");
        /// <summary>Unit group for Workers.</summary>
        public static readonly EffectKey Workers = new EffectKey("APIShared", "category/Workers");
        /// <summary>Building group for Farms.</summary>
        public static readonly EffectKey Farms = new EffectKey("APIShared", "category/Farms");
        /// <summary>Building group for FoodProduction.</summary>
        public static readonly EffectKey FoodProduction = new EffectKey("APIShared", "category/FoodProduction");
        /// <summary>Building group for EquipmentProduction.</summary>
        public static readonly EffectKey EquipmentProduction = new EffectKey("APIShared", "category/EquipmentProduction");
        /// <summary>Building group for Towers.</summary>
        public static readonly EffectKey Towers = new EffectKey("APIShared", "category/Towers");
        /// <summary>Building group for Housing.</summary>
        public static readonly EffectKey Housing = new EffectKey("APIShared", "category/Housing");
        /// <summary>Building group for Religion.</summary>
        public static readonly EffectKey Religion = new EffectKey("APIShared", "category/Religion");
        /// <summary>Building group for Military.</summary>
        public static readonly EffectKey Military = new EffectKey("APIShared", "category/Military");
        /// <summary>Building group for Economy.</summary>
        public static readonly EffectKey Economy = new EffectKey("APIShared", "category/Economy");
        /// <summary>Building group for Defenses.</summary>
        public static readonly EffectKey Defenses = new EffectKey("APIShared", "category/Defenses");
        /// <summary>Good group for Food.</summary>
        public static readonly EffectKey Food = new EffectKey("APIShared", "category/Food");
        /// <summary>Good group for Materials.</summary>
        public static readonly EffectKey Materials = new EffectKey("APIShared", "category/Materials");
        /// <summary>Good group for Weapons.</summary>
        public static readonly EffectKey Weapons = new EffectKey("APIShared", "category/Weapons");
        /// <summary>Good group for Armor.</summary>
        public static readonly EffectKey Armor = new EffectKey("APIShared", "category/Armor");
        /// <summary>Good group for RawGoods.</summary>
        public static readonly EffectKey RawGoods = new EffectKey("APIShared", "category/RawGoods");
        /// <summary>Good group for ProcessedGoods.</summary>
        public static readonly EffectKey ProcessedGoods = new EffectKey("APIShared", "category/ProcessedGoods");

        internal static void Register(EffectCatalog catalog, EffectKey writer)
        {
            void Add(EffectKey category, params EffectKey[] types)
            {
                catalog.TryRegisterCategory(category, true);
                foreach (var type in types) catalog.TryAssign(writer, category, type, true, int.MinValue);
            }
            Add(Infantry,
                GameEffects.Unit(eChimps.CHIMP_TYPE_SPEARMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_PIKEMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_MACEMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_SWORDSMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_MONK),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_SLAVE),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_ASSASIN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_SWORDSMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_EUNUCH),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_SAPPER));
            Add(Cavalry,
                GameEffects.Unit(eChimps.CHIMP_TYPE_KNIGHT),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_HORSEMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_CAMEL_LANCER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_HEAVY_CAMEL));
            Add(European,
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARCHER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_XBOWMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_SPEARMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_PIKEMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_MACEMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_SWORDSMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_KNIGHT));
            Add(Arabian,
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_BOW),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_SLAVE),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_SLINGER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_ASSASIN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_HORSEMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_SWORDSMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_GRENADIER));
            Add(Bedouin,
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_CAMEL_LANCER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_HEALER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_EUNUCH),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_AMBUSHER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_SKIRMISHER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_HEAVY_CAMEL),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_SAPPER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_DEMOLISHER));
            Add(SiegeEngines,
                GameEffects.Unit(eChimps.CHIMP_TYPE_CATAPULT),
                GameEffects.Unit(eChimps.CHIMP_TYPE_TREBUCHET),
                GameEffects.Unit(eChimps.CHIMP_TYPE_MANGONEL),
                GameEffects.Unit(eChimps.CHIMP_TYPE_SIEGE_TOWER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BATTERING_RAM),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BALLISTA),
                GameEffects.Unit(eChimps.CHIMP_TYPE_ARAB_BALLISTA));
            Add(Lords,
                GameEffects.Unit(eChimps.CHIMP_TYPE_LORD));
            Add(Healers,
                GameEffects.Unit(eChimps.CHIMP_TYPE_HEALER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_HEALER));
            Add(Civilians,
                GameEffects.Unit(eChimps.CHIMP_TYPE_PEASANT),
                GameEffects.Unit(eChimps.CHIMP_TYPE_PRIEST),
                GameEffects.Unit(eChimps.CHIMP_TYPE_HEALER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_DRUNKARD),
                GameEffects.Unit(eChimps.CHIMP_TYPE_INNKEEPER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_FIREMAN),
                GameEffects.Unit(eChimps.CHIMP_TYPE_LADY),
                GameEffects.Unit(eChimps.CHIMP_TYPE_JESTER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_MOTHER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_CHILD),
                GameEffects.Unit(eChimps.CHIMP_TYPE_JUGGLER),
                GameEffects.Unit(eChimps.CHIMP_TYPE_FIREEATER));
            Add(Workers);
            foreach (var worker in WorkerProductionModifiers.SupportedWorkers)
            {
                catalog.TryAssign(writer, Workers, GameEffects.Unit(worker), true, int.MinValue);
                catalog.TryAssign(writer, Civilians, GameEffects.Unit(worker), true, int.MinValue);
            }
            Add(Farms,
                GameEffects.Building(eStructs.STRUCT_WHEATFARM),
                GameEffects.Building(eStructs.STRUCT_HOPSFARM),
                GameEffects.Building(eStructs.STRUCT_APPLEFARM),
                GameEffects.Building(eStructs.STRUCT_CATTLEFARM));
            Add(FoodProduction,
                GameEffects.Building(eStructs.STRUCT_WHEATFARM),
                GameEffects.Building(eStructs.STRUCT_APPLEFARM),
                GameEffects.Building(eStructs.STRUCT_CATTLEFARM),
                GameEffects.Building(eStructs.STRUCT_HUNTERS_HUT),
                GameEffects.Building(eStructs.STRUCT_MILL),
                GameEffects.Building(eStructs.STRUCT_BAKERS_WORKSHOP));
            Add(EquipmentProduction,
                GameEffects.Building(eStructs.STRUCT_FLETCHERS_WORKSHOP),
                GameEffects.Building(eStructs.STRUCT_BLACKSMITHS_WORKSHOP),
                GameEffects.Building(eStructs.STRUCT_POLETURNERS_WORKSHOP),
                GameEffects.Building(eStructs.STRUCT_ARMOURERS_WORKSHOP),
                GameEffects.Building(eStructs.STRUCT_TANNERS_WORKSHOP));
            Add(Towers,
                GameEffects.Building(eStructs.STRUCT_TOWER1),
                GameEffects.Building(eStructs.STRUCT_TOWER2),
                GameEffects.Building(eStructs.STRUCT_TOWER3),
                GameEffects.Building(eStructs.STRUCT_TOWER4),
                GameEffects.Building(eStructs.STRUCT_TOWER5));
            Add(Housing,
                GameEffects.Building(eStructs.STRUCT_HOVEL));
            Add(Religion,
                GameEffects.Building(eStructs.STRUCT_CHURCH1),
                GameEffects.Building(eStructs.STRUCT_CHURCH2),
                GameEffects.Building(eStructs.STRUCT_CHURCH3));
            Add(Military,
                GameEffects.Building(eStructs.STRUCT_BARRACKS_WOOD),
                GameEffects.Building(eStructs.STRUCT_BARRACKS_STONE),
                GameEffects.Building(eStructs.STRUCT_OUTPOST_ARAB),
                GameEffects.Building(eStructs.STRUCT_OUTPOST_BEDOUIN),
                GameEffects.Building(eStructs.STRUCT_ENGINEERS_GUILD),
                GameEffects.Building(eStructs.STRUCT_TUNNELLERS_GUILD),
                GameEffects.Building(eStructs.STRUCT_STABLES),
                GameEffects.Building(eStructs.STRUCT_ARMOURY));
            Add(Economy,
                GameEffects.Building(eStructs.STRUCT_WOODCUTTERS_HUT),
                GameEffects.Building(eStructs.STRUCT_IRON_MINE),
                GameEffects.Building(eStructs.STRUCT_PITCH_DIGGER),
                GameEffects.Building(eStructs.STRUCT_QUARRY),
                GameEffects.Building(eStructs.STRUCT_BREWERS_WORKSHOP),
                GameEffects.Building(eStructs.STRUCT_TRADEPOST),
                GameEffects.Building(eStructs.STRUCT_WHEATFARM),
                GameEffects.Building(eStructs.STRUCT_HOPSFARM),
                GameEffects.Building(eStructs.STRUCT_APPLEFARM),
                GameEffects.Building(eStructs.STRUCT_CATTLEFARM),
                GameEffects.Building(eStructs.STRUCT_HUNTERS_HUT),
                GameEffects.Building(eStructs.STRUCT_MILL),
                GameEffects.Building(eStructs.STRUCT_BAKERS_WORKSHOP),
                GameEffects.Building(eStructs.STRUCT_FLETCHERS_WORKSHOP),
                GameEffects.Building(eStructs.STRUCT_BLACKSMITHS_WORKSHOP),
                GameEffects.Building(eStructs.STRUCT_POLETURNERS_WORKSHOP),
                GameEffects.Building(eStructs.STRUCT_ARMOURERS_WORKSHOP),
                GameEffects.Building(eStructs.STRUCT_TANNERS_WORKSHOP));
            Add(Defenses,
                GameEffects.Building(eStructs.STRUCT_TOWER1),
                GameEffects.Building(eStructs.STRUCT_TOWER2),
                GameEffects.Building(eStructs.STRUCT_TOWER3),
                GameEffects.Building(eStructs.STRUCT_TOWER4),
                GameEffects.Building(eStructs.STRUCT_TOWER5),
                GameEffects.Building(eStructs.STRUCT_GATE_MAIN),
                GameEffects.Building(eStructs.STRUCT_GATE_INNER),
                GameEffects.Building(eStructs.STRUCT_GATE_WOOD),
                GameEffects.Building(eStructs.STRUCT_KILLING_PIT));
            Add(Food,
                GameEffects.Good(eGoods.STORED_FOOD_BREAD),
                GameEffects.Good(eGoods.STORED_FOOD_CHEESE),
                GameEffects.Good(eGoods.STORED_FOOD_MEAT),
                GameEffects.Good(eGoods.STORED_FOOD_FRUIT));
            Add(Materials,
                GameEffects.Good(eGoods.STORED_WOOD_PLANKS),
                GameEffects.Good(eGoods.STORED_STONE_BLOCKS),
                GameEffects.Good(eGoods.STORED_IRON_INGOTS),
                GameEffects.Good(eGoods.STORED_PITCH_RAW));
            Add(Weapons,
                GameEffects.Good(eGoods.STORED_BOWS),
                GameEffects.Good(eGoods.STORED_CROSSBOWS),
                GameEffects.Good(eGoods.STORED_SPEARS),
                GameEffects.Good(eGoods.STORED_PIKES),
                GameEffects.Good(eGoods.STORED_MACES),
                GameEffects.Good(eGoods.STORED_SWORDS));
            Add(Armor,
                GameEffects.Good(eGoods.STORED_LEATHER_ARMOUR),
                GameEffects.Good(eGoods.STORED_METAL_ARMOUR));
            Add(RawGoods,
                GameEffects.Good(eGoods.STORED_WOOD_LOGS),
                GameEffects.Good(eGoods.STORED_RAW_HOPS),
                GameEffects.Good(eGoods.STORED_STONE_BLOCKS),
                GameEffects.Good(eGoods.STORED_COW_HIDES),
                GameEffects.Good(eGoods.STORED_IRON_INGOTS),
                GameEffects.Good(eGoods.STORED_PITCH_RAW),
                GameEffects.Good(eGoods.STORED_RAW_WHEAT));
            Add(ProcessedGoods,
                GameEffects.Good(eGoods.STORED_WOOD_PLANKS),
                GameEffects.Good(eGoods.STORED_FLOUR),
                GameEffects.Good(eGoods.STORED_FOOD_BREAD),
                GameEffects.Good(eGoods.STORED_FOOD_ALE),
                GameEffects.Good(eGoods.STORED_PITCH_REFINED));
        }
    }
}
