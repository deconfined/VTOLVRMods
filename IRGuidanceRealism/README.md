# IR Guidance Realism

A comprehensive infrared (IR) seeker and guidance physics overhaul for **VTOL VR**. Replaces vanilla VTOL VR's flat aspect signatures, binary cloud cutoffs, square-wave flares, and missing solar/clutter physics with five unified, physically grounded IR realism systems — calibrated directly against VTOL VR v1.13's native missiles, engines, and OverCloud weather presets.

## Five Pillars of IR Realism

### 1. Seeker-Generation Tiered Solar IR & Water Sun-Glint
- **Lock and fire into the sun, or use the sun defensively to spoof incoming IR missiles.**
- Works automatically across every vanilla and modded IR missile by deriving seeker generation purely from native `HeatSeeker` characteristics (`allAspect`, `ccm`, `seekerFOV`, `sensitivity`) — zero hardcoded prefab names:
  - **Gen 1 Rear-Aspect SWIR (`AIM-9E`, `ASF-SRM-RA`):** Uncooled PbS short-wave IR (1–3 µm). Extremely sun-hungry; crossing near the sun breaks lock reliably beyond ~450–720 m.
  - **Gen 2 Early All-Aspect / MANPADS (`MANPAD`, `HVAvengerSAM`, `APCIRSAM`, `ASF-SRM`):** Strongly vulnerable to pulling across the solar disc.
  - **Gen 3 Cooled MWIR (`AIM-9`, `AIM-9+`, `AIM-92` Stinger):** Holds close afterburner merges, but mid-range shots or throttling back to idle and crossing the sun reliably break lock.
  - **Gen 4 Modern IIR (`AIRS-T`, `AIM-9X`):** Focal-plane imaging discrimination. Still acquires the bare solar disc if pointed directly at the sun with nothing else in view, while strongly resisting sun-spoofing against actively tracked jets.
- **Full Environmental Solar Physics:** Resolves live OverCloud orbital sun (including solar eclipses) and legacy `EnvironmentManager` daytime suns (ignoring moonlight), Kasten-Young atmospheric airmass extinction by sun elevation and altitude, solar disc + forward-scattering aureole falloff, lever-arm-free angular centroid blending, and terrain/cloud/rain/fog occlusion.
- **Specular Ocean Sun-Glint:** Looking downward over open water near the sun's mirror reflection angle produces Fresnel grazing-boosted Cox-Munk sea-surface glare (blocked automatically by land/islands and clouds). Older SWIR/early MWIR seekers (`AIM-9E`, MANPADS, low-sun `AIM-9`) suffer water glint clutter while modern IIR seekers (`AIRS-T`, `AIM-9X`) reject it.

### 2. Realistic Airframe Aspect IR & Mach Aerodynamic Skin Heating
- Vanilla VTOL VR's `StdAircraftAspectHeat` is nearly flat (`front 1.00 / side 0.75 / rear 1.25`), making a cold subsonic jet brighter head-on than from the side.
- Replaces generic aircraft aspect response with realistic engine nozzle masking (**`front 0.35 / side 0.60 / rear 1.25`**), preserving rear-aspect combat envelopes while giving subsonic nose-on jets realistically shorter head-on lock ranges.
- **Supersonic Aerodynamic Kinetic Heating ($M^2$):** Adds all-aspect MWIR leading-edge/radome stagnation heating above Mach 0.50 (visible to cooled all-aspect MWIR/IIR seekers, invisible to early SWIR `!allAspect` seekers), so Mach 1.2–2.0 head-on fighters stay lockable at medium range just like real life.
- **Mod Compatibility:** Never overwrites custom `AspectHeat` assets (such as `F22RealismMod`'s `F22A_2DNozzleAspectHeat` or vanilla `F45LiftFanHeat`).

### 3. Continuous Cloud, Rain, Fog & Altitude IR Attenuation
- Replaces vanilla `HeatSeeker.VisCheck`'s hard binary cloud wall (100% up to optical depth `3.19`, 0% at `3.21`) with smooth **Beer-Lambert volumetric cloud transmittance** cached on `VisCheckUpdater`'s native cadence (zero extra raymarches).
- **Precipitation (Rain):** OverCloud rain realistically attenuates IR signatures below the cloud deck (~16–30% lock range reduction in heavy rain), while remaining crystal clear above the clouds.
- **Fog:** Uses OverCloud's exact `fogDensity^16` visual extinction scaled to MWIR (3–5 µm) inside the altitude-bounded fog layer.
- **Clear-Air Altitude Transmittance:** Humid sea-level air slightly attenuates IR over long ranges, while cold dry high-altitude air improves MWIR transmission.

### 4. MTV Flare Burn-Phase Curve & Kinematic Velocity-Gate IRCCM
- **Realistic Pyrotechnic Burn Curve:** Active `CMFlare`s follow a real MTV burn profile — rapid hot **ignition bloom** (0–0.75s, up to `1.40×` peak) followed by sustained burn and smooth burnout taper (`0.25×`), while leaving non-flare fires (`VehicleFire`, `PipeFire`, etc.) untouched.
- **Kinematic Velocity-Gate IRCCM:** Modern all-aspect seekers (`ccm > 1.05`) tracking a moving aircraft compare countermeasure velocity against the tracked target's velocity vector. Freshly ejected flares still near aircraft speed pass the gate; older flares decelerating rapidly behind the jet are progressively rejected.
- **Real-World Defensive Doctrine Rewarded:** Flying straight in full afterburner and popping a single flare will fail against `AIM-9+`, `AIRS-T`, and `AIM-9X`. Cutting afterburner to idle, breaking hard across the seeker line-of-sight, and timing flare salvos works authentically.

### 5. Look-Down Thermal Ground Clutter vs. Cold-Sky Contrast
- Looking **downward** against warm sunlit terrain raises the seeker's effective background noise floor (`minThreshold`), reducing look-down lock range — strongest on legacy SWIR/early MWIR seekers (`AIM-9E`, MANPADS: up to ~24% shorter look-down range in midday sun) and strongly subtracted on modern IIR (`AIRS-T`, `AIM-9X`).
- Cool nighttime terrain produces mild clutter; looking **upward into cold high-altitude sky** provides a subtle contrast improvement (~5% longer lock range).

## Solar Crossover Reference (`d₅₀`, Direct 0° Crossing)
Clear sky, 35° sun elevation, 3 km altitude, vs. twin-engine `FA-26B` (rear `1.25×`, subsonic head-on `0.35×`):

| Seeker / Missile | Bare Sun Margin | `d₅₀` Idle (Rear) | `d₅₀` MIL (Rear) | `d₅₀` AB (Rear) |
|---|---:|---:|---:|---:|
| **Gen 1 SWIR:** `ASF-SRM-RA` / `AIM-9E` | 1,690×–2,820× | 160–180 m | 415–460 m | 650–720 m |
| **Gen 2 Early AA:** `MANPAD` / `ASF-SRM` | 330×–1,010× | 270 m | 700 m | 1.09 km |
| **Gen 3 MWIR:** `AIM-9` | 351× | 460 m | 1.18 km | 1.84 km |
| **Gen 3+ IRCCM:** `AIM-9+` / `AIM-92` | 75×–228× | 565 m | 1.46 km | 2.28 km |
| **Gen 4 IIR:** `AIRS-T` | 220× | 820 m | 2.12 km | 3.32 km |
| **Gen 4+ IIR:** `AIM-9X` (`F22RealismMod`) | 8.2× | 4.25 km | 11.0 km | 17.2 km |

## Technical Notes & Compatibility
- **VTOL VR Mono Safe:** Uses 100% pure Harmony Prefix/Postfix patches (zero HarmonyX Transpilers, zero `out/ref __state`, zero `Reflection.Emit`) and zero per-frame heap allocations.
- **Clean Unload:** Disabling the mod restores vanilla behavior cleanly with zero mutated prefabs or leaked state.
- **Do not run alongside the older standalone `IRSunLock` mod** — `IRGuidanceRealism` fully supersedes it.
- **Multiplayer:** Tagged **Host Enforced** — all players in a multiplayer lobby must load this mod so IR seeker, weather extinction, and flare/IRCCM physics stay fair and consistent across clients.
- **Compatible with `F22RealismMod`** and other custom aircraft/weapon mods.

## Building & Testing
```powershell
dotnet build IRGuidanceRealism\IRGuidanceRealism.csproj -c Release
powershell -ExecutionPolicy Bypass -File IRGuidanceRealism\tests\IrGuidanceTests.ps1
```
