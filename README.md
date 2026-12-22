# APIShared

APIShared is a shared requirement for Stronghold Crusader Definitive Edition mods.
It provides common mod settings, compatible interfaces and support for multiplayer,
saved games and Workshop updates. Install it once for all mods that require it.

## Install

Install the [Script Extender](https://gitlab.com/rawra-stronghold-crusader/shcde-script-extender)
first. The recommended APIShared installation is its separate
[Steam Workshop subscription](https://steamcommunity.com/workshop/filedetails/?id=3818609220).
APIShared works independently of the Serps Mods pack.

For manual installation, download a package from the
[official releases](https://github.com/SHCDE-APIShared/APIShared/releases), close the
game and extract the complete package into the game directory. Update its files in
both `BepInEx/plugins` and `BepInEx/patchers` together. Use one central APIShared
installation; do not add extra copies for individual mods.

On Linux/Proton, see [Linux paths and first-install repair](docs/WORKSHOP.md#linux-paths-and-first-install-repair)
for path settings and the separate manual patcher when it is needed.

## Mod settings and saved games

Supported mods share presets and a searchable settings interface. Gameplay options
follow the host's permissions; personal options remain yours.

APIShared adds **Use current mod settings** to the Load Game dialog. The choice is remembered between games and is initially off.
Saved mission restrictions and fixed creator rules remain in force. See
[loading saved games](docs/MOD_SETTINGS.md#loadsave-requester-integration) for details.

## Help and documentation

- [Workshop installation and updates](docs/WORKSHOP.md).
- [Mod settings](docs/MOD_SETTINGS.md).
- [Release history](info.json).
- [Documentation for mod authors](docs/THIRD_PARTY_GUIDE.md), [API catalog](docs/API_CATALOG.md)
  and [contributing](CONTRIBUTING.md).
- [Shared worker-production rules](docs/WORKER_PRODUCTION_BONUS.md) for mod authors
  cover base output, fixed bonuses and how each fear level affects worker output.
- [Weapon workshop recipes](docs/WEAPON_PRODUCTION.md) for mod authors.
- [Audio interfaces](docs/AUDIO.md) for mod authors cover sound effects and
  [unit voices](docs/AUDIO.md#unit-voices), including custom recordings and
  coordinated replacement, suppression and volume rules.
- [Lord message presentation](docs/LORD_MESSAGES.md) lets mod authors replace
  a message's voice, video and subtitles independently of unit-voice rules.

License: MIT.

## Bottom-left HUD panels in 0.101.0

Compatible panels stack above the goods or objectives window and leave room for the buttons on the left. If there is no room to open another panel, a local chat message asks you to close one first. If a panel grows too large, it hides temporarily. When you reduce the available screen space, the most recently opened panels give way first. Hidden panels return automatically when they fit.

## Saving active orders in 0.100.1

Required save records share a snapshot. Registration checks now scale better with many active mods. See the [save contract](docs/SAVE_DATA.md#capturing-active-simulation-work) for handling orders, progress and reservations.

## Maps and Trails in 0.100.0

This version includes the former ExtendedData features. Remove the standalone
ExtendedData plugin when upgrading. Keep existing Maps, Trails, Lord files and
personal settings. If the old plugin is still loaded, APIShared leaves the
Trail services to it to avoid registering the same handlers twice.

In the Trail Maker select **Author** to set a value, **Host/Player** for the
player’s own setting or the multiplayer host’s value, or **Default** for the
mission default. The last two show a locked preview. Testing uses the same rules.
Switch back to Author to restore your last edit until you close the mission.
Use the top selector for the whole mod and individual selectors for exceptions.

The map editor keeps existing settings by default. Choose **Use current settings**
to apply your personal values and the rules last chosen manually in the Trail Maker.
Choose **Save without settings** to remove them or leave a plain map unchanged.

You can continue after a warning about missing optional mods. When saving a map
or mission, leave each missing mod checked to keep its settings, or uncheck it
to remove them. Required mission content and multiplayer compatibility checks
still apply. Coop package selection is in the Coop menu.
