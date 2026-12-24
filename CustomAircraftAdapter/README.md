# Custom Aircraft v1.13 Adapter (F-22A / F-16C / A-10D)

**Steam Workshop:** [3854413030](https://steamcommunity.com/sharedfiles/filedetails/?id=3854413030)  
**Target:** VTOL VR v1.13+ (`ModLoader.Framework` / Harmony)  
**Multiplayer:** Host Enforced

> **Pure Runtime Compatibility Patch — Zero Original Assets or Code:**  
> This repository contains **no assets, 3D models, textures, audio, asset bundles, or source/compiled code from any original aircraft mod in any form**. It is strictly a lightweight, pure-runtime Harmony compatibility patch and mission adapter. You must subscribe separately to the original aircraft mod(s) you wish to fly.

## Supported Original Aircraft Mods & Credits

All aircraft models, cockpits, textures, audio, and original custom aircraft systems belong 100% to their original creators:

- **[F-22A Raptor (3496539010)](https://steamcommunity.com/sharedfiles/filedetails/?id=3496539010)** — Cmbersome, Microsoft Word (NotBoris), Danku, & contributors
- **[F-16C Viper (3346173029)](https://steamcommunity.com/sharedfiles/filedetails/?id=3346173029)** — Cmbersome, Microsoft Word (NotBoris), Danku, & Dubya
- **[A-10D Warthog (3421380376)](https://steamcommunity.com/sharedfiles/filedetails/?id=3421380376)** — Cmbersome, Microsoft Word (NotBoris), Danku, Dubya, & Synthorian

You only need to subscribe to the aircraft you want to fly; the adapter detects and patches whichever ones are loaded.

## Multiplayer aircraft selection

In PvE, PvP and PvPvE, join an eligible fixed-wing slot on either team and use **Select Spawn** in the briefing room. The original aircraft stays the default. Custom alternatives inherit the slot's team, flight and carrier position; existing alternate aircraft and helicopter slots stay intact. The host and clients should load the same aircraft mods so their choices match.

## Companion Realism Mods (Optional Layer 2)

- **[F-22A Realism & Loadout Expansion (3854414769)](https://steamcommunity.com/sharedfiles/filedetails/?id=3854414769)**
- **[F-16C Block 50+ Realism & Loadout Expansion (3854415833)](https://steamcommunity.com/sharedfiles/filedetails/?id=3854415833)**
- **[A-10C+ Realism & Loadout Expansion (3854416304)](https://steamcommunity.com/sharedfiles/filedetails/?id=3854416304)**

## Version History

### v1.0.0 — Initial Release
- **v1.13 Missile DLZ Crash Fix (`DlzFix.cs`):** Prevents null-array exceptions in `MissileDLZData.GetAverageVel` and `GetDLZData` on legacy custom weapon racks, automatically repairing or supplying calibrated v1.13 fallbacks.
- **v1.13 Dash Map Crash Fix (`LegacyAircraftFix.cs`):** Guards `DashMapDisplay.OnLoadVehicleData` against missing/legacy v1.13 map nodes.
- **Native v1.13 Vanilla Weapon Restoration (`LegacyAircraftFix.cs`):** Replaces stale pre-v1.13 vanilla missile prefabs bundled inside older aircraft mods with native v1.13 prefabs (restoring terrain-following AGM-161 guidance and protecting `VTNetworkManager` resource overrides).
- **Loadout Configurator UI Fix (`LegacyAircraftFix.cs`):** Fixes `Equip` / `Detach` button depth occlusion on briefing and ready-room loadout screens.
- **MFD Depth / Z-Fighting Fix (`MfdDepthFix.cs`):** Eliminates RADAR and TSD symbology flicker against MFD display backgrounds.
- **Carrier Operations Support (`CarrierCatapultFix.cs`):** Adds a working `CatapultHook` and cockpit **Launch Bar** switch to F-22A, F-16C, and A-10D (plus a working cockpit **Arrestor Hook** switch on the A-10D) for carrier catapult launches.
- **Workshop Campaign & Multiplayer Adapter (`WorkshopCampaignAdapter.cs`, `MultiplayerSlotAdapter.cs`):** Enables installed custom aircraft across SP and hosted MP Workshop missions, grouped into unified callsign flights (e.g., `Golf 1-1`, `Golf 1-2`).

### v1.0.1 — Startup Custom-Aircraft Loadout Preservation Fix
- **Saved Loadout Truncation Fix (`LegacyAircraftFix.cs`):** Patched `CampaignSave.LoadFromConfigNode` to preserve saved hardpoints at index 7+ (`HP 7–11` on F-16C, `HP 7–10` on F-22A and A-10D) when `PilotSaveManager.LoadPilotsFromFile()` runs before async-loaded custom aircraft finish registering (which previously fell back to `AV-42C`'s 7-hardpoint limit and wiped those stations empty in the ready room).

### v1.0.2 — Aircraft Slot and Workshop Compatibility Fixes
This patch gives the fixes already included in the v1.0.1 GitHub build a distinct version number.

- **Mission Slots:** The adapter leaves existing custom aircraft and helicopter slots untouched. Only the host can convert eligible donor slots in PvE.
- **Workshop Compatibility:** The adapter rescans Workshop content and recognizes aircraft that finish loading later, improving compatibility with other mods.
- **Loadout and Cockpit Displays:** Equip and Detach are enabled only when the action is available. MFDs no longer shift position when the mod reloads.

### v1.0.3 — HarmonyX Startup Patch Fix
- **Custom Aircraft Patching (`LegacyAircraftFix.cs`):** Replaced `out PlayerVehicle __state` on `VTResources.SetupExternalVehicle` with a thread-local scope stack so HarmonyX no longer throws `PlatformNotSupportedException` (`System.Reflection.Emit.ILGeneration`) on VTOL VR Mod Loader's Mono runtime—restoring patching for `CustomAircraftAdapter` and all downstream custom aircraft realism mods (`F22RealismMod`, `F16RealismMod`, `A10RealismMod`).

### v1.0.4 — Non-Destructive Multiplayer Selectable Alternate Spawns
- **Zero Eaten Slots (`MultiplayerSlotAdapter.cs`):** Replaced donor-slot overwriting with VTOL VR's native **Selectable Alternate Spawns** on every fixed-wing PvE multiplayer slot. All stock aircraft slots (`F/A-26B`, `F-45A`, `EF-24G`, `T-55`, `AV-42C`, `AH-94`) stay intact as their default aircraft; players in any fixed-wing slot can use **Select Spawn** in the briefing room to switch freely between the original vanilla aircraft and any loaded custom aircraft (`F-22A`, `F-16`, `A-10D`).
- **Carrier Bay & Client Sync:** Automatically registers appended custom-aircraft alternates on carrier deck bays hosting the base slot and runs identically on host and clients so alternate-spawn indices stay in sync over MP.

## Building

Requires VTOL VR and VTOL VR Mod Loader installed at the default Steam paths (configurable via `VtolManaged` / `ModLoaderManaged` in `CustomAircraftAdapter.csproj`):

```powershell
dotnet build CustomAircraftAdapter.csproj -c Release
```

## AI Usage & Testing Disclosure

- **Where AI was used:** C# Harmony patch implementation assistance, reflection plumbing, static IL/asset inspection and verification scripts, and Workshop presentation/documentation formatting.
- **Where AI was NOT used:** Live VR flight testing, bug reproduction, `Player.log` diagnostics, and all compatibility/architecture decisions were performed and directed by a human pilot. Zero AI-generated models, textures, or audio exist in this mod.
