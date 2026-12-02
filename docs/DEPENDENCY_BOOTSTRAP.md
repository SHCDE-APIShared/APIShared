# Workshop installation preloader

`APIShared.DependencyBootstrap.dll` runs the
[Workshop installation pass](WORKSHOP.md#installation-preloader-swap) before
BepInEx opens plugin files. Install it together with its matching APIShared
plugin. Authors can prepare
[sibling plugin roots](WORKSHOP.md#preparing-nested-plugin-roots) for the
Extender's ordinary dependency checks and
[Steam asset wrappers](THIRD_PARTY_GUIDE.md#steam-game-dependencies) for
client-side content that needs an app access check.

## Package and activation

The bootstrap lives at `BepInEx/patchers/APIShared.DependencyBootstrap.dll`.
The plugin lives at `BepInEx/plugins/APIShared_Serp`. Its
`dependency-bootstrap-pair.json` binds the GUID, version and SHA-256 digests of
the bootstrap and runtime assemblies, including `APIShared.Content.dll` in
packages that ship it. The APIShared ZIP/map validators accept the fixed
bootstrap path. Historical packages without the companion and pair manifest
remain readable.

Create `BepInEx/config/APIShared.DependencyBootstrap.disabled` before starting
to defer staged installations. The companion still recovers interrupted
changes. It samples the switch in Finish, so changes require a restart.

## Initialization and diagnostics

BepInEx calls Finish before plugin discovery. The preloader obtains a
process-lifetime lease and recovers interrupted swaps. It applies staged
installations when enabled and when the APIShared plugin directory is present.
A recovery conflict stops startup before the game loads an incomplete
installation. Installation outcomes go to the
`APIShared.WorkshopInstall` BepInEx log source and `_APIShared/I/result.txt`.
The APIShared plugin reads the result on startup.

The preloader source lives in `bootstrap/src/EarlyEntry` and
`bootstrap/src/Workshop`. Its project compiles the common Workshop installation
core by source link. The [Linux first-install repair](WORKSHOP.md#linux-paths-and-first-install-repair)
is a separate package.

## Steam app dependencies

Look for `SteamAppDependencies` under APIShared in the BepInEx log. The
message identifies duplicate registrations, invalid wrappers, missing app
access and unavailable Steam. For layout and upgrade requirements, see
[Steam game dependencies](THIRD_PARTY_GUIDE.md#steam-game-dependencies).

## Development and manual removal

Build the working tree with `build.bat /workspace /nopause /noinstall`.
The build checks the package pair and its manual removal tool.
[Workshop installation regressions](WORKSHOP.md#interrupted-update-regression)
exercise the shared filesystem transaction.

The companion may remain after the APIShared plugin is removed. With no
pending recovery it returns before taking a lease when the plugin directory is
absent. Keep it until interrupted Workshop operations have recovered.

Run `tools/Remove-DependencyBootstrap.ps1 -GameDir <game> -PackageRoot <verified-package>`
to preview manual removal. Add `-Apply` to remove the exact matched bootstrap.
The tool checks the package hash and refuses removal for a running game,
external management, links, different bytes, competing local pair manifests
or pending Extender staging. It leaves the runtime, manifest and unrelated
patchers in place. Check ownership before applying it.
