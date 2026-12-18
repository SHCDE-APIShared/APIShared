# Changelog

## Unreleased

### Singleplayer input timing

- When a regular tick becomes due before the simulation starts processing a click,
  Unity can now display the resulting picture within the configured late update
  window. Previously the wait could time out even with a picture ready.
- If a requested picture buffer becomes unavailable, only regular ticks are retried.
  An early input request can no longer add an extra simulation step in this case.
