# F-22A Realism & Loadout Expansion

**Steam Workshop:** [3854414769](https://steamcommunity.com/sharedfiles/filedetails/?id=3854414769)  
**Target:** VTOL VR v1.13+ (`ModLoader.Framework` / Harmony)  
**Dependencies:** [F-22A Raptor (3496539010)](https://steamcommunity.com/sharedfiles/filedetails/?id=3496539010) and [Custom Aircraft v1.13 Adapter (3854413030)](https://steamcommunity.com/sharedfiles/filedetails/?id=3854413030)  
**Multiplayer:** Host Enforced

> **Pure Runtime Realism Patch — Zero Original Assets or Code:**  
> This repository contains **no assets, 3D models, textures, audio, asset bundles, or source/compiled code from the original F-22A Raptor mod in any form**. It is strictly a pure-runtime Harmony realism & loadout patch running on top of the original mod.

## Original Aircraft Credits

All F-22A 3D models, cockpit, textures, audio, flight systems, and base aircraft work belong 100% to **Cmbersome**, **Microsoft Word (NotBoris)**, **Danku**, and contributors on the original [F-22A Raptor (3496539010)](https://steamcommunity.com/sharedfiles/filedetails/?id=3496539010) mod.

## Fused TSD and targeting

Open **HOME → T3 TSD** on any of the four main displays. The fused page uses the Raptor’s own tactical controller and HUD symbols. No F-16 mod, Legion Pod or targeting pod is required. **B5 BASE** opens the original TSD for its HUD layers, radar power and scan controls. **R5 FUSE** on that page returns to the fused display.

| Control | Function |
| --- | --- |
| T5 SOI | Slew with the thumbstick and click to designate. The bottom row changes from visible counts to identity, bearing, range, altitude, Mach and source. |
| L1 DEP / CNTR, R2 / R3 | Change centering and range. The 160 km outer scale also accommodates long-range Link 16 and sea-search tracks. |
| L2 LPI, L3 SAR | Toggle the same APG-77 LPI and surface-search settings used by the other pages. The header shows radar mode, scan bars or lock status and onboard EW transmission. |
| L4 LOCK, B1 PNT | Command or release a hard lock, or toggle the native automatic POINT mode. A surface lock does not authorize an air-to-air shot. |
| L5 JAM | Assign a known hostile emitter to a free forward mid/high-band DRFM channel. Press again on that target to release it. With no selection, STOP releases the page’s assignments. |
| R1 HOJ | Select incoming jamming, not your own transmitter. With a single signal press R1; for multiple signals put the cursor on the desired amber J line first. R1 favors the bearing over a coincident track. |
| R4 DESIG, R5 CLR | Cycle visible hostiles or clear the current designation. |
| B2 GPS-S, B3 filter, B4 DECL | Send a valid surface or slow-target fix, select ALL / AIR / GND, or declutter the scope. GPS- means no usable fix. |

**APG77** and **SAR** mark local radar fixes. **ALR94** is a triangulated passive fix, **ESM** a passive report and **L16** a shared track. Air labels use E or L for those non-radar sources. Seeing a unit out of the cockpit does not create or refresh a TSD track. A sensor or Link 16 must report it.

**HUD / HMCS:** Both displays put the same label beside the selected target. The marker stays on the target, between the text and the center of your view. The first line gives the best source and compass bearing (`E 179°`), the second the slant range in your selected units (`24.5 NM`). **A** means APG-77 air radar, **S** surface radar, **E** ALR-94 and **L** Link 16. Bearing-only reports omit the second line. **H** marks a received jammer bearing and clears on signal loss. There is no separate target readout in the weapon column.

The native RWR controls its own HUD symbols. They remain visible even when they overlap flight data or missile messages.

When you select a jammer on **RADAR or TSD**, a successful HOJ acquisition command clears the previous TSD aircraft designation and conflicting radar locks. ACQ means the receiver is searching; HOJ* and a cyan H indicate a received signal. The bearing gives neither range nor identification. Select another track to hand control back; losing the signal does not restore the old target.

With Radar Guidance Realism installed, the AIM-120D, AIM-260A and AIM-424 share the native HUD countdown area below angle of attack instead of drawing a duplicate list over the weapon readout.

## Version History

### v1.0.0 — Initial Release
- **Pratt & Whitney F119-PW-100 Supercruise Propulsion (`F22EnginePatch.cs`):** Corrected MIL/AB thrust split and pre-v1.13 fuselage drag for true dry supercruise past Mach 1.5 without afterburner (Mach 1.56 @ 20k ft, Mach 1.74 @ 30k ft, Mach 1.78–1.90 @ 40k–50k ft; ~Mach 2.25 Full AB), realistic external drop-tank drag penalties, faster FADEC spool-up, and repaired `AutoPilot.engines` bindings.
- **5th-Gen Stealth, IR Reduction & LPI Radar (`StealthRealismPatch.cs`, `AirGroundRadarPatch.cs`):** Aspect-dependent directional RCS curve with recessed internal bays and size-scaled external store penalties, 2D vectoring-nozzle aspect-dependent IR stealth, and a synced `LPI+ / LPI-` toggle on the dedicated RADAR MFD (`T2`, defaulting ON).
- **AN/APG-77 AESA Ground Radar (GND SAR) & AN/ALR-94 ESM (`AirGroundRadarPatch.cs`, `TsdPrecisionTargeting.cs`):** Added native `AIR / GND` mode (`RADAR MFD -> L1`) with live GPU Plan View SAR, `OPT` Spotlight SAR lock zoom, uninterrupted A/A radar & TSD AESA interleaving, cursor & hard-lock `GPS-S` (`B3`) without requiring TSD `POINT` mode, upgraded AN/ALR-94 passive precision, and reliable TSD `GPS-S`.
- **Predictive Auto-GCAS & High-Speed FLCS (`AutoGcasSystem.cs`):** USAF-style Auto-GCAS (`MFD OPT -> L5`, cycling `NORM / LOW / OFF`, default `NORM`) with predictive terrain look-ahead, converging HUD break-X chevrons, smooth 5G roll-to-wings-level recovery, forward-stick pilot override, and dynamic-pressure FLCS pitch gain scheduling eliminating high-IAS banked-pull stair-stepping.
- **AIM-9X Block II & AIM-260A JATM Initial Tuning (`MissileRealismPatch.cs`):** Upgraded AIM-9X imaging-IR flare rejection and 2D TVC high-off-boresight agility; upgraded AIM-260A AESA seeker sensitivity, high-altitude steering authority, and re-curved `DynamicPitbull` (14–18 km) replacing the stock mod's ~2.6 km last-second activation.
- **All 4x 5,000 lb External Wing Hardpoints (`ExternalHardpointsPatch.cs`):** Added `HP7–HP10` with stealth-contoured inboard/outboard wing pylons, 26 non-optical external stores/racks, 4-station drop tanks, updated configurator callout lines, and sleek cockpit SMS labels.

### v1.0.1 — RADAR Default Mode & Spotlight SAR Context
- **RADAR Boot Mode Fix (`AirGroundRadarPatch.cs`):** Fixed the dedicated RADAR MFD booting into `GND` instead of `AIR` (overriding vanilla `MFDRadarUI`'s hardcoded AH-94 `agMode = true` default).
- **Wider Ground Spotlight SAR View (`AirGroundRadarPatch.cs`):** Expanded locked Spotlight SAR view size (`3.0 → 7.0`) with proportionally scaled `gRadarLockedCamFovFactor` (`250 → 875`), widened `±1500` locked range offsets, and added close-range FOV/sweep safety clamps so point-locked ground contacts retain surrounding tactical context.

### v1.0.2 — AIM-260A JATM Dual-Pulse Motor & Calibrated HUD DLZ
- **True Dual-Pulse Solid Rocket Motor (`MissileRealismPatch.cs`):** Replaced the AIM-260A's single continuous rocket burn with a real-world-accurate two-pulse solid motor (`Aim260DualPulseMotor`) to mirror actual JATM architecture rather than arbitrarily buffing stats:
  - *Pulse 1:* `29.0 kN × 4.5 s` boost + `7.0 kN × 7.5 s` loft sustain (`183 kN·s`).
  - *Mid-course coast:* Silent, smokeless, low-drag wingless glide at altitude.
  - *Pulse 2:* Delayed `16.5 kN × 6.5 s` (`107.25 kN·s`, ~11.1 G axial acceleration) terminal relight triggered at `<= 19 km`, `<= 14 s` TTI, Pitbull activation, or `< 520 m/s`, restoring exhaust plume, light, audio, and IR heat signature for realistic Mach 4.5–5+ endgame kinematics.
- **Calibrated HUD DLZ Range Ladder (`MissileRealismPatch.cs`):** Added a dedicated v1.13-native `MissileDLZData` profile cloned from `AIM-120D` (never mutating vanilla `AIM-120D`) calibrated to the dual-pulse JATM envelope (`overallFactor × 1.58`, `fleeFactor × 1.08` capped at `0.95`, `avgVelocityScale × 1.28`, `avgVelocityRangeScale × 1.55`) so HUD Rmax, No-Escape Zone (Rtr), TTI, and TSD `SHOOT` cues accurately reflect missile performance.

### v1.0.3 — External AGM-161 Pylon Fit Fix
- **Flush AGM-161 Wing Mounting (`ExternalHardpointsPatch.cs`):** Trimmed the oversized `33.7 cm` vertical drop-spacer inherited from vanilla `fa26_agm161` down to a `13.5 cm` ejector shoe (`launcher` scale `(0.72, 1.65, 0.98)`) and raised `hpTf` from `-32.6 cm` to `-13.1 cm` (matching `fa26_agm89x1`) so external AGM-161s mount flush underneath the F-22A's stealth wing pylons without double-stacking.

### v1.0.4 — Auto-GCAS Handoff and Cockpit Display Fixes
This patch gives the fixes already included in the v1.0.3 GitHub build a distinct version number.

- **Auto-GCAS:** Control returns smoothly to the pilot after recovery. Automatic control inputs and warnings no longer linger.
- **TSD Labels:** The mod no longer overwrites existing L3 button labels.
- **Mod Reloads:** Unloading the mod restores the original cockpit pages and loadout layout. Reloading no longer causes duplicate updates or leaves old display graphics in place.

### v1.0.5 — Supersonic Pitch Stability & High-Speed FLCS Fix
- **Mach 1.3+ Pitch Stability (`AutoGcasSystem.cs`):** Scaled pitch integral gain inversely with live stabilator authority (`1.30 → 4.20`) with a continuous bumpless integral ceiling (`0.18 → 0.34`), eliminating uncommanded nose-up pitch and sharp nose-down overshoots above Mach 1.3 while keeping `kp` damped (`3.0 → 1.05 → 0.90`) to prevent high-IAS G-limiter stair-stepping.
- **FBW Speed Curve Ownership (`AutoGcasSystem.cs`):** Disabled the base prefab's competing `FAPitchPIDSpeedCurve` while the mod's pitch schedule is active and restored its original state cleanly on unload.

### v1.0.6 — M61A2 Vulcan Gun Boresight Alignment
- **True 0° FRL Gun Boresight (`GunBoresightPatch.cs`):** Fixed the base F-22A mod's `+4.97°` nose-up / `+1.11°` rightward gun boresight offset (caused by `HPGun`'s `+5.0°` local pitch inside the `-20.2°`-rolled `GunDoor` chine mount), which pushed the HUD gun reticle right between the Heading Box (`+3.79°`) and Heading Tape (`+5.77°`). Realigns `gun.fireTransforms` (`f22_gun` and `f22_gun_no_tracers` on internal `HP0`) to `0.0°` pitch / `0.0°` yaw along the fuselage reference line while leaving the recessed 3D cannon mesh untouched and restoring cleanly on unload.

### v1.0.7 — AIR Radar STT Lock & HEAD/BORE Boresight Fix
- **AIR STT Auto-Unlock Fix (`AirGroundRadarPatch.cs`):** Fixed the base F-22A prefab's `TacticalSituationController.autoRadar = true` mismatch (serialized ON despite `allowManualRadar = true` and TSD `POINT` mode starting OFF), which caused manual RADAR MFD STT hard-locks to drop on the very next frame whenever nothing or a different enemy aircraft was selected on the TSD. Syncs `autoRadar` to `false` when `POINT` mode is OFF (cleanly restored on unload) while keeping TSD sensor fusion, datalink, and TSD `POINT` mode intact.
- **Restored RADAR `HEAD` & `BORE` Modes in AIR (`AirGroundRadarPatch.cs`):** Fixed a regression where enabling `MFDRadarUI.canToggleAG` and attaching `grDispatcher` for GND SAR mode caused vanilla `MFDRadarUI.ToggleHeadBoresight()` (`R5` / SOI long-press) and `ToggleBoresightMode()` (`R4`) to return early and skipped the `MFDRadarUI.Update()` HUD/HMD boresight reticle and 7° boresight scan cone update. Both `HEAD` and `BORE` now work normally in `AIR` mode, cleanly disengage when switching `AIR → GND`, and stay disabled in `GND` SAR mode.
- **AIM-120 / AIM-260 GND Lock Gating (`AirGroundRadarPatch.cs`):** Blocked air-to-air radar missiles (`HPEquipRadarML` / `RadarMissileLauncher`) from treating `GND` SAR or surface (`Ground`, `GroundArmor`, `Ship`) radar locks as valid fire/DLZ targets while preserving airborne `AIR` locks and airborne `TSD` datalink launches.

## Building

```powershell
dotnet build F22RealismMod.csproj -c Release
```

## AI Usage & Testing Disclosure

- **Where AI was used:** C# Harmony patch implementation assistance, reflection plumbing, static IL/asset inspection, offline physics/curve verification scripts, and Workshop presentation/documentation formatting.
- **Where AI was NOT used:** Live VR flight testing, bug reproduction, `Player.log` diagnostics, and all feature/realism/cockpit workflow decisions were performed and directed by a human pilot. Zero AI-generated models, textures, or audio exist in this mod.
