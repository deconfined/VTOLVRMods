# A-10C+ Realism & Loadout Expansion

**Steam Workshop:** [3854416304](https://steamcommunity.com/sharedfiles/filedetails/?id=3854416304)  
**Target:** VTOL VR v1.13+ (`ModLoader.Framework` / Harmony)  
**Dependencies:** [A-10D Warthog (3421380376)](https://steamcommunity.com/sharedfiles/filedetails/?id=3421380376) and [Custom Aircraft v1.13 Adapter (3854413030)](https://steamcommunity.com/sharedfiles/filedetails/?id=3854413030)  
**Multiplayer:** Host Enforced

> **Pure Runtime Realism Patch — Zero Original Assets or Code:**  
> This repository contains **no assets, 3D models, textures, audio, asset bundles, or source/compiled code from the original A-10D Warthog mod in any form**. It is strictly a pure-runtime Harmony realism, propulsion, & loadout patch running on top of the original mod.

## Original Aircraft Credits

All A-10 3D models, cockpit, textures, audio, flight systems, and base aircraft work belong 100% to **Cmbersome**, **Microsoft Word (NotBoris)**, **Danku**, **Dubya**, and **Synthorian** on the original [A-10D Warthog (3421380376)](https://steamcommunity.com/sharedfiles/filedetails/?id=3421380376) mod.

## Version History

### v1.0.0 — Initial Release
- **VTOL-Scaled TF34-100+ High-Bypass Propulsion Upgrade (`A10EnginePatch.cs`):**
  - Scaled twin TF34 turbofans to VTOL VR's physics scale (`2x 58 kN = 116 kN`) with an authentic 6.2:1 high-bypass subsonic thrust roll-off curve (~398 kt clean SL, ~341 kt heavy combat load — strictly subsonic, well under 450 kt Vne) for authoritative takeoff, climb, and 3G CAS turn energy retention.
  - Halved exponential throttle spool lag for confident go-arounds, valley pullouts, and GAU-8 recoil recovery.
  - Refined pre-v1.13 fuselage drag and repaired dangling `AutoPilot.engines` references.
- **Modern A-10C+ Ordnance & Sensor Expansion (`A10LoadoutPatch.cs`, `Aim9XRealismPatch.cs`):**
  - Added TER-9A `GBU-38 x2` and `GBU-38 x3` JDAM racks on `HP 3, 4, 7, 8`.
  - Cleared `GBU-31`, `GBU-38 x1`, and `GBU-39 x4` on the 5,000 lb centerline Station 6 (`HP 11`).
  - Added LAU-131/A 19-shot `APKWS x19` and `Hydra-70 x19` rocket pods on `HP 3, 4, 7, 8`.
  - Added dual `AIM-9X Block II` DRA rails (`HP 1, 10`) with upgraded imaging-IR flare rejection and 2D TVC off-boresight performance.
  - Added `AN/AAQ-33 Sniper XR` pod with an extra 0.8° ultra-narrow zoom step, symmetric TGP mounting (`HP 2 & 9`), and `ALQ-184` ECM pod support (`HP 1 or 10`).
  - Enforced realistic station limits: 2,000 lb bombs restricted to heavy pylons (`HP 4, 7, 11`) and triple 500 lb racks removed from tight belly stations (`HP 5, 6`) to prevent centerline clipping.

### v1.0.1 — Aircraft Reload and Equipment Swap Fixes

This patch gives the fixes already included in the v1.0.0 GitHub build a distinct version number.

- **Aircraft settings:** Reloading the aircraft or uninstalling the mod restores the original menu options and engine settings.
- **Equipment swaps:** Swapping out equipment removes the extra zoom step.
- **Re-enabling the mod:** Old menu entries no longer linger, and updates no longer run twice.

## Building

```powershell
dotnet build A10RealismMod.csproj -c Release
```

## AI Usage & Testing Disclosure

- **Where AI was used:** C# Harmony patch implementation assistance, reflection plumbing, static IL/asset inspection, offline thrust/drag curve and verification scripts, and Workshop presentation/documentation formatting.
- **Where AI was NOT used:** Live VR flight testing, diagnosing the anemic TF34 feel, verifying station clearances/geometry, testing Sniper XR zoom and AIM-9X tracking, `Player.log` diagnostics, and all A-10C+ realism/design decisions were performed and directed by a human pilot. Zero AI-generated models, textures, or audio exist in this mod.
