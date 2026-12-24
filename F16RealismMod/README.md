# F-16C/D Block 70/72 Realism & Avionics Expansion

**Steam Workshop:** [3854415833](https://steamcommunity.com/sharedfiles/filedetails/?id=3854415833)  
**Target:** VTOL VR v1.13+ (`ModLoader.Framework` / Harmony)  
**Dependencies:** [F-16C Viper (3346173029)](https://steamcommunity.com/sharedfiles/filedetails/?id=3346173029) and [Custom Aircraft v1.13 Adapter (3854413030)](https://steamcommunity.com/sharedfiles/filedetails/?id=3854413030)  
**Multiplayer:** Host Enforced

> **Pure Runtime Realism Patch — Zero Original Assets or Code:**  
> This repository contains **no assets, 3D models, textures, audio, asset bundles, or source/compiled code from the original F-16C Viper mod in any form**. It is strictly a pure-runtime Harmony realism & avionics patch running on top of the original mod.

## Original Aircraft Credits

All F-16C 3D models, cockpit, textures, audio, flight systems, and base aircraft work belong 100% to **Cmbersome**, **Microsoft Word (NotBoris)**, **Danku**, and **Dubya** on the original [F-16C Viper (3346173029)](https://steamcommunity.com/sharedfiles/filedetails/?id=3346173029) mod.

## Block 70/72 Cockpit Controls Quick Reference

| System | MFD Path / Button | Function |
|---|---|---|
| **AN/APG-83 SABR AESA** | `RADAR -> L1` | Cycle `AIR` / `GND` GPU SAR mode |
| **AN/APG-83 LPI** | `RADAR -> T3` | Starts at `LPI+`. Select `LPI-` for normal power. |
| **Four-bar AIR search** | `RADAR -> B3` or `OPT -> L3` | Switch between nose-following `FORWARD` and manual `SLEW`. B3 shows bar count and scan center relative to the horizon. Both modes retain four bars. |
| **Elevation recenter** | `RADAR -> B4` in `SLEW` | While stopped or airborne, move the throttle thumbstick vertically to adjust elevation. After steering or taxiing, release it to neutral first. `CTR` requests 0° without changing azimuth or the saved mode. |
| **SAR GPS Send / TGP** | `RADAR -> B3 / B4` (in `GND`) | `GPS-S` (`B3`) & `TGP` slew (`B4`) for locked, hovered, or cursor SAR ground points |
| **Fused HSD / TSD** | `MFDHome -> T2 (TSD)` | Block 70 correlated HSD across `MFD1`, `MFD2`, and `Tall_MFD` |
| **Received jamming** | `TSD -> R1 (HOJ)` | Tag a single amber `J` line or slew to a particular bearing first. Click favors an overlapping track; R1 favors the line. Cyan `H` follows the native receiver. `CLR` releases the tag. No range or IFF is implied. |
| **CPD Mini-SMS Strip** | `Tall_MFD` lower pane (`ADI` bezel button toggles backup ADI/HSI) | Live Block 70 stores planform, outboard wingtip rails (`1`/`9`), chin/centerline pods, `RDY`/`SAFE`, gun & `CFT`/`CAT I/III` |
| **Viper Shield EW** | `MFDHome -> T3 (EW)` | Internal AN/ALQ-254(V)1 mode (`DRFM / A-SAM / A-AIR / MAN / STBY`), XMIT consent, TX1/TX2 |
| **ALQ-184 pod (HP 6)** | `EW -> L5 (POD)` | A newly fitted pod starts in `AUTO` with Viper Shield. `L1` selects independent `MAN` control. The cockpit `JAMMER` switch controls power; `XMIT` and `STOP` control transmission. |
| **Auto-GCAS / ACAS** | `OPT -> L5` | Cycle `AGCAS: NORM / LOW / OFF` (also governs Auto-ACAS & deep-stall recovery) |
| **Block 70 / 72 Engine** | `OPT -> R5` | Switch `B70 GE` (`F110-GE-129`) / `B72 PW` (`F100-PW-229 EEP`) |
| **450-gal CFTs** | Rearming Bay `E12 (CFT)` | Mount/unmount dorsal 450-gal Conformal Fuel Tanks (`+1,703 L`, `+270 kg` dry, live weight & TWR) |

## Version History

### v2.0.0 — Full F-16C/D Block 70/72 (F-16V) Upgrade
- **AN/APG-83 SABR AESA Radar (`AnApg83RadarPatch.cs`):**
  - Replaced the base mod's donor `FA-26B` mech-scan parameters with AESA detection/lock range (`105 km` search, `85 km` lock), electronic scan agility (`260°/s`), native frequency-hopping ECCM (`freqHop = true`), elevated chaff rejection, and `LPI+ / LPI-` toggle on `RADAR -> T3`.
  - Added native `AIR / GND` GPU SAR mode (`RADAR -> L1`) with widened Spotlight SAR zoom (`7.0`), 120° 1:1 PPI alignment, `GPS-S` (`B3`) and `TGP` slew (`B4`) for locked, hovered, or cursor ground points, preserved `AIR` `HEAD` (`R5`) and `BORE` (`R4`), automatic `A/A` radar missile lock gating rejecting GND/surface locks, and simultaneous interleaved A/A + background SAR/GMTI/Sea-Search tracking into the fused TSD.
- **Internal AN/ALQ-254(V)1 Viper Shield EW (`ViperShieldEwPatch.cs`):**
  - Installed an internal 360° Low/Mid/High-band DRFM self-protection jammer into `ElectronicWarfareController.onboardJammers` (freeing centerline `HP 6` for a 300-gal tank or Legion Pod), cleared `disableRadarOnJam` / `disableLockOnJam` for simultaneous APG-83 + EW operation, upgraded native `ModuleRWR` to Digital RWR precision (`0.12°`, `0.08°` with `HTS`), and added a dedicated `EW` MFD page (`MFDHome -> T3`).
- **Fused Block 70 HSD/TSD, 6×8" CPD Mini-SMS & JHMCS II Cueing (`ViperHsdTsdPatch.cs`, `ViperCpdSmsPatch.cs`):**
  - Added a native correlated `TSD` page (`MFDHome -> T2`) backed by `TacticalSituationController`, fusing APG-83 A/A, interleaved SAR/GMTI, Viper Shield DRWR, Sniper XR TGP, Legion Pod IRST21, GPS targets, and Link-16 datalink with strict source precedence (`AESA > TGP > IRST > L16 > DRWR > RWR`).
  - Features an expanded `77×76` unclipped `±60°` `DEP` / `360°` `CNTR` scope with compact flush OSBs, full SOI thumbstick cursor + `DESIG` / `LOCK` (true STT handoff) / `JAM` / `TGP` / `GPS-S` / `DECL`, and a collimated HUD/JHMCS II target diamond with off-boresight arrow.
  - Seeing a contact out of the cockpit does not add or refresh a TSD track. Sensor reports and Link 16 still do, including Sniper XR `TGP` and Legion Pod `IRST` tracks.
  - HUD and JHMCS use the same label beside the selected target. The source letter and compass bearing (`I 179°`) sit above slant range (`24.5 NM`). The text switches sides as you turn so the marker stays nearer the center of your view. **A** is air radar, **S** surface radar, **E** Viper Shield, **T** Sniper XR, **I** Legion Pod, **O** a retained optical fix and **L** Link 16. Bearing-only reports, including received jammer bearings (`H 174°`), omit range. EW status stays below the weapon count.
  - Added a live Block 70 **Mini-SMS** lower pane to the 6×8" Center Pedestal Display (`Tall_MFD`), displaying wingtip rails (`1`/`9`), underwing pylons, chin pods (`5L`/`5R`), centerline tank, live remaining stores, selected weapon highlight, `RDY`/`SAFE` badge, gun rounds, and `CFT`/`CAT I/III` state (with left-bezel `ADI` toggle back to the backup digital ADI/HSI).
- **AN/ASG-34 Legion Pod IRST21 (`F16IrstSystem.cs`, `F16LoadoutPatch.cs`):**
  - Added equippable Legion Pod (`HP 5` or `HP 6`) providing passive, RWR-invisible long-range air-to-air infrared search and track using aspect, supersonic kinetic skin heating, altitude transmittance, and terrain LOS, feeding tracks straight into the fused HSD/TSD.
- **Block 70/72 Propulsion, Functional 450-gal CFTs, DFLCC & RCS (`F16EngineAndAirframePatch.cs`):**
  - Repaired dangling `AutoPilot.engines` (`VTOL4` Kestrel references → `f16-Engine`) and raised `OverGWarning.maxG` from `8.0G` to `9.0G`.
  - Added Block 70 `F110-GE-129` / Block 72 `F100-PW-229 EEP` DEEC spool & F-16 NSI Mach-2.05 curves (`OPT -> R5`), clean reinforced `20,300 lb` (`9.207 t`) airframe baseline, dedicated rearming-bay **`E12 (CFT)`** mountpoint for 450-gal Conformal Fuel Tanks (`+1,703 L` fuel, `+270 kg` dry / `+1,700 kg` full mass, `+0.0025` drag, live rearming-bay weight & TWR, non-jettisonable; no dorsal 3D mesh under the zero-asset policy), DFLCC CAT I/III AoA-scheduled G-limiting, and size-proportional external store RCS.
- **Block 70/72 Weapons & Base Fixes (`F16LoadoutPatch.cs`, `Aim9XRealismPatch.cs`, `F16WeaponGuidancePatch.cs`):**
  - Enabled `allowDatalink = true` on `AIM-120D` and `AIM-120C` rails, enabled JHMCS `useVrHead = true` and full live unload restoration on `AIM-9X Block II`, upgraded Sniper XR lock range (`65 km`), fixed `Viper370Gal` description & `APKWS II` labels, and fixed `CBU-97 x2` fallback lug symmetry.
  - Added `IRIS-T (AIRS-T)`, `GBU-54 LJDAM x1/x2` (dual GPS + live ownship/buddy laser terminal homing), and `AGM-88E AARGM` (enhanced INS + active MMW terminal homing against shutdown SAM radars).
- **Auto-ACAS & Auto Deep-Stall Recovery (`AutoGcasSystem.cs`):**
  - Extended predictive Auto-GCAS with 3D CPA **Auto-ACAS** mid-air collision avoidance (`TRAFFIC` / `AUTO ACAS`, strictly subordinate to terrain Auto-GCAS) and Block 60/70 **Auto Deep-Stall Recovery** (`DEEP STALL`).

### v1.0.1 — Smoother Auto-GCAS Handoff and Reload Fixes
- Smooth Auto-GCAS pilot control handoff, clean unload clearing HUD/control inputs, and clean aircraft reload restoration.

### v1.0.0 — Initial Release (Block 50+)
- Added `AIM-120D`, `GBU-38 x1`, `GBU-53/B x4`, `CBU-97 x2`, `M61A1` & `Sniper XR` label fixes, `AIM-9X Block II` realism, and predictive Auto-GCAS.

## Building

```powershell
dotnet build F16RealismMod.csproj -c Release
```

## AI Usage & Testing Disclosure

- **Where AI was used:** C# Harmony patch implementation assistance, reflection plumbing, static IL/asset inspection, offline verification scripts, and Workshop presentation/documentation formatting.
- **Where AI was NOT used:** Live VR flight testing, loadout verification, `Player.log` diagnostics, and realism/design direction were performed and directed by a human pilot. Zero AI-generated models, textures, or audio exist in this mod.
