# GearMender

A standalone Dalamud API 15 plugin that monitors equipped gear and performs NPC repair trips.

## Install

1. Install and enable **vnavmesh** from its maintainer's repository (https://github.com/awgil/ffxiv_navmesh). If it is not installed, GearMender can only repair at an already-visible mender within interaction range.
2. In FFXIV, open `/xlsettings` → Experimental → Custom Plugin Repositories.
3. Add `https://raw.githubusercontent.com/mjtaylor31666/GearMender/main/pluginmaster.json`, click +, and save.
4. In `/xlplugins`, search for **GearMender** and install it.
5. Open `/gearmender` and press **Repair Now**.

## Features

- **Repair Now**: looks at equipped gear, chooses a nearby supported repair NPC, teleports if appropriate, navigates with vnavmesh, opens the NPC repair service, and requests repair all. Checks the repair confirmation and durability afterward.
- Optional automatic mode (off initially), triggered at a configurable lowest equipped-item durability threshold (default 25%).
- Teleport and repair gil limits, a teleport toggle, cancel button, receipts/status in chat, and a cooldown after failures.
- Uses in-game repair map markers, actual NPC Level coordinates where available, visible repair NPC names, and the unlocked teleport list. No web API calls or personal data collection.
- Prefers short local walks, considers short same-zone teleports, and ranks other-zone routes by walking distance and teleport fee proxy. This is a heuristic, not a guarantee of the physically nearest NPC or cheapest route.
- Stops instead of proceeding when a repair menu, confirmation, cost, path or target cannot be verified. Recognized aetheryte ticket prompts are accepted to avoid interruption.

Commands: `/gearmender`, `/gearmender now`, `/gearmender stop`.

## Notes and limitations

- English game client required for recognized dialogue labels.
- Equipped repairable gear only; not retainers or all un-equipped armoury/inventory items. An item repaired above 100% is already considered repaired.
- vnavmesh is required for autonomous walking. Enable its automatic mesh loading. Pathfinding can fail on inaccessible destinations, elevations, or map markers. The plugin cannot unlock teleports or cross city subzones through aethernet.
- Start outside duties, combat, crafting, gathering, dialogues, cutscenes and other busy conditions. Dismount before starting.
- This initial build was compiled against the distributed Dalamud API 15 assemblies. It has not been tested inside a running FFXIV client. NPC interactions and callbacks are game-version-sensitive, so test manually with a low gil cap before enabling automatic mode.
- Third-party plugins are not officially supported by Square Enix and may violate FFXIV's rules. Use at your own risk.

## Build

Set `DALAMUD_HOME` to the API 15 Hooks/dev directory containing Dalamud.dll, Lumina, FFXIVClientStructs, and interop dependencies. With .NET 10 SDK:

```sh
dotnet build GearMender/GearMender.csproj -c Release
```

Package GearMender.dll, GearMender.json and the generated deps.json/PDB into latest.zip (at ZIP root). The game loads Dalamud-provided references so they are not redistributed. 
