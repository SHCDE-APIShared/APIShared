# Crusader DE Tweaker and temporary values

Comparison against the local 2.12.3 sources (PluginInfo.cs), 25 December 2026.
Start with CONFIGURATION_GUIDE.md, then check Config/BepInEx, Config/Toml,
Config/Core and Config/DamageMatrix. File names below refer to that tree.
[Live values](EFFECTS.md#live-values) describes activation, timing and limits.
The comparison does not imply that installing both mods automatically migrates
their rules. Avoid running two independent writers for the same quantity.

## Units, buildings and damage

UnitPropertyRegistry and StructurePropertyRegistry enumerate TOML handlers.
ConfigLoader separately reads MaxCount. The BepInEx multipliers and damage
matrices can also affect the same quantity.

| Configuration | Effective implementation | APIShared and remaining limits |
|---|---|---|
| Unit Health, health multiplier, structure health | HealthProperty, StructureHealthProperty, HealthMultiplierHandler and UnitTransitionDispatcher handle creation and transitions | Health service plus MaximumHealth. Use the actual unit or building generation. |
| ShieldHealth | ShieldHealthProperty, separate pool | [MaximumShieldHealth](EFFECTS.md#demolisher-shields) preserves the remaining fraction across changes, independently of body HP. |
| Speed | SpeedProperty sets the type table. EngineerSpeedPatch also changes task constants | UnitVariantValues.Speed then MovementSpeed at tile entry, including existing units. |
| Running, RunStrength, Knight, Arab Horseman, Bedouin Camel Lancer and Heavy Camel run bonuses | RunningPatch and four RunSpeedBonusProperty handlers | RunSpeedBonus scales active strengths 1 through 4 at movement reads. Running policy, task state and animations remain native. MovementSpeed scales the base period. |
| AttackRange, EngageRange | UnitRangeProperties, EngageDistancePatch and EngineRangePatch coordinate acquisition and flight | UnitVariantValues.AttackRange for permanent variants. Temporary acquisition and in-flight ballistics would need coordinated snapshots. |
| Unit GoldCost | GoldCostProperty calls SetUnitGoldCost | UnitVariantValues.RecruitGold and RecruitmentGold at local troop admission and payment. See the UI and late-variant limits in the guide. |
| WeaponType, ArmorType, RequiresHorse | ResourceTypeProperties, StableTracking and recruit checks | Variant goods, RecruitmentMaterialUi, RecruitmentAvailability and GameActionEvents cover parts. Item identities and horse reservations are discrete. |
| GoodYieldMultiplier | GoodYield scales Pre input with thousandth remainders. MillerFlourPatch or APISharedMillerOutput handles flour | WorkerProductionModifiers plus Production before the shared credit calculation, including actual flour output. Avoid duplicate remainder handling. |
| Structure GoldCost, WoodCost, StoneCost, IronCost, PitchCost, low/high wall multipliers | StructureCostProperties and WallCostConfig | ConstructionCostModifiers covers permanent pricing. Temporary prices need consistent validation, previews, actual placement and refunds. |
| HousingPopulationSpace | StructureHousingPopulationSpaceProperty changes defaults | Existing housing occupancy and capacity reconciliation remain separate. |
| Unit and structure MaxCount | UnitCapHandler, BuildingCapHandler, MakeTroopRecruitHook or APISharedGameActionAdapter, lobby overrides | RecruitmentRequestPolicy, RecruitmentAvailability, GameActionEvents and placement validation help admission. Lowering a cap does not define the fate of existing or reserved objects. |
| Melee and ranged damage taken, melee, ranged, ballista and siege projectile matrices | MeleeDamageMultiplierHandler, RangedDamageMultiplierHandler, matrix loaders, SiegeProjectilePatch | DamageFor(Melee/Projectile) and ordinary Incoming/Outgoing. Permanent matrix cells still determine eligibility and special sentinels. |
| BuildingDamage, FortificationDamage, WallDamage, global, wall, tower, civil, demolisher and sapper multipliers | StructureDamagePatch and StructureDamageMultiplierHandler | DamageFor(BuildingDirect/BuildingArea) for reported contacts. Walls represented by tiles and unattributed area hits lack a general attacker filter. |
| Unit and building fire multipliers and matrices, DiseaseDamage1..3 and disease multiplier | FireAndHealMultipliersConfig, fire matrix loaders and LoadGameGlobals | DamageFor(Fire/Disease) with unit or building selectors. Independent fire resets still apply. |
| KillingPitDamage, Eunuch area matrix | KillingPitDamageProperty and EunuchAoeDamageMatrixLoader | DamageFor(Trap) uses the configured damage for identified pits. Outgoing Opponent filters select victim types or categories. No separate Eunuch family. Extreme and Collapse are additional APIShared contact kinds. |
| Bedouin heal multiplier and heal matrix | BedouinHealMatrixLoader | [HealingGiven and HealingReceived](EFFECTS.md#bedouin-healing) apply to the live healer and patient on the Extender pulse. |

## GameplaySettings and other inputs

ConfigLoader.ApplyAllGlobalConfigs runs through map start/load subscriptions
registered by GlobalConfigSystem. A generated field alone does not establish a write.

| Configuration | Implementation and scope | Shared service or limitation |
|---|---|---|
| SiegeEngineRestockStoneAmount, SiegeEngineRestockStoneCost, SiegeEngineInitialStoneAmount | LoadGameGlobals writes three catapult constants | [SiegeAmmoCost and SiegeAmmoAmount](EFFECTS.md#siege-ammunition) cover refill. Initial ammunition is a spawn-time value, outside reload. |
| StealthDetectionRange, StealthTransparencyThreshold | LoadGameGlobals writes global assassin values | DetectionRange scales eligible observers before the shared minimum. No global rewrites or independent transparency override. |
| StablesHorseRegenTickTarget, StablesHorsesCap | Global tick and capacity fields | Existing reservations and limited horse slots preclude arbitrary scaling. |
| GateHouseCloseDistance, GateHouseReOpenDistance | Loader reads current values and avoids unsafe setters | No effective distance override in this path. |
| PathfindingMaxTilesConstraint | Global search constraint | Route costs change path preference. Search capacity and movement rate are separate. |
| FoodConsumptionTickThreshold, FoodConsumptionRate | Global timing and player API rate | Ration food registration does not change the consumption clock. |
| PeasantRespawnTickTargetValue, PeasantRespawnTickResetValue, CampPeasantsCap | LoadPeasantSpawning writes global constants | No per-player timer or retroactive queue rule. |
| UnitLimit, BuildingLimit | UnitLimit and BuildingLimit write shared limits | Shared table capacities and per-player admission must stay consistent. |
| Trade Prices BuyPrice/SellPrice | LoadTradePrices sets and reads back packed base prices | MarketPriceModifiers and MarketPriceEvents provide the permanent layer. [MarketPrice](MARKET_PRICE_MODIFIERS.md#temporary-market-lots) filters the player, good and direction for trades without changing ally valuation. |
| Auto Trade Enabled, BuyLevel, SellLevel | AutoTrade.Apply configures thresholds outside multiplayer | Local policy, separate from synchronized market prices. |
| Apothecary Healing Enabled, NeedsWorker, RadiusTiles, IntervalTicks, HealHitPoints, HealPercent, OutOfCombatTicks | ApothecaryHealing controls periodic selection and healing | Consumer owns timing, eligibility and healing. |
| BetterHealers, FasterPeasants, ImprovedArabSwordsman, ImprovedFletchers, ImprovedLadderman, ImprovedSpearman, NerfEunuchs, RebalancedHorseArchers, UncappedPeasants | LoadPlayerOptions enables true flags and raises AdvancedOptionsEnabled and AdvancedSkirmishOptionsEnabled | Bundled gameplay switches cannot be reversed with scalar multiplication. |
| NoKnockdownWalls, GlobalImprovedSiegeBehaviour, GlobalMoreAggressiveSiegeBehaviour and AllBuildingsAvailable, AllUnitsAllowed, AllTradeGoodsAllowed, AllProductionGoodsAllowed | True-only global and map-rule overrides | Boolean policy and permissions remain with the mod. |
| TeamColors and skirmish starting troops by mode | TeamColors and SkirmishStartingTroops | Presentation and one-time spawn lists have no ongoing scalar. |
| DebugLogging, GameActionHook and lobby config synchronization | BepInExConfigManager, APISharedGameActionAdapter and ConfigSyncManager | Diagnostics, integration and authority choices stay with the consumer. |
| Tax income | No corresponding property in these Tweaker registries or global loader | Additional TaxIncome adapter at monthly settlement. |
