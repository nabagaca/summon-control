# Summon Control

Summon Control is a TerrariaModder plugin that helps you quickly manage minions with five hotkeys:

- Unsummon all active minions and save the current lineup.
- Restore the saved lineup later (recasting from your inventory).
- Resummon all minions from your inventory (with optional delays).
- Resummon only your oldest active minion.
- Summon up to max minion slots using your highest-damage summon item in inventory.

It also contains an oldest-first summon replacement patch scaffold (currently disabled by default in code).

## Features

- Save + unsummon all active minions with one key.
- Restore the last saved minion lineup with one key.
- Resummon all summon items from your inventory with one key (with optional delays between casts).
- Resummon only the oldest tracked minion with one key.
- Fill your minion capacity with the highest-damage summon item in your inventory.
- Tracks summon order to support deterministic restore behavior.
- Handles multipart minions like Stardust Dragon more gracefully during save/restore.
- Optional in-game chat feedback and debug logging.

## Default Keybinds

Defined in `manifest.json`:

- `unsummon-all`: `OemOpenBrackets` (default `[`)  
  Label: **Unsummon All Minions**
- `restore-minions`: `OemCloseBrackets` (default `]`)  
  Label: **Restore Minions**
- `resummon-all`: `OemPipe` (default `|`)  
  Label: **Resummon All Minions**
- `resummon-oldest`: `OemQuotes` (default `'`)  
  Label: **Resummon Oldest Minion**
- `summon-best-max`: `OemSemicolon` (default `;`)  
  Label: **Summon Best Item to Max**

## Configuration

Config class: `SummonControlConfig.cs`

- `Enabled` (default: `true`)  
  Master toggle for hotkeys and summon-related behavior.
- `ShowMessages` (default: `true`)  
  Shows in-game chat feedback for save/unsummon/restore actions.
- `ResummonDelayMs` (default: `0`)  
  Delay in milliseconds between resummoning each minion. Set to 0 for instant resummon.
- `DebugLogging` (default: `false`)  
  Enables verbose debug logging.

Notes:

- There is a commented config for `PreferOldestReplacement`, but the mod currently hard-forces this behavior off (`ForcePreferOldestReplacement = false` in `Mod.cs`).

## How Restore Works

When you press Unsummon:

1. The mod snapshots your tracked active minions (type, source item, slot usage, order).
2. It unsummons current minions.

When you press Restore:

1. The mod replays summon casts using matching summon items in your inventory.
2. It prefers the original source item type when possible, then falls back to items that shoot the same projectile.
3. It reports partial restore details (missing items, mana failures, other failures).

When you press Resummon All:

1. The mod scans your inventory for all summon items.
2. It casts each summon item in inventory order.
3. If `ResummonDelayMs` is set to 0, all minions are summoned instantly.
4. If `ResummonDelayMs` is greater than 0, minions are summoned with the specified delay between each cast.

## Requirements

- Terraria
- TerrariaModder runtime/framework (manifest currently requires `framework_version >=0.4.0`)
- .NET Framework 4.8 SDK (target framework: `net48`)
- Harmony (`0Harmony.dll`) available at the path referenced by the project

## Build

From the project directory:

```powershell
msbuild .\SummonControl.csproj /t:Build /p:Configuration=Release
```

The project outputs the DLL to:

- `..\..\build\plugins\SummonControl.dll`

## Auto Deploy to TerrariaModder

By default, build triggers `DeployModToTerrariaModsFolder` when these conditions are met:

- `EnableTerrariaModderDeploy=true` (default)
- TerrariaModder deploy root exists
- Built DLL and `manifest.json` exist

Default deploy target:

- `C:\Program Files (x86)\Steam\steamapps\common\Terraria\TerrariaModder\mods\summon-control`

Useful MSBuild properties:

- `TerrariaInstallDir`
- `TerrariaModderDeployRoot`
- `EnableTerrariaModderDeploy`

Example:

```powershell
msbuild .\SummonControl.csproj /t:Build /p:Configuration=Release /p:TerrariaInstallDir="D:\SteamLibrary\steamapps\common\Terraria"
```

## Package as ZIP

Enable ZIP packaging with:

```powershell
msbuild .\SummonControl.csproj /t:Build /p:Configuration=Release /p:CreateZipPackage=true
```

Output:

- `artifacts\SummonControl-<version>.zip`

The ZIP contains:

- `SummonControl.dll`
- `manifest.json`

## Development Notes

- Reflection-based Harmony patch binding is delayed shortly after init via timer.
- Dedicated server mode skips client-side initialization/hotkey workflow.

## Known Limitations

- Restore requires summon items to be present in player inventory.
- Restore can fail partially due to missing mana or item mismatch.

## Version

Current manifest version: `0.1.0`
