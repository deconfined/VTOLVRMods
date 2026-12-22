# AGM-89 Seaskim Evasive Fix

**Steam Workshop:** [3854414086](https://steamcommunity.com/sharedfiles/filedetails/?id=3854414086)  
**Target:** VTOL VR v1.13+ (`ModLoader.Framework` / Harmony)  
**Dependencies:** None (works across all vanilla and custom aircraft in SP and MP)

A lightweight, standalone Harmony patch fixing vanilla VTOL VR's **AGM-89** anti-ship cruise missile in **Seaskim Evasive** terminal guidance mode, while leaving **Direct**, **SeaSkim**, and **Popup** modes completely untouched.

## Version History

### v1.0.0 — Initial Release
- **Improved Moving-Ship Radar Acquisition (`AGM89SeaskimPatch.cs`):** Upgrades Seaskim Evasive terminal radar search parameters so moving naval targets are reliably acquired well before overflight.
- **Safe High-Altitude Pushover & Flare Envelope:** Enforces a smooth parabolic descent and sea-level pullout so high-altitude launches (20,000 ft+) never nose-dive into the ocean.
- **3D Aerodynamic Lift-Vector Evasive Weave:** Replaces the unstable lateral-offset weave with smooth ±22° sea-skimming S-turns that preserve lift and maintain constant wave-skimming altitude.
- **Anti-Orbit Breakout & Waterline Strike:** Prevents endless ship-orbiting loops and aligns cleanly for a waterline hull impact.

### v1.0.1 — Busy Sessions & Restart Cleanup

This patch gives the fixes already included in the v1.0.0 GitHub build a distinct version number.

- **Busy Sessions:** Tracking more than 128 game objects no longer resets all active state.
- **Session Cleanup:** The mod clears leftover session data on restart or unload.
- **Compatibility Warnings:** The mod no longer repeats the same warning on incompatible game versions.

## Building

```powershell
dotnet build AGM89SeaskimFix.csproj -c Release
```

## AI Usage & Testing Disclosure

- **Where AI was used:** C# Harmony patch implementation assistance, static IL inspection of VTOL VR's anti-ship guidance logic, offline trajectory/math verification scripts, and Workshop presentation/documentation formatting.
- **Where AI was NOT used:** Live VR flight testing, reproducing splashdowns/overflies/orbit loops, `Player.log` telemetry diagnostics, and all flight-profile tuning decisions were performed and directed by a human pilot. Zero AI-generated models, textures, or audio exist in this mod.
