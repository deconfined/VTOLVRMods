using System;
using UnityEngine;

namespace AIM260JATM
{
    // Ballistically matched to F22RealismMod's calibrated AIM-260A JATM dual-pulse profile
    // so every platform (F/A-26B, F-45A, EF-24G, F-16C, F-22A) fires an identical JATM.
    internal static class JatmFlight
    {
        internal const float MassTonnes = 0.152f;
        internal const float Pulse1BoostThrust = 29f;
        internal const float Pulse1BoostTime = 4.5f;
        internal const float Pulse1CruiseThrust = 7.0f;
        internal const float Pulse1CruiseTime = 7.5f;
        internal const float Pulse1TotalTime = Pulse1BoostTime + Pulse1CruiseTime; // 12.0 s
        internal const float SecondPower = 16.5f;
        internal const float SecondBurn = 6.5f;
        internal const float PeakRangeMeters = 232500f; // ~125.5 NM calibrated DLZ scale
        internal const float Pulse2OvershootRadiusMeters = 12000f;

        internal static void Configure(Missile missile)
        {
            missile.mass = MassTonnes;
            missile.boostThrust = Pulse1BoostThrust;
            missile.boostTime = Pulse1BoostTime;
            missile.cruiseThrust = Pulse1CruiseThrust;
            missile.cruiseTime = Pulse1CruiseTime;
            missile.goDumbOnLowEnergyCoast = false;
            missile.simpleDrag.area = 0.000072f;

            // Wingless lifting-body high-Mach steering tuned for 152 kg mass
            missile.maxTorque = 14f;
            missile.maxTorqueSpeed = 340f;
            missile.steerMult = 4.6f;
            missile.maxAoA = 32f;
            missile.angularDrag = 10f;

            // Compact X/Ku-band AESA active seeker + HOJ
            missile.pitbullRange = 18000f;
            missile.pitbullFov = 55f;
            missile.aamSearchFov = 14f;
            missile.aamSearchMaxError = 4000f;
            missile.allowAutoHOJ = true;
            missile.canRadarTWS = true;
            missile.canCommandGuidance = true;
            missile.radarReacquireMode = Missile.RadarReacquireModes.ClosestHostile;

            var search = missile.aamSearchRadar;
            search.detectionRange = 24000f;
            search.transmissionStrength = 14000f;
            search.receiverSensitivity = 1600f;
            search.sweepFov = 55f;
            search.rotationRange = 55f;
            search.rotationSpeed = 900f;
            search.detectionDeltaTime = 0.08f;
            search.detectionPersistanceTime = 1.5f;
            search.freqHop = true;

            var lockRadar = missile.lockingRadar;
            lockRadar.maxRange = 20000f;
            lockRadar.fov = 55f;
            lockRadar.transmissionStrength = 14000f;
            lockRadar.receiverSensitivity = 1600f;

            var zone = missile.dlzData;
            zone.rangeScale = PeakRangeMeters;
            zone.overallFactor = 0.95f;
            zone.altitudeScale = 13500f;
            zone.avgVelocityRangeScale = PeakRangeMeters;
            zone.avgVelocityScale = 1756.2f;

            // High-altitude default loft (dynamically flattened in terminal phase by RadarGuidanceRealism).
            missile.lowEnergyLoftAngle = 28f;
            missile.maxBallisticOffset = 95f;
            missile.maxLoftAltOverT = 13000f;
        }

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
    internal enum RelightCause { None, Pitbull, TerminalRange, TerminalTti, LowSpeed, CoastLimit }

    [Serializable]
    internal struct JatmPulseClock
    {
        private const float MinimumCoast = 2.0f;
        private const float MaximumCoast = 55.0f;
        private const float TerminalRangeMeters = 19000f;
        private const float TerminalTtiSeconds = 14.0f;
        private const float LowSpeedMps = 520f;

        [SerializeField] private float ignition;
        [SerializeField] internal RelightCause Cause;

        internal PulseState State => ignition < 0f ? PulseState.Spent : ignition > 0f ? PulseState.Burning : PulseState.Waiting;

        internal PulseState Step(
            float motorAge,
            bool finished,
            bool pitbull,
            float rangeMeters,
            float timeToImpact,
            float speedSquared)
        {
            if (finished || ignition < 0f || (ignition > 0f && motorAge >= ignition + JatmFlight.SecondBurn))
            {
                ignition = -1f;
                return PulseState.Spent;
            }
            if (ignition > 0f) return PulseState.Burning;

            float coast = motorAge - JatmFlight.Pulse1TotalTime;
            if (coast < MinimumCoast) return PulseState.Waiting;

            if (pitbull) Cause = RelightCause.Pitbull;
            else if (rangeMeters > 0f && rangeMeters <= TerminalRangeMeters) Cause = RelightCause.TerminalRange;
            else if (timeToImpact > 0f && timeToImpact <= TerminalTtiSeconds) Cause = RelightCause.TerminalTti;
            else if (speedSquared < LowSpeedMps * LowSpeedMps) Cause = RelightCause.LowSpeed;
            else if (coast >= MaximumCoast) Cause = RelightCause.CoastLimit;
            else return PulseState.Waiting;

            ignition = motorAge;
            return PulseState.Burning;
        }
    }
}
