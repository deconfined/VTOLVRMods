# Radar Guidance Realism (Pulse-Doppler Clutter & MDV)

A lightweight, standalone VTOL VR realism mod that enforces **Pulse-Doppler Mainlobe Clutter (MLC)** and **Minimum Detectable Velocity (MDV)** filtering across air-to-air radars and radar-guided air-to-air missiles (`AIM-120`, `AIM-7`, `AIM-54`, `AIM-260`, `R-77`) on all vanilla and modded aircraft.

## What It Fixes
In stock VTOL VR, parked aircraft sitting on airfields or carrier decks can still be detected and locked by air-to-air radars and radar-guided AAMs because `minDopplerFactor` floors ground-clutter attenuation at `0.0125` (non-zero), `HPEquipRadarML.IsTSCTargetValid` never checks landed/speed state, and active/maddog AAM seekers (`LockingRadar` / `Missile.FilterRadarReacquire`) have no MDV gate.

## Changes since v1.0.0

### Home-on-jam (HOJ)

The AIM-120C, AIM-120D, AIM-260A JATM and AIM-424 Malice can search for a radar contact along a jammer bearing while still receiving the signal. After three seconds of flight, the missile can try to acquire a radar lock without waiting for the jammer to stop. A bearing alone does not identify the aircraft or guarantee a lock. If the signal drops, the game's normal reacquisition behavior takes over.

The AIM-120C keeps its one-way datalink. The AIM-54 and AIM-7 retain their stock HOJ behavior. JATM and Malice work without Radar Guidance Realism, using the game's native HOJ behavior.

On the F-16 and F-22A, each modern missile's status appears in place of its countdown below the angle-of-attack readout. The HUD keeps warnings and HOJ signal strength visible and leaves the upper-left column for weapon, EW and selected-target information. A friendly lock during handoff is logged with `(HOJ)`; this does not prevent friendly fire.

### Active radar seekers and chaff (v1.1.0)

- **Friendly fire is possible.** Active seekers no longer discard contacts by team. A guided missile compares position and motion with its predicted track. A missile searching without an assigned target (maddog) favors the strongest eligible radar return. Neither guarantees that the selected aircraft is hostile.
- Friendly acquisitions appear in `Player.log` as `BLUE-ON-BLUE active seeker lock`. This records a lock, not a confirmed hit.
- Frequency-hopping radars and active missile seekers distinguish moving targets from chaff more effectively. The effect weakens near the Doppler notch.

### AIM-120D, AIM-260A and AIM-424 (v1.2.0)

- **Shared HUD:** up to four missiles appear together, ordered by estimated time to impact. `+N DL` counts additional missiles. `DL` means datalink, `RTG` retargeted, `ACT` active seeker lock, `HOJ` home-on-jam, and `INS` no active datalink.
- **JATM and Malice motor phase:** `P1` covers launch and the coast before relight. `P2*` appears when the motor actually fires again. After burnout, `P2` stays on the row. Seeker activation alone does not change the phase. The AIM-120D and missiles without motor telemetry have no phase label.
- **Conditional retargeting:** before the seeker takes over, a linked missile can switch to a different eligible hostile air track selected on the TSD if its original target is destroyed or lost. Changing selection alone does not redirect a missile with a valid target.
- **Adaptive loft:** the missile adjusts its climb based on range, altitude and missile type, then flattens its flight path near the target or when the seeker takes over.
- **Malice handoff:** a weak or aging datalink track can start radar search early. `ACT` still means a radar lock, not just a search. The missile stops lofting on final approach and compares radar returns against the assigned track. Friendly fire remains possible.

Older missiles such as the AIM-120C, AIM-54 and AIM-7 do not gain these features. The shared radar and active-seeker changes still apply where supported.

## Ground clutter and track memory (v1.0.0)
- **Parked & Taxiing Aircraft Rejection:** Aircraft sitting on runways, aprons, or moving aircraft carriers (`< 22 m/s` / `~43 kt` surface-relative speed, or below radial MDV while grounded) cannot be detected by A/A search radars, locked in STT/TWS, fired on via TSD/Link-16 AAM datalink, or acquired by pitbull/maddog AAM seekers.
- **Takeoff Roll Breakout:** Once a rolling aircraft clears both taxi speed and radial MDV (`25 m/s` / `~49 kt` for fighter/SAM radars; `22 m/s` / `~43 kt` for active AAM seekers) along the radar line of sight, it breaks cleanly out of ground clutter.
- **Look-Down Pulse-Doppler Notch with Track-Memory Coasting:** Airborne targets flying perpendicular against close terrain/sea clutter (`<= 8 km` behind target) below the look-down MLC notch (`18 m/s` radar / `15 m/s` AAM seeker, scaled by clutter density) drop STT/TWS/seeker locks after a realistic `1.0 s` track-memory coast window (`0.45 s` after landing and stopping). Look-up targets against clear sky are never affected.
- **Helicopter Rotor Modulation (HERM):** Airborne helicopters with spinning main rotors (`>= 80 RPM`) and landed helicopters spooled up to flight power (`>= 220 RPM`) break out of the zero-Doppler bin via blade-tip Doppler; cold/parked helicopters remain hidden in clutter.
- **GND SAR support:** Ground-capable radars (`AH-94` Longbow FCR, `F-16`/`F-22` GND SAR) can still pick up parked aircraft, including static mission aircraft without `FlightInfo`, as surface targets. The air-to-air clutter filters do not apply to ground imaging or anti-ship missiles.

## Compatibility
- Works with all stock VTOL VR aircraft and custom aircraft mods (`F-16C/D`, `F-22A`, `A-10D`, etc.).
- Composes cleanly with `F16RealismMod`, `F22RealismMod`, `IRGuidanceRealism`, and `AGM89SeaskimFix`.
- Pure runtime C# Harmony patches — modifies zero base game assets and unloads cleanly.

## AI-Assisted Development Disclosure
This mod was designed, implemented, and tested with AI assistance (coding and analysis tools), with all mechanics verified against VTOL VR's assemblies and offline regression tests.
