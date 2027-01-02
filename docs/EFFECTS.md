# Runtime value modifiers and damage

Experimental adapters for issue #52. The shared store is independent of the game.
The live adapter requires the supported native build. Check registration failures and
keep a feature disabled when its required service is unavailable.

## Registration and use

Declare APIShared as a dependency. Register on the Unity thread in LibraryLoaded,
before the first lobby. In multiplayer, every participant needs the same providers,
versions, categories and simulation inputs. Use deterministic simulation callbacks
for changes. This API does not send mod commands or make local settings authoritative.

```csharp
var key = new EffectKey(MyPlugin.Guid, "training");
if (!GameEffects.Catalog.TryRegisterEffect(key, order: 20))
    throw new InvalidOperationException("Training already registered");
if (!DamageModifiers.TryEnable(out var reason))
    throw new InvalidOperationException(reason);
GameEffects.Ready += session => {
    session.SuspendedRestored += entry => {
        if (!entry.Definition.Equals(key)) return;
        // Check the saved state and InactiveTicks before calling TryResume or TryRemove.
    };
};
```

At the synchronized start of training, use a unique instance name for each
source. A repeated request with the same name is rejected. Reacquire the session
after loading, resync or starting another map.

```csharp
if (GameEffects.TryGet(EffectDomain.Unit, unitId, out var unit))
{
    var session = GameEffects.Current;
    var training = session.For(key);
    bool added = training.TryApply("camp-17", EffectCatalog.MaximumHealth,
        new EffectTarget(unit), 1.5m, binding: EffectBinding.TargetOwner);
    var active = session.GetActive(unit);
    // In a later simulation callback when training ends
    // GameEffects.Current.For(key).TryRemove("camp-17");
}
```

- The mod decides timing, range and conditions. SourceAlive, SourceOwner,
  TargetOwner and SameOwner handle common bindings. Gate occupation alone does
  not transfer ownership. A change of logical type invalidates individual effects.
  Changed reports removals. Do not write recursively from this event.
- Use GameEffects.Unit or Building for an original type. For a registered variant use
  GameEffects.UnitVariant or GameEffects.BuildingVariant with its provider GUID
  and variant ID. After an ownership write call GameEffects.Refresh with the
  previous subject. SubjectChanged reports the transition after invalidation. A carrier
  filter does not include variants. Target filters intersect. Ranged, HeavyArmor
  and Gatehouses are shared starting sets. Register additional groups with
  TryRegisterCategory. For a private group the writer must have the owner's GUID.
  Public membership uses the last assignment by order, then ordinal writer key.
  Mods are trusted to use their own GUID.
- Keep permanent overrides in [the health service](HEALTH.md). Live HP changes
  are reconciled on the simulation tick. The service keeps the exact health
  fraction between projections, incorporates intervening injuries and restores
  the permanent maximum after the last effect. Native domain limits still apply.
- For custom scalars use TryRegisterValue with a schema version and bounds.
  GetRatio supplies the unrounded numerator and denominator. The provider owns the write.
- Mod state is opaque, up to 1 MiB per instance. The shared record has a 7 MiB
  ceiling including fractions and in-flight attacks. In single player absent
  providers leave suspended entries. Query GetSuspended and GetState even when
  subscribing late. InactiveTicks of -1 means unknown. The mod chooses how to
  account for elapsed time before confirming. Resync uses strict definitions.
- Active missions use the [protected save writer](SAVE_DATA.md) for both
  APIShared.Health.v1 and APIShared.Effects. The original HP format is unchanged.
  Both records are frozen under the engine lock and verified in the temporary
  save before replacement. An oversized capture or missing record rejects the
  save. Reduce provider state before retrying. An inactive effects service
  leaves the existing HP save route in place. External edits to a completed
  save and storage hardware failures are outside this guarantee.

## Groups and inspection

A group is a synchronous transaction over stable instance names within one
definition. Use the same names to edit or remove the members later. The session
does not invent a shared timer or bind unrelated lifetimes. Independent bindings
can retire individual members. If a member is absent the whole requested edit
fails. For updates after load reacquire the handle from the new session.

```csharp
var handle = session.For(key);
var self = new EffectTarget(unit);
bool added = handle.TryBatch(draft =>
    draft.TryApply("rage/strike", EffectCatalog.Outgoing, self, 1.5m) &&
    draft.TryApply("rage/risk", EffectCatalog.Incoming, self, 1.3m));
bool changed = added && handle.TryBatch(draft =>
    draft.TryUpdate("rage/strike", 1.2m) && draft.TryUpdate("rage/risk", 1.1m));
bool removed = changed && handle.TryBatch(draft =>
    draft.TryRemove("rage/risk") && draft.TryRemove("rage/strike"));
```

Only use the supplied draft handle during the callback. A rejection even when
ignored, a duplicate ID within the transaction, false return or exception discards
the draft. Exceptions propagate. The draft expires on return. Observers receive
ordinary events in edit order with the full new snapshot already visible. Keep
side effects outside the callback. A batch groups publication, not the native
application points. HP projection still runs on the simulation tick.

For a live subject use `TryInspect(subject, value, out var report)` on the simulation
thread. MaximumHealth reads the initialization ledger basis, permanent maximum and
observed native maximum from the same life. The original input is what the health
provider captured, which can include earlier changes. A pending projection, tower
proxy or domain limit can explain a difference between Calculated and Observed.
A missing pool, stale generation or absent reader returns false.

For custom values register one pure reader with `TryRegisterReader` after
`TryRegisterValue` and before freeze. Return an EffectBasis or null if unavailable.
This optional diagnostic function is not a simulation input. Do not retain native
pointers or use inspection to synchronize a command. Recursive inspection and
writes to the same session during a read are rejected. Reader failures go to
ObserverFailed. For transaction data known only at the application point use
`session.Explain(subject, value, new EffectBasis(permanent, original), context)`.
Contributions is an ordered, detached list. Numerator and Denominator represent
the combined factor independently of the baseline, including when it is zero.
Calculated rounds the scalar once using the same bounds as Evaluate. It does not
advance production credits, convert a movement rate to a step delay, reconstruct
an in-flight attack or settle gold. Use the respective live adapter for those
results. Do not use the already discounted quote as a permanent input.

## Transaction filters

```csharp
var target = new EffectTarget(domain: EffectDomain.Building, owner: 2)
    .WithContext(new EffectContext(EffectAxis.Output, EffectCategories.Materials, category: true));
bool supply = session.For(key).TryApply("supply", EffectCatalog.Production, target, 1.25m);
var planks = new EffectContext(EffectAxis.Output, GameEffects.Good(eGoods.STORED_WOOD_PLANKS));
var explanation = session.Explain(building, EffectCatalog.Production, new EffectBasis(4), planks);
var active = session.GetActive(building, planks);
```

WithContext returns a copy and replaces any prior conditions. Combine coordinates
with And before attaching. Each axis is unique. Supply exact facts at evaluation.
Queries without context find only unconditional matches. Ordinary subject category
requirements and context requirements intersect. Use TryGet to inspect a coordinate.
GameEffects.Good accepts stored goods excluding sentinels. An exact variant key
never implicitly matches its carrier.

| Axis | Supplying path |
|---|---|
| Opponent | Incoming or per-kind incoming damage at contact uses the logical attacker type frozen at launch. For archers versus cavalry, target cavalry with an incoming factor conditional on the archer. Unknown sources do not match. Outgoing trap damage can select the unit entering the pit. Other outgoing damage cannot depend on a future victim. |
| Output | Production uses the final good for wood, quarry, pitch, wheat, hops, apple, cattle, mill, baker, brewer, iron and hunter roles. Multi-product workshops and tanner replacements omit this coordinate. The verified home building remains mandatory. |
| RecruitmentSite | Explicit RecruitmentPrice overload for providers that know the same logical recruiting site at admission and payment. Ordinary quotes without a site omit it. |
| Good, Trade | MarketPrice uses the exact ware and Buy or Sell key. See [market lots](MARKET_PRICE_MODIFIERS.md#temporary-market-lots). |
| Material | Available to custom construction providers. |

Built-in values reject unrelated conditions. Old EFF1 archives remain readable
and are emitted whenever no instance needs contextual selectors. EFF2 stores
ordered axes and category flags per instance. Older implementations cannot load
EFF2. Use matching builds on every peer. Missing categories suspend entries in
SP and fail strict repair. Conditions persist across ownership updates, save and
resync. The outer save registration and opaque provider payloads remain unchanged.

## Shared categories

The original Ranged, HeavyArmor and Gatehouses sets retain their membership.
[EffectCategories](../src/Health/EffectCategories.cs) lists exact public defaults
for infantry, cavalry, three recruitment cultures, siege engines, lords, healers,
productive workers, civilians, farms, food and equipment producers, towers,
housing, religion, military, economy, defenses, foods, materials, weapons,
armor, raw and processed goods. Sets may overlap. Use explicit assignments for
variants or corrections during setup, for example
`GameEffects.Catalog.TryAssign(key, EffectCategories.Cavalry, GameEffects.UnitVariant(MyPlugin.Guid, "scout"), true)`.
Use Contains to read final membership. Category changes participate in the peer manifest.
See the [working roadmap](EFFECTS_ROADMAP.md) for future adapters.

## Market example

Enable EffectCatalog.MarketPrice through GameplayEffects.TryEnable during
LibraryLoaded. In a synchronized simulation callback apply a discount to the
actual payer. Leave out Trade to select both sides or Good to select all wares.

```csharp
var wood = new EffectContext(EffectAxis.Good, GameEffects.Good(eGoods.STORED_WOOD_PLANKS))
    .And(EffectAxis.Trade, EffectContext.Buy);
var buyer = EffectSubject.Player(player);
handle.TryApply("timber-sale", EffectCatalog.MarketPrice, new EffectTarget(buyer).WithContext(wood), .75m);
var lot = session.Explain(buyer, EffectCatalog.MarketPrice, new EffectBasis(permanentBuyLot), wood);
```

## Live values

During LibraryLoaded, register your effect definition as above and enable each required
value once on every peer. Multiple consumers can enable the same value. Check the
return value before using it. Never register the same key manually in the game catalog.
For a detached calculator, use TryRegisterValue with version 1 and bounds 0..Int32.MaxValue.

```csharp
var fire = EffectCatalog.DamageFor(HitKind.Fire, outgoing: false);
foreach (var value in new[] { EffectCatalog.TaxIncome, EffectCatalog.Production,
    EffectCatalog.MovementSpeed, EffectCatalog.RecruitmentGold, EffectCatalog.MarketPrice, fire })
    if (!GameplayEffects.TryEnable(value, out var diagnostic))
        throw new InvalidOperationException(diagnostic);

// Inside a synchronized simulation action, after Ready
var handle = GameEffects.Current.For(key);
var archer = GameEffects.Unit(eChimps.CHIMP_TYPE_ARCHER);
var army = new EffectTarget(domain: EffectDomain.Unit, owner: 2, type: archer);
bool tax = handle.TryApply("levy", EffectCatalog.TaxIncome, new EffectTarget(EffectSubject.Player(2)), 1.25m);
bool price = handle.TryApply("training", EffectCatalog.RecruitmentGold, army, 0.75m);
bool speed = handle.TryApply("march", EffectCatalog.MovementSpeed, army, 1.5m);
bool resistance = handle.TryApply("coats", fire, army, 0.5m);
bool batch = handle.TryApply("harvest", EffectCatalog.Production,
    new EffectTarget(domain: EffectDomain.Building, owner: 2), 1.25m);
```

All adapters use the current session. GetActive includes matching groups. Source bindings
and removal work like health. Reacquire handles after resync. Entries share the existing
effects archive, definition handshake and strict repair. No extra clock is stored.
The game paths have the following limits.

| Value | Sampling and boundaries |
|---|---|
| MarketPrice | One five-good lot for the actual buyer or seller, after the permanent projection. [Quantity, rounding, stock, limits and exclusions](MARKET_PRICE_MODIFIERS.md#temporary-market-lots). |
| TaxIncome | Positive monthly booking in SE OnPlayerTaxIncome, after weekly accumulation, fairness and division. Earlier subscribers supply the baseline. Later subscribers can change the result. Positive increases saturate at the remaining Int32 balance capacity. No change to donations, popularity, previous weekly samples, HUD estimates or previously stored figures. |
| MovementSpeed | At tile entry, after the permanent variant adjustment, divide the base period (delay + 1) by the rate, round to nearest and convert to delay 0..30. A neutral product keeps the input. Zero selects delay 30. Terrain, marching limits, running, task-specific writes and the current step remain native. No immobilization guarantee. |
| ConstructionCost | Multiply individual building lines after permanent rules. Filter with Material, including a provider's custom key. See [purchase costs](PURCHASE_COSTS.md). |
| RecruitmentGoods | Multiply ordinary and variant goods after permanent rules. Filter with Good. Native weapons and real horses retain their independent requirements. |
| RecruitmentGold | Multiplicative unit group effects on the permanent price for the payer. See [Recruitment prices](#recruitment-prices) for the combined quote, HUD, payment and variant rules. |
| Production | Select the building, including variant or category. The physical worker must link to the same living building by ID, global ID and owner. Missing or ambiguous links leave the permanent amount intact. Applies to eligible yield calls, including the Baker output gate. An Ox needs a verified home link. The Miller scales the permanent flour batch once at manufacture, independently of wheat pickup. Storage retries and trips retain the prepared quantity even after removal. |
| DamageFor(kind, outgoing) | Adds the selected HitKind to ordinary damage factors before rounding. Outgoing uses the identified source at capture. Incoming factors and victim-specific trap factors apply at contact. Environmental hits without a known source support only incoming effects. The adapter supplies the family, independently of visual projectile labels. |

Production opts into [extended worker admission](WORKER_PRODUCTION_BONUS.md) even before
the first effect. Check WorkerProductionModifiers.Status and lobby admission. The compiled
profile reserves a denominator divisible by one million, combined with permanent and saved
denominators by LCM. Unsupported precision blocks preparation. The scoped adapter scales
the exact permanent batch after SE Pre, rounds once to this grid and limits it to the
safe role maximum before the existing quantizer. Fear and bonus processing follow.
Credits survive changing or removing effects and remain attached to the worker. A new
worker does not inherit them. Permanent profiles alone keep their existing precision.
See the [Tweaker comparison](TWEAKER_VALUES.md) for omitted values and migration limits.

## Combat

DamageModifiers.TryEnable opts into damage callbacks. The health service separately
owns the campfire and parade ground fire instructions so HP-only mods also get
the correct reset. With scaled health, a fire decrement below 98% restores the
current maximum and runs the normal fire cleanup. The hit event describes the
decrement before that reset. Outgoing factors are sampled
at launch for identifiable projectiles and incoming factors at impact. A missing
source is valid. For melee both are sampled at contact. Multipliers compose before
rounding. Two factors of 1.01 on 200 give 204.02 before the final rounding.
A rule registered with DamageModifiers.TryRegister returns null for unrelated hits.
Return a HitRule with the registration key, a factor, optional bounds as fractions
of maximum body HP, prevention or rescue. Fixed damage, offsets and absolute caps
are intentionally excluded. Zero stays zero. Lower order then ordinal key decides
between rescues or incompatible bounds. ModifierConflictDetected runs after the
decision. The completion callback spends a resource only for a confirmed rescue.
Applied reports body or shield writes before downstream death processing.

For Commanders, bind the source and end the instance when the unit leaves range.
Council can filter by owner. Day/Night can change factors on a shared simulation tick.
Interiors should check supply without spending it until completion. Byzantine or
CrusaderDETweaker permanent values belong in the permanent provider. RandomEvents
can use independent instance IDs. Ally protection can use a prevent rule after
checking the actual relation. Disable duplicate Extender writers during migration.

## Validation limits

See [native contracts](../UpdateToNewDLL.md#runtime-effects). The current adapter has
no general attribution for environmental or building splash damage. Shield-only
contacts report observed shield loss and cannot spend a rescue. Tile and wall-height changes, scripted
instant removal and building fire resets are separate game mechanics. Single-player checks cover stacking, save/load, melee, projectiles, shield
absorption, full and half unit fire damage, disease, a protected building and a confirmed rescue.
A real catapult impact checks multiple building area contacts with and without protection.
A live killing pit has no HP. Its native global ID doubles as its construction generation.
Use it as a source of trap damage. Giving it an HP modifier does not create a health pool.
Sultan's Barracks integration covers Mamluk HP independently of the unmarked camel,
Shield Bearer HP and both arrow damage rows. External melee post-writes remain outside
the shared calculation.
The editor check covers spawning, applying and removing HP effects, then leaving the map.
Two successive single-player saves without a registered provider retain suspended state.
Registering the provider again allows one confirmed resume after notification. A two-peer
test checks automatic repair of an opaque state mismatch while HP stays buffed.
Separate checks cover normal building fire, traps and both Extreme area attacks.
Terrain paths and third-party combinations require further testing.

## Recruitment prices

Use `APIShared.Recruitment.RecruitmentGold.TryRegister` during LibraryLoaded on Unity for a permanent rule. Install the same rules on every peer. A rule runs for previews, checks and execution. It can replace the current amount or return it unchanged. It must be deterministic and read-only, including on the UI thread. Register once and publish immutable inputs when settings change. Derive those inputs from synchronized settings or a saved simulation participant. No delegate, wallet adjustment or temporary preview is saved. Effects follow the ordinary session save and repair contract.

```csharp
if (!RecruitmentGold.TryRegister(pluginGuid, (payer, carrier, variant, current) =>
    payer == 2 && variant == null && carrier == eChimps.CHIMP_TYPE_ARCHER
        ? 16 : current, out string reason))
    throw new InvalidOperationException(reason);
```

1. The European executor supplies its live table price after the multiplayer mode check. Other troops use the Script Extender price. A selected variant with RecruitGold replaces the carrier baseline, including when its value is zero.
2. Permanent rules run in ordinal owner GUID order, once per quote. A negative result or thrown exception retains the previous amount. UnitCosts keeps global settings in the Script Extender for humans and AI. Its signed human adjustment applies only to the matching original or variant row and stops at zero. Siege tents still use construction costs.
3. The current session multiplies applicable factors on that result using the logical unit key. A carrier-specific effect does not match a variant. A group can include both. The native adapters have no common logical recruitment site, so site-specific filters require a producer with that context. Use `RecruitmentGold.Quote(player, carrier, order)` for a final single-item quote. The existing `EffectSession.RecruitmentPrice` accepts an already composed permanent amount and applies only effects. Calling it on a final quote duplicates the multiplier.
4. The HUD uses the local player for hover text, Ctrl quantity and button affordability. The native precheck uses its view player. The executor checks the command payer again and subtracts that same price on success. A discount never credits a temporary balance. An order waiting across a price change pays the current price for each accepted unit. Earlier successes survive a later refusal. Equipment, horses, extra materials, AI budgeting and other button vetoes remain independent.

### Migrating human variants

A Vanilla MakeTroop command carries an amount and carrier. Its asynchronous execution cannot inherit a thread-local variant choice. A later mark cannot reprice it. The variant producer must transmit a stable identity in its own synchronized action, validate authority and select the order on every peer before acquisition. AI lord-file decisions already supply the identity at execution.

For a native purchase use `VariantOrders.TryQuoteRecruitment` and the final quote above for the custom menu. Inside the authorized action call `VariantOrders.TryPurchaseRecruitment` for exactly one synchronous executor call. The scope matches payer and carrier. The producer owns capacity, charges remaining in VariantQuote, rollback of its own charges and identity marking, including pending units. APIShared books PurchaseCosts.RecruitmentGoods at the native executor. Include these lines in the menu without charging them again. Reserve identity capacity with MarkAfter when possible. A successful native debit survives a subsequent marking failure. Do not retry an uncertain purchase. A variant's AI building, AI goods and owner charge do not automatically apply to human purchases.

Existing `TryQuote` and `TryPurchase` retain the producer-paid contract, including UnitCosts variant extra gold. Providers that also supply a permanent rule omit that contribution from extras when `quote.UsesRecruitmentGold` is true. Other producers can continue to use their existing payment logic. APIShared never charges the same extra separately at unit transition.

## Siege ammunition

Enable one or both values with GameplayEffects.TryEnable during LibraryLoaded.
SiegeAmmoCost scales the stone price. SiegeAmmoAmount scales shots per package.
Use a Unit target, the current owner and the logical engine type or category.
An individual target also tracks its generation. No extra context axes apply.
The regular session owns persistence, stacking, removal and repair. Expiration
does not take back ammunition or refund stone.

```csharp
var engine = new EffectTarget(domain: EffectDomain.Unit, owner: player,
    type: GameEffects.Unit(eChimps.CHIMP_TYPE_CATAPULT));
handle.TryApply("discount", EffectCatalog.SiegeAmmoCost, engine, .8m);
handle.TryApply("supply", EffectCatalog.SiegeAmmoAmount, engine, 2m);
```

With a 10 stone / 20 shot base this provides 40 shots for 8 stone.
Single and automatic reloads use the Script Extender package. They require
the whole price unless the signed 32,767 ceiling limits the delivery.
The original group command has its own fixed 10/20 basis and tops up
each engine to its effective package size in native slot order. Limited stock
can buy a partial group refill. Round up per engine. A zero price allows free
shots. A zero yield or invalid packed word never incurs a charge. Initial loads
and firing cadence are outside the contract. The tooltip quotes the requested
delivery before inventory limits on hover.

Use SiegeAmmo.TryQuote under the simulation lock when replacing the command.
Pass the permanent package and resolve again during execution. Never use a UI
quote as network authority. RequestingStone identifies an adapted pending
stone write before it happens. Observers must only track provenance.
Unmodified execution without active effects continues through the original
functions, including any independently installed patches.

BugfixesAndQoL fair reload uses one shared package, five with Shift or one
fifth with Control. Each shot consumes 1 / effective shots of this budget
and the corresponding fraction of its engine's price. Resolve the lowest
ammunition first, break ties by global ID and round the combined debit up
once. A target that cannot receive a shot does not block a cheaper target.

## Bedouin healing

With GameplayEffects.TryEnable register HealingGiven for a multiplier on the
healer, HealingReceived for a multiplier on the patient, or both. Register
each value before the first mission. Use unit targets, including current
owners, individual generations, logical variants and categories. These values
take no transaction axes.

```csharp
handle.TryApply("training", EffectCatalog.HealingGiven,
    new EffectTarget(domain: EffectDomain.Unit, owner: healerOwner), .5m);
handle.TryApply("recovery", EffectCatalog.HealingReceived,
    new EffectTarget(patient), 2m);
```

At the Script Extender Pre event the positive Heal value already includes
the permanent matrix for the patient's type. Both subjects contribute
factors before a single rounding step. With a basis of 9, half strength and
double recovery restore 9 HP, limited to missing health. Zero yield consumes
the native pulse. No fractional remainder, additional target search or
retargeting occurs in the adapter. The simulation owns the contact flag,
health-bar writes and target changes. A later subscriber may modify Heal.
No effect is applied if either live identity is unavailable. Direct health
writes, apothecary scripts, resurrection and shields are outside this event.

Two healers can treat different patients in the same tick. The game clears
the contact flag before dispatch, skips reserved patients during selection
and checks it again for a retained target. A zero-strength pulse still
occupies that patient for the tick. A reservation can also precede a pulse.
Use the actual healer and patient of each event. Do not combine all nearby
healers into a single multiplier. For example, with a base of 8, healer
factors of 0.5 and 1.5 give 4 and 12 on their respective contacts. A
recipient factor of 2 doubles only the amount reaching that patient.

EffectAcceptance.healing checks these contacts and independent direct HP
writes after loading. MP-effects-host checks simultaneous HP changes after
repair and removal. Additional sources need their own verified application
point and source identity before they can opt into a healing rule.

## Demolisher shields

Enable GameplayEffects.TryEnable(EffectCatalog.MaximumShieldHealth, out reason)
on every peer during LibraryLoaded. Use positive multipliers and unit targets.

```csharp
handle.TryApply("reinforcement", EffectCatalog.MaximumShieldHealth,
    new EffectTarget(domain: EffectDomain.Unit, owner: player,
        type: GameEffects.Unit(eChimps.CHIMP_TYPE_BEDOUIN_DEMOLISHER)), 1.25m);
```

Only the Bedouin demolisher has this pool. A base type filter targets the
base identity. Use the variant key for a specific logical variant or a
category containing the desired identities. Call GameEffects.Refresh with
the previous subject after changing its owner or identity. TryInspect
reports the permanent and applied maxima. The native shield field reports
remaining points. Projection follows the same simulation boundary as HP.

The permanent input is the Extender spawn setting. While enabled the
conversion path reads it as well. The global setting is never overwritten.
A positive basis scales once to 1..65535. A zero setting disables projection.
A pre-existing pool above an unknown maximum is left alone. Register before
play and set permanent rules before missions. Direct mid-game changes to
the global setting do not trigger reconciliation.

Shield fractions are independent of body HP. Native hits and fire consume
absolute points on the current scale. A broken shield stays broken.
Example with a 40000 basis and 30001 remaining points. Half capacity shows
15001. Losing 100 and removing the effect restores 29801. The shield sprite
uses the applied denominator and remains within the eleven native images.

The optional SHD1 section follows projectile records in the effect snapshot.
It retains the generation, basis, maximum, remaining count and exact fraction
for tracked carriers, including unmodified ones for authoritative repair.
Older snapshots without that section load normally. With the adapter
absent on single-player load a stored fraction returns to its saved basis.
Older SDKs cannot interpret saves containing this new section. The session
and health archive must agree on the live generation. No shield is created
for portable shields, other units or replacements.

## Ranged attack frame interval

Call GameplayEffects.TryEnable(EffectCatalog.RangedAttackFrameInterval, out
reason) on every peer during LibraryLoaded. Use positive multipliers on unit
targets. For example, this doubles the time between animation steps for a
specific player's base archers.

```csharp
handle.TryApply("fatigue", EffectCatalog.RangedAttackFrameInterval,
    new EffectTarget(domain: EffectDomain.Unit, owner: player,
        type: GameEffects.Unit(eChimps.CHIMP_TYPE_ARCHER)), 2m);
```

Enable RangedAttackCycleInterval alone for the whole timed attack sequence.
Enable each additional key you need on every peer. The following table gives
the vanilla ticks per animation step for each key.

| Carrier | RangedReloadFrameInterval | RangedAimFrameInterval | RangedAttackFrameInterval |
| --- | ---: | ---: | ---: |
| Archer, crossbowman, Arabian bow | 3 | 3 | 3 |
| Arabian slinger | 3 | 1 | 2 |
| Arabian grenadier, Bedouin ambusher | 7 | 2 | 3 |

Variants use carrier timing with their own identity. Groups can include both.
Call GameEffects.Refresh(previous) after a synchronized owner or variant change.
For a registered phase, Evaluate, Explain and TryInspect include cycle factors.
TryInspect on the cycle itself uses the current phase in states 4..6 and
shows only cycle factors. No transaction axes apply.

Cycle and phase factors multiply before rounding to 1..65535 ticks. A cycle
factor of 0.5 and reload factor of 2 restore normal reload speed while aim
and firing run faster where the tick resolution permits. Lower is faster.
On reconciliation the new threshold is compared against elapsed native time.
No frames are skipped or replayed. Transitions retain the preceding delay.
Unexpected native delays pass through. Save and repair preserve the native
clock and rebuild derived intervals from the existing effect archive.

The firing phase includes recovery. Acquisition, interruptions, turning,
ammunition, forced shots and flight can affect time between hits. The
multiplier does not guarantee a precise damage rate. Mounted salvos,
siege weapons and melee use separate state machines.

## Melee attack rate

Enable GameplayEffects.TryEnable(EffectCatalog.MeleeAttackRate, out reason)
in LibraryLoaded on every peer. Apply a positive factor to a unit target.

```csharp
handle.TryApply("haste", EffectCatalog.MeleeAttackRate,
    new EffectTarget(domain: EffectDomain.Unit, owner: player,
        type: GameEffects.Unit(eChimps.CHIMP_TYPE_SWORDSMAN)), 1.5m);
```

With a valid contact, vanilla dispatches a damage call every simulation
tick independently of its visual swing. The rate is expressed in strikes
per 1000 eligible ticks of uninterrupted contact. TryInspect uses 1000 as
the baseline. Factors compose before rounding to 1..8000. This caps the work
at eight hits per tick. A factor of 1.5 alternates one and two strikes,
0.5 alternates a strike and a gap. Each hit goes through the normal damage,
fear, Script Extender and effect handlers. Per-hit effects can trigger more
than once in a tick. The rate does not change hit strength.

The unit's existing animation clock sets the fractional phase. A gap in
contact earns no credit. Removal, save and repair require no second clock.
Use GameEffects.Refresh(previous) after synchronized owner or variant changes.
Base and variant keys are distinct. A category may cover both. Application
is limited to the normal melee dispatch against units. Special area pulses,
direct damage calls, building attacks, target selection and visible swing
animations remain independent. A rate on a unit incapable of normal melee
does not grant that ability.

## Stealth detection

Enable `GameplayEffects.TryEnable(EffectCatalog.DetectionRange, out reason)`
during LibraryLoaded on all peers. Target the observing unit by actual owner,
base type, variant, category or instance. The basis is 1000 per mille, with
effective values clamped to 1 through 65535. A factor of 1.5 extends a native
160 world-unit threshold to 240 and an 80 threshold to 120. The value is a
scale because thresholds vary by hidden type and consumer.

On the next native enemy scan, each eligible observer contributes
`ceil(worldDistance * 1000 / scale)` to the hidden unit's shared minimum.
A farther scout can therefore win. Allies, selection and crew checks remain
native. Changes and removals follow the same scan cadence as movement.
Assassins and Bedouin ambushers have a single cached result shared across
opponents. Consumers including local transparency see that result, subject
to their own thresholds, timers and combat exceptions. There is no separate
per-viewer visibility or transparency override. Ordinary combat distance,
weapon range and global settings are unchanged. Only the normal effect
state persists. Observer rows rebuild from the mission ledger.

## Drawbridge protection

Register `DrawbridgeProtection.TryRegister(owner, out request, out reason)`
during LibraryLoaded with a unique EffectKey. Call `request.SetEnabled(...)`
on Unity from synchronized settings on every peer. Requests live for the process.
Any enabled request protects attached bridges on direct hits to either stone
gate type if final signed HP is positive. Each owner controls only its own
request. Entries and ProtectedHits are shared diagnostic counters and can wrap.

The direct site is installed once regardless of registration order. A fully
blocked direct hit already skips early removal even without an enabled request.
Otherwise, with no request, surviving gates follow the native early removal
rule. Lethal hits, area hits, manual demolition and later cleanup stay native.
This service does not restore a lost bridge or persist settings in effect saves.
Use BugfixesAndQoL 1.0.279 or newer alongside damage consumers. Older builds
own an overlapping patch. Unknown native images and conflicting patches are
unsupported and must not be forced past the live byte checks.

## Ranged aim

Enable each key through GameplayEffects before play. Both use the shooter as the unit
subject (owner, carrier, variant, category or instance). Inspect against a base of
1000. The final product of rules and active factors is rounded to per mille.

- `RangedAccuracy` multiplies the number of nominal non-deviating outcomes when
  vanilla rolls for elevation or weapon deviation. With native penalty P, keep
  min(300, round((300 - P) * scale / 1000)) outcomes. A factor of 1.25 at P=100
  changes 200 to 250. Zero always deviates on eligible rolls, 15 covers even P=280.
  Shots that bypass the roll still bypass it. Severity on failure stays native.
- `GroundAimScatter` multiplies remaining offsets before facing rotation. Use
  0.5 for half scatter or 0 for no scatter at this stage. Round signed offsets
  halfway away from zero relative to the original coordinates and clipped input
  height. The combined scale caps at 1000 to stay within native displacement.
  Ground shots can subsequently face the separate elevation roll.

Both retain vanilla random consumption at these sites. Neither guarantees a hit.
Target leading, projectile-specific spread, collisions and shots in flight stay native.
Removing effects changes subsequent aim calculations only.

## Running

Enable `EffectCatalog.RunSpeedBonus` through GameplayEffects before play. Target
units by owner, carrier, variant, category or instance. Inspect the combined
multiplier against 1000 per mille, limited to 0 through 4000. This value is
available even when the unit is standing still.

For current positive strength B from 1 through 4, movement uses
`min(4, floor((B * scale + 500) / 1000))`. The rounding applies after combining
effects. A knight with B=2 and a factor of 1.5 gets 3. A factor of zero cancels
the movement advantage. Walking (0), holding (-1) and other values outside
the supported range pass through. The native field and the four cavalry
settings remain intact. Removal therefore follows the current task immediately
at the next movement read after refresh, without restoring stale task data.

On a clear path with no other modifiers, bonus b allows b+1 substeps after
delay+b+1 ticks. Doubling a bonus does not double speed. Strength 1 at half
scale still rounds to 1. MovementSpeed separately affects tile delay. Terrain,
path checks and additional native steps remain active. The same scaled bonus
feeds the actual and predicted step, the deadline and the next interpolation
duration. Ongoing interpolation is not restarted.

This does not force a run, change animation, or change how targeting, combat
and AI interpret the task. Mods writing native strength before the reads supply
the basis. Overlapping patches to the read sites are unsupported.

## Killing pit specialization

Enable the outgoing trap family with `GameplayEffects.TryEnable` during
LibraryLoaded. For example, to halve the damage dealt by one player's
killing pits to infantry, apply this rule on the simulation thread.

```csharp
var pitDamage = EffectCatalog.DamageFor(HitKind.Trap, outgoing: true);
var pits = new EffectTarget(domain: EffectDomain.Building, owner: player,
    type: GameEffects.Building(eStructs.STRUCT_KILLING_PIT));
var infantry = new EffectContext(EffectAxis.Opponent, EffectCategories.Infantry, category: true);
bool applied = handle.TryApply("pit-infantry", pitDamage, pits.WithContext(infantry), 0.5m);
```

The source is the live building on the triggering tile. Use its logical variant
key or a registered category for modded pits. The opponent is the victim's
logical unit key. A variant must belong to the requested category to match.
Use a concrete Opponent key for GetActive or Evaluate. Missing sources cannot
supply outgoing factors.

CaptureAttack retains unconditional offensive factors. ResolveHit evaluates
victim-specific trap rules at contact alongside incoming factors and rounds
the combined damage once. The baseline is the damage passed by the Extender,
including changes to KillingPitDamage. A later subscriber can still overwrite
that event. Neither zero damage nor immunity prevents vanilla consumption.
This filter does not change activation, allegiance checks, fire or collapse.
Older builds cannot validate this new filter. Use matching SDK versions for
saves with active specialized traps and on all peers.

## Ground fire spread

Enable `EffectCatalog.FireSpread` with GameplayEffects before play. Target
`new EffectTarget(EffectSubject.Player(player))`. The player is the source
recorded on the burning effect. This is not necessarily the owner of the
ground, a nearby building or the unit that originally started a chain.
Unattributed fire bypasses this filter. There is no reliable shooter identity
for arbitrary ground fire. Unit or building selectors cannot specialize it.

Inspect against 1000 per mille. The combined multiplier is capped at vanilla.
For example 0.25 and 2 together retain half the eligible attempts. Zero blocks
all four neighbor attempts after refresh. A factor above one can offset
reductions. Additional directions, repeated tries and stronger children are
deliberately excluded to keep the native limit on chain growth.

Each eligible attempt compares the top nine bits of the existing 15-bit draw
with the retained fraction rounded to 512 buckets. The lower six bits remain
available for native jitter. This is a threshold, not a guarantee of how many
neighbors catch fire. Suppression consumes the initial draw and direction
without calling SpawnFire or its event. Accepted attempts use the original
call with native terrain, ignition and refresh checks. Subsequent fire counts
and downstream random draws can consequently differ from an unmodified game.

The filter is live for existing fires, including after loading or resync.
Removal does not replay spent directions or extinguish existing effects.
It does not intercept initial ignition, separate pitch chain logic, building
footprint ignition, direct fire damage or firefighting.

## Firefighting

Enable `EffectCatalog.FireProtection` through GameplayEffects before play.
The base is 2000 building updates. The combined multiplier is rounded by
the effect session and bounded to 0..65535. Zero still extinguishes the
fire. Inspection predicts a new assignment, not the remaining timer.

Each successful water throw samples the current building subject immediately
before clearing the fire. Use the actual building owner, category, type,
registered variant or individual. This also applies independently to each
burning part of a compound. Allied helpers do not transfer their own bonuses.
Unresolved or neutral targets keep the native duration. Removing a modifier
does not rewrite an assigned timer. The game owns its countdown.

Only ignition paths checking this cooldown are blocked. Some native building
types skip the check. Automatic building updates, ground fires, route selection,
animation and damage are unchanged. Vanilla already clears a fire in one throw.

## Disease duration

Enable `EffectCatalog.DiseaseDuration` using GameplayEffects before play.
Target the recorded source player, e.g. `new EffectTarget(EffectSubject.Player(player))`.
This changes the threshold for active plague clouds, including existing ones.
A catapult impact passes its source player to each cloud. Natural herds can
have player zero. No player effect applies to those clouds, even if they
are near a player's building. There is no reliable shooter variant identity.

One permanent provider can register `GameplayEffects.TryRegisterDiseaseDuration`
before play on all peers. Its two deterministic callbacks return the normal
threshold and whether a global projectile ID is exempt. Exempt clouds keep
800 ticks without buffs. Regular clouds use the provider's base (default 800)
then the combined factors. The base and final threshold are each limited to
1..32764. Inspection describes a regular cloud for that player.

Use ExtraFeatures 1.0.148 or later for its permanent multiplier and synchronized
AI flag and cesspit exceptions. Older versions try to own the same instructions.
Never combine the old hook with this adapter.

The threshold applies in the active loop. Zero requests the minimum, not
immediate deletion. Phase 1016 may be evaluated again before the next phase
step. Once phase 1017 starts, removal cannot revive the cloud. The native
intro, fade, damage during fade, healer treatment, movement and early removal
still apply. Changing lifetime may change later simulation RNG consumption.

## Production speed

Enable `EffectCatalog.ProductionSpeed` through `GameplayEffects.TryEnable` on all peers before play.
Target buildings by owner, type, variant, group or instance. Use the existing refresh contract
after custom changes to ownership or variants. The rate uses 1000 as normal speed. Apply 1.5m
for 150% active speed. Zero is rejected to avoid stranding workers. Output selection is unsupported.

The woodcutter, pitch digger, hunter, fletcher, blacksmith, poleturner, armourer, tanner,
baker and brewer use this clock. Only active frame waits change. Travel, breaks, input supply,
storage, output quantities and other production paths (including mines, quarry, mill and farms)
retain their rules. Total deliveries per minute can therefore scale differently.
The minimum wait is one update. The brewer already reaches this limit and can only slow down.

A change preserves elapsed active ticks. The next update can advance at most one frame.
Adjacent rounded deadlines distribute fractions within the native frame sequence
(e.g. 3, 2, 3 ticks for a four-tick interval at 150%). Frame resets restart rounding.
The live base interval stays intact. Saves use existing clocks and the standard effect ledger.
Enabling this feature adds elapsed time for supported live buildings to the MP checksum,
including after removal. No extra per-building time state is serialized.
