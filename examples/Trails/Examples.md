# Coop Trail examples

Copy the templates without the `.example` suffix. The mission references a map, Lord and castle files under `Assets/01` and an installed castle. Supply your own files or adjust those references. Place the matching `01.modtrail.json` next to `01.coopmission.json`.

The zero package ID and fingerprint in `cooptrail.json` are placeholders. Export the package through Trail Maker to generate its identity and fingerprint before sharing.

After building APIShared locally, run [the Trail integration tests](../../tests/Trails/Test-Integration.ps1) on Windows with .NET 10 and Visual Studio MSBuild for .NET Framework 4.8.1. Pass `-GameDir` for the game installation with Script Extender and `-MSBuild` if needed. The tests parse the templates without starting the game.
