# F-16C Block 50+ Realism & Loadout Expansion

**Steam Workshop:** [3854415833](https://steamcommunity.com/sharedfiles/filedetails/?id=3854415833)  
**Target:** VTOL VR v1.13+ (`ModLoader.Framework` / Harmony)  
**Dependencies:** [F-16C Viper (3346173029)](https://steamcommunity.com/sharedfiles/filedetails/?id=3346173029) and [Custom Aircraft v1.13 Adapter (3854413030)](https://steamcommunity.com/sharedfiles/filedetails/?id=3854413030)  
**Multiplayer:** Host Enforced

> **Pure Runtime Realism Patch — Zero Original Assets or Code:**  
> This repository contains **no assets, 3D models, textures, audio, asset bundles, or source/compiled code from the original F-16C Viper mod in any form**. It is strictly a pure-runtime Harmony realism & loadout patch running on top of the original mod.

## Original Aircraft Credits

All F-16C 3D models, cockpit, textures, audio, flight systems, and base aircraft work belong 100% to **Cmbersome**, **Microsoft Word (NotBoris)**, **Danku**, and **Dubya** on the original [F-16C Viper (3346173029)](https://steamcommunity.com/sharedfiles/filedetails/?id=3346173029) mod.

## Version History

### v1.0.0 — Initial Release
- **Block 50+ Loadout Expansion (`F16LoadoutPatch.cs`):**
  - Added `AIM-120D` across wingtip, outboard, and mid-wing air-to-air stations.
  - Added single `GBU-38 JDAM`, `GBU-53/B StormBreaker x4` (SDB-II), and dual `CBU-97 SFW x2` racks.
  - Corrected `M61A1 Vulcan` and `AN/AAQ-33 Sniper XR` equipment labels.
- **AIM-9X Block II Realism (`Aim9XRealismPatch.cs`):** Upgraded imaging-IR countermeasure rejection and 2D thrust-vectoring high-off-boresight maneuverability.
- **USAF-Style Predictive Auto-GCAS (`AutoGcasSystem.cs`):** Added predictive terrain look-ahead Auto-GCAS (`MFD OPT -> L5`, cycling `NORM / LOW / OFF`, default `NORM`) with converging HUD break-X chevrons, smooth 5G roll-to-wings-level recovery, and forward-stick pilot override.

### v1.0.1 — Smoother Auto-GCAS Handoff and Reload Fixes

This patch gives the fixes already included in the v1.0.0 GitHub build a distinct version number.

- **Auto-GCAS recovery:** Control returns to the pilot more smoothly after recovery.
- **Disabling or unloading the mod:** Auto-GCAS warnings and HUD cues clear, and the system stops applying control inputs.
- **Aircraft reload:** Reloading the aircraft restores the original menu labels and equipment.

## Building

```powershell
dotnet build F16RealismMod.csproj -c Release
```

## AI Usage & Testing Disclosure

- **Where AI was used:** C# Harmony patch implementation assistance, reflection plumbing, static IL/asset inspection, offline verification scripts, and Workshop presentation/documentation formatting.
- **Where AI was NOT used:** Live VR flight testing, loadout verification, AIM-9X/Auto-GCAS refinement, `Player.log` diagnostics, and all Block 50+ realism/design decisions were performed and directed by a human pilot. Zero AI-generated models, textures, or audio exist in this mod.
