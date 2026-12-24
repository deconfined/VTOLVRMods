using System;
using UnityEngine;

namespace AIM424Malice
{
    // VTOL VR balance settings, not published motor specifications. The launcher and the
    // projectile use the same private DLZ clone; the Phoenix's sampled curves stay intact.
    internal static class MaliceFlight
    {
        internal const float PeakRange = 255f * 1852f;
        internal const float FirstBurn = 28f;
        internal const float SecondBurn = 15f;
        internal const float SecondPower = 18f;
        private const float NormalSearch = 22000f;
        private const float NormalError = 4500f;
        private const float UncertainError = 22000f;
        private const float DirectApproach = 32000f;

        // Pulse-2 CheckMiss overshoot cutoff (#4): only allow behind-missile miss detection
        // inside this distance while Pulse 2 is still waiting or burning.
        internal const float Pulse2OvershootRadiusMeters = 15000f;

        internal static void Configure(Missile missile)
        {
            // Propulsion & drag calibrated for Mach 5.0-5.8 high-altitude flight (~200-255 NM reach)
            // without Mach 8+ overspeed that outruns active seeker acquisition and steering authority.
            missile.mass = 0.6804f;
            missile.boostThrust = 28f;
            missile.boostTime = FirstBurn;
            // Native cruise would start immediately after boost, leaving no coast interval.
            missile.cruiseTime = 0f;
            missile.cruiseThrust = 0f;
            missile.goDumbOnLowEnergyCoast = false;
            missile.simpleDrag.area = 0.000045f;

            // Heavy LRAAM steering scaled for 680 kg mass (less twitchy than 152 kg AIM-260A,
            // crisp enough to track maneuvering BVR targets cleanly at Mach 5).
            missile.maxTorque = 40f;
            missile.maxTorqueSpeed = 380f;
            missile.steerMult = 6.2f;
            missile.maxAoA = 32f;
            missile.angularDrag = 14f;

            // Upgrade the AIM-54 donor's seeker while keeping its native HOJ antenna.
            SetSearch(missile, false);
            missile.pitbullFov = 55f;
            missile.aamSearchFov = 15f;
            missile.allowAutoHOJ = true;
            // Stock AIM-54 uses OriginalTarget, which checks `t == originalRadarTarget`.
            // VTOL VR only assigns originalRadarTarget on a hard radarLock (never on
            // datalink or TWS launches), which made FilterRadarReacquire reject 100% of
            // seeker detections on TSD datalink shots. Match AIM-120D / AIM-260A.
            missile.radarReacquireMode = Missile.RadarReacquireModes.ClosestHostile;

            var search = missile.aamSearchRadar;
            search.detectionRange = 28000f;
            search.transmissionStrength = 16000f;
            search.receiverSensitivity = 1800f;
            search.sweepFov = 55f;
            search.rotationRange = 55f;
            search.rotationSpeed = 900f;
            search.detectionDeltaTime = 0.08f;
            search.detectionPersistanceTime = 1.5f;
            search.freqHop = true;

            var lockRadar = missile.lockingRadar;
            lockRadar.maxRange = 25000f;
            lockRadar.fov = 55f;
            lockRadar.transmissionStrength = 16000f;
            lockRadar.receiverSensitivity = 1800f;

            // The HUD multiplies the sampled range by BOTH rangeScale and overallFactor
            // before correcting for target motion. Reserve the peak for higher altitude cells.
            var zone = missile.dlzData;
            zone.rangeScale = PeakRange;
            zone.overallFactor = 1f;
            zone.altitudeScale = 15000f;
            zone.avgVelocityRangeScale = PeakRange;
            zone.avgVelocityScale = 1650f;

            missile.navMode = Missile.NavModes.LeadTime;
            DefaultLoft(missile);
        }

        internal static void SetSearch(Missile missile, bool degraded)
        {
            // Start listening when the near edge of the uncertain track could be
            // inside the radar's reach. No change to detection or locking range.
            missile.pitbullRange = degraded ? missile.aamSearchRadar.detectionRange + UncertainError : NormalSearch;
            missile.aamSearchMaxError = degraded ? UncertainError : NormalError;
        }

        internal static bool Correlates(Vector3 origin, Vector3 estimate, Vector3 velocity,
            Vector3 contact, Vector3 contactVelocity, float lockRange)
        {
            Vector3 toContact = contact - origin;
            if (toContact.sqrMagnitude > lockRange * lockRange) return false;
            float error = (contact - estimate).sqrMagnitude;
            if (error <= NormalError * NormalError) return true;
            if (error > UncertainError * UncertainError) return false;

            // Don't trade a poor range estimate for a wide, unassigned search.
            // With no useful velocity cue require a closer bearing match.
            Vector3 cue = estimate - origin;
            if (cue.sqrMagnitude < 1f || toContact.sqrMagnitude < 1f) return false;
            bool moving = velocity.sqrMagnitude > 25f;
            if (Vector3.Angle(cue, toContact) > (moving ? 15f : 10f)) return false;
            return !moving || (velocity - contactVelocity).sqrMagnitude <= 200f * 200f;
        }

        private static void DefaultLoft(Missile missile)
        {
            missile.lowEnergyLoftAngle = 32f;
            missile.maxBallisticOffset = 95f;
            missile.maxLoftAltOverT = 15500f;
        }

        internal static void Approach(Missile missile, float range, bool locked, bool assigned)
        {
            missile.navMode = locked && assigned ? Missile.NavModes.Proportional : Missile.NavModes.LeadTime;
            if (assigned && (locked || range <= Mathf.Max(DirectApproach, missile.pitbullRange)))
            {
                // A positive altitude cap can rotate the lead point all the way
                // back to the line of sight during a steep descent. Zero disables
                // both that clamp and the donor's ballistic offset.
                missile.lowEnergyLoftAngle = 0f;
                missile.maxBallisticOffset = 0f;
                missile.maxLoftAltOverT = 0f;
            }
            else if (missile.maxBallisticOffset == 0f)
            {
                // A retarget or recovered range fix can put us back in midcourse.
                // Leave any active long-range adaptive loft profile alone.
                DefaultLoft(missile);
            }
        }

        internal static bool ClosePass(Vector3 separation, Vector3 relativeVelocity, float step, float radius)
        {
            float speedSquared = relativeVelocity.sqrMagnitude;
            float time = speedSquared > 0f
                ? Mathf.Clamp(-Vector3.Dot(separation, relativeVelocity) / speedSquared, 0f, step) : 0f;
            return (separation + relativeVelocity * time).sqrMagnitude < radius * radius;
        }

        /// <summary>
        /// Prevents VTOL VR's stock post-boost negative closing-rate CheckMiss from prematurely
        /// self-destructing a dual-pulse Malice while Pulse 2 is still in reserve or burning.
        /// Still permits genuine close-range overshoots behind the missile.
        /// </summary>
        internal static bool ShouldSuppressStockCheckMiss(
            PulseState pulseState,
            float ageSeconds,
            Vector3 missilePos,
            Vector3 missileVel,
            Vector3 targetPos)
        {
            if (pulseState == PulseState.Spent) return false;
            if (ageSeconds <= 3f) return true;

            Vector3 toTarget = targetPos - missilePos;
            bool behind = Vector3.Dot(missileVel, toTarget) < 0f;
            if (behind && toTarget.sqrMagnitude < Pulse2OvershootRadiusMeters * Pulse2OvershootRadiusMeters)
                return false;

            return true;
        }

    }

    internal enum PulseState { Waiting, Burning, Spent }
    internal enum RelightCause { None, Pitbull, Terminal, LowSpeed, CoastLimit }

    // Quickloads clone the missile, including this clock. Store elapsed game time rather
    // than a world timestamp so a reload cannot restart or prolong the second pulse.
    [Serializable]
    internal struct PulseClock
    {
        private const float MinimumCoast = 4f;
        private const float MaximumCoast = 85f;
        private const float TerminalSeconds = 25f;
        // Match the F-22 mod's AIM-260 game-speed fallback, independent of track availability.
        private const float LowSpeed = 520f;
        [SerializeField] private float ignition;
        [SerializeField] internal RelightCause Cause;

        internal PulseState State => ignition < 0f ? PulseState.Spent : ignition > 0f ? PulseState.Burning : PulseState.Waiting;

        internal PulseState Step(float motorAge, bool finished, bool pitbull, float timeToImpact, float speedSquared)
        {
            if (finished || ignition < 0f || (ignition > 0f && motorAge >= ignition + MaliceFlight.SecondBurn))
            {
                ignition = -1f;
                return PulseState.Spent;
            }
            if (ignition > 0f) return PulseState.Burning;

            float coast = motorAge - MaliceFlight.FirstBurn;
            if (coast < MinimumCoast) return PulseState.Waiting;
            if (pitbull) Cause = RelightCause.Pitbull;
            else if (timeToImpact > 0f && timeToImpact <= TerminalSeconds) Cause = RelightCause.Terminal;
            else if (speedSquared < LowSpeed * LowSpeed) Cause = RelightCause.LowSpeed;
            else if (coast >= MaximumCoast) Cause = RelightCause.CoastLimit;
            else return PulseState.Waiting;

            ignition = motorAge;
            return PulseState.Burning;
        }
    }
}
