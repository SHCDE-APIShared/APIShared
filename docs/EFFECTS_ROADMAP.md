# Runtime effects roadmap

Working plan for #52. Update the scope, dependencies, evidence and remaining risks
after each experiment. A candidate here is not a public commitment. The contract
for released behavior lives in [EFFECTS](EFFECTS.md). Track the source comparison
in [TWEAKER_VALUES](TWEAKER_VALUES.md).

## Invariants and review gates

1. Identify the owner of the permanent rule and all places reading, showing,
   checking, consuming or refunding the value. Trace native callers and the
   installed Extender and Fixes paths before committing to an adapter.
2. Keep one authority for each calculation. Resolve the real payer, producer or
   recipient, logical variant and generation. Never infer ownership from selection.
   Compose nonnegative temporary factors exactly and round once at the native
   boundary. Document bounds, zeros, accumulated fractions and snapshot timing.
3. Mods determine duration, conditions and synchronized commands. Keep queries
   side-effect free. Registration order must not affect peer results. Preserve
   existing API signatures, save readers and dormant behavior. Check missing
   providers in SP and strict repair in MP.
4. For each stage run focused regressions, API compatibility and documentation
   checks. Test relevant live transactions, save/load, restart, editor and two-peer
   repair. Coordinate builds and host/client reservations through Tests.ps1.
   Record which layers were actually exercised. Separate calculations from real
   transactions and visual checks.

## 1. Shared foundations (implemented and verified)

- Provide a read-only breakdown per subject and value. Include source and instance,
  permanent input, optional original input, exact combined factor, calculated and
  observed output. Support registered providers and explicit transaction inputs.
  Return unavailable for unknown baselines. Keep reads off hot paths.
- Add typed context filters for goods, materials, manufactured output, trading
  direction, recruitment site and combat opponent. Intersect with existing
  owner/type/category selectors. Missing context never broadens a match.
  Persist filters, preserve old records and reject malformed input. Use attacker
  identity frozen at launch for defenses. Preserve existing projectile timing.
- Publish documented common unit, building and goods sets. Keep logical variants
  independent with explicit category opt-in and deterministic overrides.
- Apply, update and remove multiple instances atomically under one provider.
  Validate all members first and publish once. Keep per-instance IDs and binding
  rules across restore. Test rejection, reentrancy, overlapping groups, stale
  identities, private state and unchanged snapshots on failure.
- Exit when providers can explain values without duplicating arithmetic, selectors
  survive save and repair, and observers cannot see a half-applied group. The
  separate UnitCosts work owns permanent recruitment prices and menu integration.

### Decisions for stage 1

- Grouping is a write operation scoped to a single definition. Keep normal
  instance IDs for inspection, save, update and expiry. A mod that controls
  several durations can end any subset together. Avoid a second lifetime or
  persistent group identity that would need reconciliation on restore.
- Maximum HP has a live reader. For transaction values use the permanent input
  at the decision point. A scalar breakdown cannot predict inventory credits,
  a movement delay, a rescue decision or the next month's tax base.
- Output mapping only covers unambiguous production roles. Leave ambiguous
  workshops and replacement products unfiltered until the final good is known.
  A site condition needs an explicit recruiting site on every pricing path.
  Keep ordinary quotes site-independent until admission, display and debit agree.
- Old saves without context keep the existing wire format. Context-bearing
  entries require EFF2-capable readers. Include mixed old and new records in
  future migration tests and use the same release on both peers.

## 2. Transactions and resources (in progress)

- Start with market buy and sell, per payer and good. Trace manual, automatic,
  AI, lot rounding and ally-transfer valuation. Exclude gifts unless explicitly
  requested. Test one item, bulk, scarcity, free goods and insufficient funds.
- Extend construction by material, structure and mapper. Coordinate placement,
  previews, repair, cancellation and demolition with ConstructionCostModifiers,
  HumanConstructionCosts and refund policies. Retain the actual payment when
  restoring or refunding a discounted object. Check walls, partial placement,
  variant buildings and both owners.
- Evaluate siege ammunition price and amount together after inventory admission.
  Verify unchanged charges on failure and no gain from repeated refunds.

### Status and coordination

- Market adapter implemented and verified. It uses a [single price per lot](MARKET_PRICE_MODIFIERS.md#temporary-market-lots)
  filtered by player, good and side. Preserve native lot arithmetic for each
  transaction family. Validate the managed goods report independently because
  its unit sale price also appears when stock is zero.
- Coordinate the construction, goods and refund work with the permanent
  BuildingCosts and UnitCosts changes. One provider should resolve the actual
  payable basket, with temporary factors applied once per line. Test native
  and custom goods separately. Check repair eligibility and partial refunds
  against actual paid quantities before advertising support.

### Ammunition decision

See [siege ammunition](EFFECTS.md#siege-ammunition) for the transaction,
fair distribution and limits. Retain the native stock and signed-word tests
when updating the DLL. Initial loads remain a separate spawn-time decision.

## 3. Combat (in progress)

[Bedouin healing](EFFECTS.md#bedouin-healing) covers healer, patient and
cap on actual pulses. [Demolisher shield capacity](EFFECTS.md#demolisher-shields)
uses a separate saved fraction and scales the native shield indicator.

- [Ranged attack cycles](EFFECTS.md#ranged-attack-frame-interval) cover six
  carriers including reload, aim and firing. Audit mounted salvos
  and siege separately. Verify range, engagement, target changes and projectile timing
  before extending coverage. Preserve already launched flights.
- [Melee strike rate](EFFECTS.md#melee-attack-rate) covers normal unit contact.
  Keep building attacks, area attacks and visual animation timing separate.
- [Concurrent healer contacts](EFFECTS.md#bedouin-healing) verified in
  EffectAcceptance.healing and MP-effects-host. Direct HP writes, including
  the Tweaker apothecary, remain separate. Only add providers that expose
  an attributable heal before the HP write.
- DetectionRange scales eligible observers before the shared stealth minimum. Separate local transparency settings remain outside simulation effects.
- Ranged aim now covers the elevation roll and ground aim offsets. Projectile-specific spread stays native.
- [RunSpeedBonus](EFFECTS.md#running) scales existing positive movement bonuses. Forced running and animation overrides stay out of scope.
- [Killing pits](EFFECTS.md#killing-pit-specialization) support outgoing victim filters. Pitch ditches stay on the fire path.
- [FireSpread](EFFECTS.md#ground-fire-spread) limits eligible ground fire attempts by recorded source player. Independent ignition paths stay native.
- [FireProtection](EFFECTS.md#firefighting) scales post-throw cooldowns. Target selection and animation stay native.
- [DiseaseDuration](EFFECTS.md#disease-duration) scales attributed cloud lifetime. Natural source-zero herds retain the permanent rule.
  Require attribution evidence before adding splash or environmental source filters.

## 4. Economy, population and popularity (candidate)

- [ProductionSpeed](EFFECTS.md#production-speed) covers ten building clocks separately from output. Check elapsed progress, input consumption,
  labor, blocked storage and worker replacement. Investigate food consumption,
  horse regeneration and peasant arrival per owner. Define zero-rate behavior,
  reservations and saved timer fractions before enabling changes.
- Assess housing, growth and source-specific signed popularity contributions
  for tax, food, religion, ale and fear. Preserve penalties under multiplication,
  reconcile occupied capacity and show the same result in reports.
- Treat hard limits, permissions, one-shot awards and AI policy as separate
  mechanisms. Revisit only when there is a coherent reversible scalar.

## 5. Presentation and integration (candidate)

- Optional localized metadata, icons, source, visibility, beneficial/adverse
  effect and consumer-supplied duration. Show the authoritative transaction
  breakdown. Avoid revealing hostile private state or driving gameplay from UI.
- Exercise multiple providers, joins, ownership transfers, missing mods,
  save upgrades and two-peer divergence. Profile idle and heavily stacked worlds
  with many units. Set performance budgets from comparable measurements before
  optimizing. Keep per-step caches bounded and invalidate on identity changes.

## Order and decision points

Work on one transaction family at a time. Start stage 2 with a read-only
buy/sell quote matrix for two owners and two goods. Compare the displayed,
authorized and actually paid amounts before connecting any multiplier.
Advance to writes only if all three use the same price or can share a provider.
If a path lacks an owner or an unambiguous quantity, record the missing evidence
and move to construction independently. Require a zero-net-gain cancellation
test before approving refund support.

Stages 3 and 4 depend on stage 1 and can proceed independently of market work.
Split cadence from range and output from production time into separate changes.
For each adapter add a worked example, an opt-in contract, a disabled-path
regression and a replayable acceptance test. Deliver transaction-specific UI
together with its calculation. Stage 5 covers cross-mod presentation.

## Evidence and decisions

Record passing and failing scenarios, change rationale and scope adjustments here.
Prior work established real monthly income, a discounted MakeTroop order, a mill
delivery and two successive automatic repairs. These runs predate package 1.

### Stage 1 verification

- The shared workspace build with full checks passed after a concurrent input
  change invalidated the first package. Core passed 1,043 tests. APIShared
  passed 2,296 with the optional friend consumer scan skipped.
  Focused cases in [EffectTests](../tests/Core.Tests/EffectTests.cs) cover
  rejection, observer visibility, reader guards, strict restore, missing
  categories, transfer, variant matching and the incoming damage cache.
- EffectAcceptance.foundations passed in isolated SP (run 234). Save and reload
  preserved both category filters. A failed removal left the group intact.
  Four calls through the installed yield wrapper at 1.25 produced five units
  using a temporary worker link. This checks fractional output and excludes
  transport. A live maximum of 25,000 was still observed when the projection
  was 50,000. The test confirmed the later projection and return to 25,000.
  The runner verified restoration of plugins and settings.
- Coordinated EffectAcceptance.prices and values passed with and without
  UnitCosts (235 and 236). The discounted slinger cost six in both the HUD
  and the actual order. The variant quote was 36 in the UnitCosts case.
- MP-mod-drift-host passed on two computers (237, paired 473, host 13/13,
  client 6/6). After each of two forced divergences both peers confirmed
  archer quotes of 20 and 44, speed 6, tax 5 and output 5 for flour versus
  4 without an output key. These checks cover restored simulation queries.
  They do not measure transport, pathing or actual purchases in MP.
- No separate editor, long-duration or per-category live sweep was run in
  this stage. Recheck relevant scenarios when adding each native adapter.

### Stage 2 market verification

- Full workspace build including the goods report passed on 25 December 2026.
  Core passed 1,044 tests. APIShared passed 2,296 with one optional scan skipped.
  A filtered private-copy market backend test crashed the desktop test host
  with thread suspension enabled. The isolated fixture now follows the AI
  market tests. All 21 selected checks passed twice after the change.
- EffectAcceptance.market passed with Fixes and 000shcdese in runs 243 and
  245. The latter also checked the managed goods report with controlled inputs
  (7/9, 7/6, 7/9 and 15/6 after expiry). At a permanent buy lot of 76, a
  half-price five-unit order failed with 37 and spent exactly 38 with 38.
  The large purchase spent 190. Manual sales used the current stock tier.
  The automatic routine bought three for 21 and sold three for 28 under a
  temporary positive trade post ID and controlled thresholds. No real-time
  wait for market construction was involved. The AI and ally checks exercised
  pricing helpers, without autonomous AI decisions or shipping gifts.
- MP-mod-drift-host passed in real multiplayer with Fixes (246, paired
  474, host 13/13, client 6/6). The client started with a different factor
  and removed the effect before the second repair. Both peers evaluated
  wood at 38 for player one and 76 for player two after each repair.
  This exercises restored multipliers on controlled inputs. No live purchase
  was issued during divergence. Both original inventories were verified.
