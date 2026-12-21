# Radar Guidance Realism (Pulse-Doppler Clutter & MDV)

A lightweight, standalone VTOL VR realism mod that enforces **Pulse-Doppler Mainlobe Clutter (MLC)** and **Minimum Detectable Velocity (MDV)** filtering across air-to-air radars and radar-guided air-to-air missiles (`AIM-120`, `AIM-7`, `AIM-54`, `AIM-260`, `R-77`) on all vanilla and modded aircraft.

## What It Fixes
In stock VTOL VR, parked aircraft sitting on airfields or carrier decks can still be detected and locked by air-to-air radars and radar-guided AAMs because `minDopplerFactor` floors ground-clutter attenuation at `0.0125` (non-zero), `HPEquipRadarML.IsTSCTargetValid` never checks landed/speed state, and active/maddog AAM seekers (`LockingRadar` / `Missile.FilterRadarReacquire`) have no MDV gate.

### Key Behaviors
- **Parked & Taxiing Aircraft Rejection:** Aircraft sitting on runways, aprons, or moving aircraft carriers (`< 22 m/s` / `~43 kt` surface-relative speed, or below radial MDV while grounded) cannot be detected by A/A search radars, locked in STT/TWS, fired on via TSD/Link-16 AAM datalink, or acquired by pitbull/maddog AAM seekers.
- **Takeoff Roll Breakout:** Once a rolling aircraft clears both taxi speed and radial MDV (`25 m/s` / `~49 kt` for fighter/SAM radars; `22 m/s` / `~43 kt` for active AAM seekers) along the radar line of sight, it breaks cleanly out of ground clutter.
- **Look-Down Pulse-Doppler Notch with Track-Memory Coasting:** Airborne targets flying perpendicular against close terrain/sea clutter (`<= 8 km` behind target) below the look-down MLC notch (`18 m/s` radar / `15 m/s` AAM seeker, scaled by clutter density) drop STT/TWS/seeker locks after a realistic `1.0 s` track-memory coast window (`0.45 s` after landing and stopping). Look-up targets against clear sky are never affected.
- **Helicopter Rotor Modulation (HERM):** Airborne helicopters with spinning main rotors (`>= 80 RPM`) and landed helicopters spooled up to flight power (`>= 220 RPM`) break out of the zero-Doppler bin via blade-tip Doppler; cold/parked helicopters remain hidden in clutter.
- **GND SAR Support & Zero Collateral Damage:** Ground-capable radars (`AH-94` Longbow FCR, `F-16`/`F-22` GND SAR), anti-ship radar missiles (`AGM-89`, `AGM-161`), ground vehicles, and ships are completely untouched — and parked aircraft (including static mission-placed airframes without `FlightInfo`) route cleanly onto GND SAR displays as lockable surface targets.

## Compatibility
- Works with all stock VTOL VR aircraft and custom aircraft mods (`F-16C/D`, `F-22A`, `A-10D`, etc.).
- Composes cleanly with `F16RealismMod`, `F22RealismMod`, `IRGuidanceRealism`, and `AGM89SeaskimFix`.
- Pure runtime C# Harmony patches — modifies zero base game assets and unloads cleanly.

## AI-Assisted Development Disclosure
This mod was designed, implemented, and tested with AI assistance (coding and analysis tools), with all mechanics verified against VTOL VR's assemblies and offline regression tests.
