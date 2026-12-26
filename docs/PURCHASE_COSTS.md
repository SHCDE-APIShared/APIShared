# Player costs in APIShared

Register from LibraryLoaded after APIShared, on Unity before the first mission.
Install the same registrations on all peers. For a good registered by another mod,
use its exact owner GUID and local ID. No provider call or load-order dependency
is required for the rule. Use the same ID pair as an EffectKey for a buff.

```csharp
var cloth = PurchaseCosts.KeyOf(new CustomGoodId("supplier.guid", "cloth"));
if (!PurchaseCosts.TryRegister(pluginGuid, true, price =>
{
    if (price.Player != 2 || price.Variant != null || !price.Building.Equals(well)) return;
    price.Set(nameof(eGoods.STORED_WOOD_PLANKS), 6);
    price.Set(cloth, 2);
}, out string reason)) throw new InvalidOperationException(reason);
```

Use APIShared.Goods, APIShared.Costs, SHCDESE.Interop and a canonical ConstructionCostTarget.
Pass false for recruitment. Inspect Unit and Variant for that order.
Set zero to remove a line. Amounts range from 0 to 10000. Use the existing
RecruitmentGold API for unit gold. Native weapons and real stable horses keep
their existing requirements. Permanent rules run in ordinal owner order.
Use synchronized immutable inputs. Price callbacks must be read-only, safe
on simulation and UI threads and must never recurse. Query Construction or
RecruitmentGoods for a single price. For a live preview, check IsFreeConstruction before showing additional
materials. Explicit free placement and legacy construction credits remain separate. A missing custom provider blocks a positive cost.

Enable EffectCatalog.ConstructionCost with GameplayEffects.TryEnable and use
EffectAxis.Material. For EffectCatalog.RecruitmentGoods use EffectAxis.Good.
Use GameEffects.Good or the offered good's Effect key. Select logical variants
explicitly before payment. A later identity mark cannot change payment.
Multipliers apply after fixed prices. Actual construction amounts belong to
the payer and object generation. Demolition uses recorded payments and current
refund percentages. Rollback releases the holds on refused native orders.

Public CustomGoodsClient.TryRegister publishes a weak reference to the inventory.
Keep one authoritative inventory per identity alive for its mission. A new
inventory registering that identity replaces the previous automatic binding.
Do not register speculative copies as public inventory. Resolve Find(key) again
after replacement. TryOffer remains optional for a fixed process-wide virtual
inventory with a display name. The provider owns save and resync for virtual
goods. Synchronous purchase holds do not advance its operation journal.
Do not reset, restore or save an inventory during an order.

Registered native storage takes precedence. Physical purchases go through
the storage exchange API with the next owner sequence. Producers must read
TryGetLastSequence before their own exchanges. Pooled withdrawals use at most
64 allocations per good. Storage authority, available space on refund and
existing mode restrictions still apply, including the exclusion of protected storage from MP. Ordinary stockpile goods support multiplayer saves and repair from 0.112.0.
Use 0.114.0 or later for multiplayer purchases with physical goods. The
internal payment path binds each exchange to the current world under the
engine monitor. It can only move goods, never gold. It grants no authority
to price callbacks or public inventory calls made outside a simulation tick
or authenticated Chore.
A failed native order triggers a compensating exchange. Never mirror these
stocks in a second inventory. External goods outside APIShared need a binding.

The five native construction lines use the game's own subtraction. The
ordinary building route, decorations and stationary weapons also reserve
non-native lines. AI stationary weapons have a separate admission path
before unit creation. Wall and pitch terrain tools do not create an
ordinary building receipt. Repairs use the engine's supported repair
materials and the current price. They do not consume virtual goods.
When combining presets, keep the same charge out of legacy signed
construction adjustments and new price lines unless the sum is intended.

## AI procurement

One host-synchronized settings owner controls `AiProcurement.Enabled` before play (default false).
Only actual AI orders with customized lines and a live tradepost can trigger it.
Since 0.118.1 the payment reserves gold for the missing quantities, alongside the
ordinary material holds. Stock already on hand is consumed first. The remaining goods
go directly to the order, without touching storage or giving the AIC a chance to sell
them. The native construction call sees only the portion supplied from stock.
The receipt still describes all materials for ordinary demolition refunds.
On failure the charge is released once. No resale, pending order or save state is needed.

This is a purchase cost, not a separate native market transaction. The native buy
quote uses the same price events, AI prices, effects and division before multiplication.
It does not increment market statistics or run AIC purchase planning. Independent
vanilla orders, including earlier resource checks and orders from older saves, remain
untouched. No order that fails before reaching payment can trigger direct supplies.

For a tradable mod good register the permanent gold price for one unit before play, e.g.
`AiProcurement.TryOffer(new CustomGoodId("supplier.guid", "cloth"), player => 4)`.
Any integration can offer the good, without editing its provider. This explicitly creates
an unlimited offer. Omit it for finite sellers, production-only goods or goods with side
effects. Zero or negative closes the offer. Use the same pure rules on every peer.
Buy-side MarketPrice effects use the custom good key. The current building or recruit gold
price is kept aside before reserving any additional gold. Only actual stock withdrawals
use the provider ledger. Virtual inventory owners remain responsible for save, load and
resync. Native equipment, horses and previews do not generate demand here.

### Procurement diagnostics

When a payment needs a mod good, a missing or closed buy offer produces a
warning. An unknown good key or a failing offer produces an error. Look for
`feature=ai-procurement`, the AI player slot, the target (including variant),
the good key and the shortfall. No market, insufficient gold, full storage
and previews do not produce these diagnostics.

All procurement warnings and errors for a player share one cooldown per
mission session. The first is logged immediately. The next is eligible after
ten minutes of elapsed real time, regardless of game speed. Repeated attempts
do not extend that interval. Logging is local to each game process. Timestamps
are never saved or synchronized and cannot change the payment decision.
