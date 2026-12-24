# Runtime value modifiers and damage

Experimental working tree for issue #52. The shared store is independent of the game.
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
- Other values use TryRegisterValue with a schema version and bounds. For example
  a production provider calls Evaluate with its permanent output and a building
  subject. A tax provider uses EffectSubject.Player. GetRatio supplies the
  unrounded numerator and denominator. The provider owns the actual write.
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
