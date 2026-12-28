# Changelog

## Unreleased

### Multiplayer save loading in 0.127.5

- Fix multiplayer loads that could time out while waiting for saved Lord data after returning to the lobby.
- Prevent Ready or Play from starting the lobby map while a save is being checked. A rejected Coop start now leaves both players in the lobby.
- Log what the client is waiting for when save preparation stalls. Lobby button handlers now run before validation, launch checks and the Coop transition.

### Workshop bootstrap in 0.127.4

- Include long-path file access in standalone Workshop bootstraps so their language selection works without APIShared installed.

### Runtime file paths in 0.127.3

- Save and reload settings and presets in long profile paths. Preserve the original if a backup fails and support long paths for runtime files and Workshop operations.

### Launch admission and delivery isolation in 0.127.1

- Validate the effective start command and pass launch guards before freezing or broadcasting a Coop launch.
- Preserve custom Tanner delivery through the original stockpile entry if other worker sites fail. Receipt availability still fails closed.

### Shared game operations in 0.127.0

- Share lobby update, button, AI settings and skirmish launch hooks across mods and built-in services.
- Provide ordered placement, editor, camera, HUD and engine wrappers and shared managed edits.
- Own Tanner delivery for registered alternative production routes. Retain the previous external handshake for older plugins.

### Movement timing in 0.126.0

- Own the movement deadline once. Pathfinding registers its native preparation through MovementCadence.TryRegisterPreparation. Run speed effects apply after preparation.

### Production speed in 0.125.0

- Add opt-in ProductionSpeed for ten active building clocks and include elapsed progress in multiplayer checksums.

### Disease duration in 0.124.0

- DiseaseDuration scales the active lifetime threshold of attributed plague clouds. GameplayEffects.TryRegisterDiseaseDuration supplies one permanent rule and vanilla exemptions. Update ExtraFeatures to 1.0.148 before enabling this effect.

### Firefighting in 0.123.0

- FireProtection scales the cooldown assigned to each burning building extinguished by a fireman. Existing cooldowns continue normally.

### Ground fire in 0.122.0

- FireSpread controls the share of eligible neighbor attempts retained per source player. Ignition and damage remain separate.

### Killing pits in 0.121.0

- Allow outgoing trap effects to select the victim at contact with the Opponent filter. The existing hit adapter and archive format remain in use.

### AI procurement diagnostics in 0.120.1

- Identify unavailable materials in AI payments. Warnings and errors share a ten-minute cooldown per AI player.

### Running in 0.120.0

- Add RunSpeedBonus for active unit movement, including the native speculative step and interpolation interval.

### Ranged aim in 0.119.0

- Add RangedAccuracy and GroundAimScatter for the native elevation roll and ground aim offsets. Both keep the original random draws.

### Direct AI supplies in 0.118.1

- Use existing stock first and charge missing materials at the current market price within the purchase. Release the charge on failure. No new pending orders or storage slots are needed.

### Direct gate damage in 0.118.0

- DrawbridgeProtection and DamageModifiers now share the direct building hit. Protection alone requires no managed damage callbacks.

### AI procurement in 0.117.0

- Offer mod goods for purchase and request missing native goods during real AI payments. See [purchase costs](docs/PURCHASE_COSTS.md).

### Stealth detection in 0.116.0

- [DetectionRange](docs/EFFECTS.md#stealth-detection) scales each eligible observer's reach against assassins and Bedouin ambushers.

### Melee attack rate in 0.115.0

- [MeleeAttackRate](docs/EFFECTS.md#melee-attack-rate) schedules ordinary contact strikes on the native unit clock. Each strike uses the existing damage path.

### Ranged attack cycles in 0.114.0

- Combine a [cycle multiplier](docs/EFFECTS.md#ranged-attack-frame-interval) with individual reload, aim and firing factors before rounding. Includes Arabian slingers.

### Ranged firing steps in 0.113.0

- Apply [ranged firing intervals](docs/EFFECTS.md#ranged-attack-frame-interval) per unit, owner, variant or category. Projectiles already in flight keep their trajectory.

### Physical payments in 0.114.0

- Charge stored goods for synchronized native orders even when the game processes them outside a mod tick. Keep the public inventory permissions unchanged.

### Stockpile sectors in 0.112.0

- Include ordinary stockpile claims and markers in multiplayer saves and synchronized storage repair alongside workshop deliveries. Reject incompatible building identities or native goods before publishing a repair.

### Demolisher shields in 0.111.0

- Adjust [shield capacity](docs/EFFECTS.md#demolisher-shields) and display its remaining share across saves and multiplayer repair.

### Purchase goods in 0.110.0

- Discover registered virtual goods and native storage goods automatically for [building and unit prices](docs/PURCHASE_COSTS.md). Use a stable key from another mod without changing the supplier. Virtual purchases leave the supplier's operation sequence intact.

### Bedouin healing in 0.109.0

- Apply separate multipliers to the healer and the patient in the [same pulse](docs/EFFECTS.md#bedouin-healing).

### Siege ammunition in 0.108.0

- Apply stone price and ammunition multipliers at reload. See [siege ammunition](docs/EFFECTS.md#siege-ammunition).

### Player costs and inventory payments in 0.107.0

- Set construction materials or recruitment goods with `PurchaseCosts.TryRegister`. Owners can allow other mods to spend registered inventory goods. See [purchase prices](docs/PURCHASE_COSTS.md).
- Add material filters for construction and good filters for recruitment. Native recruitment gold keeps its existing API.

### Recruitment prices in 0.106.0

- Register permanent gold rules per payer, troop type and variant with `RecruitmentGold.TryRegister`. Recruitment effects multiply the resulting price. Preview, quantity limits, admission and payment share the calculation without temporarily changing the player's balance.
- Use `VariantOrders.TryQuoteRecruitment` and `TryPurchaseRecruitment` for native purchases with a known variant. Existing producer-paid orders retain their contract. See [Recruitment prices](docs/EFFECTS.md#recruitment-prices).

### Local troop marks in 0.105.0

- Mods can use `MarkedUnitSelectionAPI.TryFilterMarkedGroup` to remove or keep one player's marked troop type without issuing orders. See [Filtering local unit marks](docs/THIRD_PARTY_GUIDE.md#filtering-local-unit-marks).

### Ladders for more foot soldiers in 0.104.0

- Add `LadderClimbers.TryAllowType` to let further audited foot soldiers and laddermen use ladders. They show their walking pictures, or your own climbing pictures through `LadderClimbers.GetClimbPicture`, and fall correctly when the ladder is removed.
- Add `UnitPictures` to draw own unit graphics while a state applies, for example climbing. See [Unit pictures by state](docs/PAINT.md#unit-pictures-by-state).
- Add `UnitVariantValues.CanClimbLadders` to allow or forbid ladders for one troop variant.
- Add `UnitPathTraits.CanUnitUseConnection` and a `LadderGeometry.TryGetLeg` overload that answer for one live unit.
- Arabian archers, slaves and Assassins that climb through `PathfindingAs` no longer stay standing after a fall from a ladder.

### Workshop updates in 0.102.6.1

- Explain when repeated Script Extender installation failures leave Workshop updates pending and how to resume updates safely.

### Multiplayer compatibility in 0.102.6

- Allow multiplayer maps to start with the older standalone Extended Data mod by requesting lobby reports only from the active provider.

### Horse reservations in 0.102.5

- Prevent two consecutive reservations from claiming the last horse before the game updates the stable counter.

### Tooltip sizing in 0.102.4

- Keep tooltip text at the correct size when reopening the lord overview settings after resolution changes.

### Settings search in 0.102.3

- Find settings whose titles and tooltips use indexed translations, including Pathfinding and Spectator.

### AI market initialization in 0.102.2

- Keep AI market observations available when the sell policy loads at a different memory address. Prepare the four market entries before installing the inline policy. All entry length and ownership checks remain active.

### Compatibility fixes in 0.102.1

- Avoid duplicate trail controls and save handlers when an older modpack still supplies ExtendedData.
- Keep older Pathfinding command checks compatible and respect command cancellation by other mods.

### Shared native function entries in 0.102.0

- Mods can share an audited entry with ordered callbacks, vetoes, result edits,
  reverse cleanup and coordinated group activation. See [supported signatures and diagnostics](docs/NATIVE_SITES.md#shared-function-entries).

### Siege-task list adjustments in 0.100.3

- `AiGlobalTaskEvents.TryRegisterAdjustment` lets a mod extend the AI's freshly built siege-task lists after the native builder and before every observer, on the simulation thread. Observers and the original builder are unchanged. See [AI military observations](docs/AI_MILITARY.md).

### Tile refresh edge adjustments in 0.100.3

- `TileRefreshBroker.TryRegisterEdgeAdjustment` lets a mod correct the direction bytes of a refreshed 3x3 tile area. Adjustments run before every observer, ordered among themselves like observers, under the same engine-monitor contract; observers are unchanged. A refresh started inside an observer still receives its edge adjustments. See [Adjusting refreshed path edges](docs/PATHFINDING_RULES.md#adjusting-refreshed-path-edges).

### Trail Maker and custom Coop Trails in 0.100.2

- Resetting to personal settings keeps locked mission defaults and host values consistent with the preview and test launch.
- Repeated selection of the same read-only Coop mission reuses its settings. Changing the package, mission or lobby and leaving customization invalidate that selection.
- A failed Coop setup or launch broadcast keeps the host in the lobby for another attempt.

### Save capture in 0.100.1

- Reuse the registration list identity while delivering a frozen save. A newly registered in-scope required record still invalidates the save. Existing readers, writer callbacks and archive formats are unchanged.
- Document how to preserve progress and reservations in [active simulation work](docs/SAVE_DATA.md#capturing-active-simulation-work).

### Singleplayer input timing

- When a regular tick becomes due before the simulation starts processing a click,
  Unity can now display the resulting picture within the configured late update
  window. Previously the wait could time out even with a picture ready.
- If a requested picture buffer becomes unavailable, only regular ticks are retried.
  An early input request can no longer add an extra simulation step in this case.
