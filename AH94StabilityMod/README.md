# AH-94 Dragonfly FMC & Center-Stick Stability Mod

**Target:** VTOL VR v1.13+ (`ModLoader.Framework` / Harmony)  
**Aircraft:** Stock VTOL VR **AH-94 Dragonfly** (rear pilot & front CPG seats)  
**Multiplayer:** Client-side / Pilot Seat Safe

> **Pure Runtime Flight-Control Patch — Zero Original Assets:**  
> This repository contains no models, textures, audio, or VTOL VR game code. It is a pure-runtime Harmony flight-control & center-stick ergonomics patch for the stock AH-94 Dragonfly.

## Why Stock AH-94 Feels Squirrely on Center Stick

1. **8° Center-Stick Throw:** The stock `CenterStick` `VRJoystick` caps cyclic deflection at `±8°` (vs. `±28°` on the side stick), making millimeter VR wrist tremor command large cyclic rates.
2. **Undamped & Integral-Starved `FlightAssist` PIDs:** Stock AH-94 `FlightAssist` ships with `kd = 0` on pitch, roll, and yaw, tiny integral caps (`±7%–16%` authority) that saturate against main-rotor torque, tail-rotor roll moment, and asymmetrical ordnance, and cockpit SAS defaulting to **10% (MIN)** instead of full authority.
3. **High Target Rates & Unmixed Torque:** `2.5 / 2.0 / 2.5 rad/s` target rates with zero collective-to-tail torque feedforward or cross-coupled roll trim force constant manual left cyclic and left pedal compensation.

## Cockpit Controls (`MFD OPT`)

| Control | Function |
|---|---|
| **`OPT -> L1`** | Cycle FMC mode: **`ACAH`** (default — Attitude Command / Attitude Hold + low-speed Heading Hold + damped SAS + torque/roll mix) / **`SAS`** (damped rate SAS + expo + torque/roll mix) / **`RAW`** (stock AH-94 baseline for live A/B comparison) |
| **`OPT -> R1`** | Cycle Center-Stick cyclic throw: **`18°`** (default) / **`24°`** / **`12°`** / **`8°`** (stock) |
| **Cockpit SAS Knob** | Defaults to **FULL (`1.0`)** on spawn instead of `0.1`, still fully adjustable by hand |

## Features (`v1.0.0`)

- **Ergonomic Center-Stick Deflection & Input Shaping (`AH94StabilityPatch.cs`, `AH94StabilityLogic.cs`):** Widens center-stick cyclic throw from `±8°` to `±18°` (cyclable `18°/24°/12°/8°`), widens yaw twist limit to `±32°`, and applies smooth exponential input shaping with small hover deadzones to filter VR hand tremor.
- **Damped Rate SAS & Full-Authority Trim PIDs:** Adds real derivative damping (`kd = -0.14` pitch/roll, `-0.12` yaw in VTOL VR's negated `errorVel` sign convention), scales max commanded rates (`1.35 / 1.65 / 1.35 rad/s`), and expands integral trim caps (`±64%` pitch, `±81%` roll, `±96%` yaw) so hover and cruise require zero continuous stick/pedal pressure.
- **Collective-to-Tail Torque & Roll Feedforward:** Dynamically cancels main-rotor reaction torque (`-y` anti-torque pedal mix scaled by collective and rotor RPM) and tail-rotor translating/rolling moment (`+z` left-roll trim + airspeed-blended turn coordination).
- **Apache-Style ACAH & Low-Speed Heading Hold:** Captures desired pitch/bank attitude on cyclic release (`±28°` pitch / `±35°` bank window) and holds heading below `35 m/s` when pedals are centered, yielding cleanly to VTOL VR's `HVR`, `ALT`, `HDG`, and `NAV` autopilot modes and restoring all stock values cleanly on unload.

## Building & Testing

```powershell
dotnet build AH94StabilityMod.csproj -c Release
pwsh -NoProfile -NonInteractive -File tests/StabilityTests.ps1
```

## AI Usage & Testing Disclosure

- **Where AI was used:** C# Harmony patch implementation, Unity asset/IL flight-model inspection, offline PID/trim verification scripts, and documentation formatting.
- **Where AI was NOT used:** Live VR flight testing, handling feedback, bug reproduction, and control feel direction were performed by a human pilot. Zero AI-generated models, textures, or audio exist in this mod.
