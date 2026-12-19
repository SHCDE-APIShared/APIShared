# Changelog

## Unreleased

### Save capture in 0.100.1

- Reuse the registration list identity while delivering a frozen save. A newly registered in-scope required record still invalidates the save. Existing readers, writer callbacks and archive formats are unchanged.
- Document how to preserve progress and reservations in [active simulation work](docs/SAVE_DATA.md#capturing-active-simulation-work).

### Singleplayer input timing

- When a regular tick becomes due before the simulation starts processing a click,
  Unity can now display the resulting picture within the configured late update
  window. Previously the wait could time out even with a picture ready.
- If a requested picture buffer becomes unavailable, only regular ticks are retried.
  An early input request can no longer add an extra simulation step in this case.
