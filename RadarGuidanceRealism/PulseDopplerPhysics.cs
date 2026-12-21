using System;
using UnityEngine;

namespace RadarGuidanceRealism
{
    public enum ClutterRejectReason
    {
        None = 0,
        ParkedInGroundClutter = 1,
        LookDownDopplerNotch = 2
    }

    public struct AirTargetKinematicSample
    {
        public Vector3 RadarPosition;
        public Vector3 TargetPosition;
        public Vector3 TargetWorldVelocity;
        public Vector3 SurfaceVelocity;
        public bool HasFlightInfo;
        public bool IsLanded;
        public float HeightAglMeters;
        public bool HasHeightAgl;
        public float RotorRpm;
        public bool InGroundClutter;
        public float GroundClutterDistMeters;
        public bool IsMissileSeeker;
    }

    public struct ClutterEvaluation
    {
        public bool Rejected;
        public ClutterRejectReason Reason;
        public bool EffectiveGrounded;
        public bool HermRotorBreakout;
        public float SurfaceSpeedMps;
        public float RadialSpeedMps;
        public float EffectiveMdvMps;
    }

    /// <summary>
    /// Pure Pulse-Doppler Mainlobe Clutter (MLC) and Minimum Detectable Velocity (MDV) math.
    /// Zero Unity scene dependencies so every regime can be verified offline.
    /// </summary>
    public static class PulseDopplerPhysics
    {
        // Grounded aircraft below this surface-relative speed (~43 kt) are parked or taxiing
        // and stay buried inside mainlobe ground/deck clutter from every aspect angle.
        public const float ParkedSurfaceSpeedMps = 22.0f;

        // Grounded aircraft accelerating down a runway must also exceed radial MDV along the
        // radar LOS before breaking out of zero-Doppler surface clutter.
        public const float GroundedMdvRadarMps = 25.0f;     // ~49 kt (fighter / SAM A/A radar)
        public const float GroundedMdvSeekerMps = 22.0f;    // ~43 kt (active AAM seeker)

        // Fallback ground-proximity envelope for static/AI aircraft actors lacking FlightInfo.
        public const float StaticGroundProximityAltM = 18.0f;

        // Airborne look-down MLC notch base width (narrower than parked tarmac clutter because
        // the target is spatially separated from the ground patch behind it).
        public const float AirborneNotchBaseRadarMps = 18.0f;   // ~35 kt
        public const float AirborneNotchBaseSeekerMps = 15.0f;  // ~29 kt

        // Only strong look-down terrain/sea clutter within this behind-target distance triggers
        // hard zero-Doppler rejection; far-away background terrain fades smoothly to 0.
        public const float StrongClutterFullDistM = 600.0f;
        public const float StrongClutterFadeMaxDistM = 8000.0f;

        // Helicopter Rotor Modulation (HERM): spinning main rotor tips (~180-220 m/s at flight RPM)
        // generate strong Doppler sidebands that break hovering helicopters out of the zero-Doppler bin.
        public const float HermAirborneMinRpm = 80.0f;
        public const float HermGroundedBreakoutRpm = 220.0f;

        // Track-memory coasting durations before an established STT/TWS/seeker lock drops.
        public const float CoastGroundedSeconds = 0.45f;
        public const float CoastAirborneNotchSeconds = 1.00f;

        // Fast-path ceiling: airborne targets with radial speed above this never need clutter raycasts.
        public const float FastPassRadialSpeedMps = 26.0f;

        /// <summary>
        /// Converts HelicopterRotor.rotationVelocity (deg/s in VTOL VR) to RPM.
        /// </summary>
        public static float RotorDegPerSecToRpm(float rotationVelocityDegPerSec)
        {
            return Math.Abs(rotationVelocityDegPerSec) / 6.0f;
        }

        /// <summary>
        /// Returns true if an air target is effectively sitting on the ground, runway, or carrier deck.
        /// Handles both FlightInfo.isLanded and static/AI aircraft lacking FlightInfo.
        /// </summary>
        public static bool IsEffectivelyGrounded(
            bool hasFlightInfo,
            bool isLanded,
            float surfaceSpeedMps,
            bool hasHeightAgl,
            float heightAglMeters,
            float rotorRpm)
        {
            if (isLanded)
                return true;

            if (!hasFlightInfo &&
                hasHeightAgl &&
                heightAglMeters <= StaticGroundProximityAltM &&
                surfaceSpeedMps < ParkedSurfaceSpeedMps &&
                rotorRpm < HermAirborneMinRpm)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// True when spinning main rotor blades produce sufficient HERM Doppler sidebands
        /// to break out of mainlobe clutter.
        /// </summary>
        public static bool HasHermRotorBreakout(bool effectiveGrounded, float rotorRpm)
        {
            if (rotorRpm <= 0.0f)
                return false;

            return effectiveGrounded
                ? rotorRpm >= HermGroundedBreakoutRpm
                : rotorRpm >= HermAirborneMinRpm;
        }

        /// <summary>
        /// Returns true when an Actor.Roles.Air target lacking FlightInfo (e.g., static or
        /// mission-placed parked aircraft) is sitting near the ground below taxi speed and should
        /// be routed to ground-imaging / SAR radars (matching stock RoleFilterTarget's isLanded
        /// handling). Targets with FlightInfo are already routed by stock RoleFilterTarget.
        /// </summary>
        public static bool ShouldRouteUninstrumentedAirActorToGroundRadar(
            bool hasFlightInfo,
            bool radarDetectsGround,
            float surfaceSpeedMps,
            bool hasHeightAgl,
            float heightAglMeters,
            float rotorRpm)
        {
            if (hasFlightInfo)
                return false;

            if (surfaceSpeedMps >= ParkedSurfaceSpeedMps)
                return false;

            if (!hasHeightAgl || heightAglMeters > StaticGroundProximityAltM)
                return false;

            if (radarDetectsGround)
                return true;

            return rotorRpm < HermAirborneMinRpm;
        }

        /// <summary>
        /// Computes clutter weight [0..1] for an airborne look-down target based on distance
        /// from the target to the terrain/sea behind it along the radar LOS.
        /// </summary>
        public static float ComputeLookDownClutterWeight(bool inGroundClutter, float groundClutterDistMeters)
        {
            if (!inGroundClutter || groundClutterDistMeters < 0.0f || groundClutterDistMeters >= StrongClutterFadeMaxDistM)
                return 0.0f;

            if (groundClutterDistMeters <= StrongClutterFullDistM)
                return 1.0f;

            float t = (groundClutterDistMeters - StrongClutterFullDistM) /
                      (StrongClutterFadeMaxDistM - StrongClutterFullDistM);
            float inv = 1.0f - Clamp01(t);
            return inv * inv;
        }

        /// <summary>
        /// Evaluates whether an A/A pulse-Doppler radar or active AAM seeker must reject
        /// an Actor.Roles.Air target due to parked ground clutter or look-down MLC notch.
        /// </summary>
        public static ClutterEvaluation EvaluateAirTarget(AirTargetKinematicSample sample)
        {
            Vector3 relVel = sample.HasFlightInfo
                ? (sample.TargetWorldVelocity - sample.SurfaceVelocity)
                : sample.TargetWorldVelocity;

            float surfaceSpeed = relVel.magnitude;

            Vector3 los = sample.TargetPosition - sample.RadarPosition;
            float losMag = los.magnitude;
            float radialSpeed = 0.0f;
            if (losMag > 1e-3f)
            {
                Vector3 losDir = los / losMag;
                radialSpeed = Math.Abs(Vector3.Dot(losDir, relVel));
            }

            bool effectiveGrounded = IsEffectivelyGrounded(
                sample.HasFlightInfo,
                sample.IsLanded,
                surfaceSpeed,
                sample.HasHeightAgl,
                sample.HeightAglMeters,
                sample.RotorRpm);

            bool hermBreakout = HasHermRotorBreakout(effectiveGrounded, sample.RotorRpm);

            ClutterEvaluation eval = new ClutterEvaluation
            {
                Rejected = false,
                Reason = ClutterRejectReason.None,
                EffectiveGrounded = effectiveGrounded,
                HermRotorBreakout = hermBreakout,
                SurfaceSpeedMps = surfaceSpeed,
                RadialSpeedMps = radialSpeed,
                EffectiveMdvMps = 0.0f
            };

            if (hermBreakout)
                return eval;

            if (effectiveGrounded)
            {
                float groundedMdv = sample.IsMissileSeeker ? GroundedMdvSeekerMps : GroundedMdvRadarMps;
                eval.EffectiveMdvMps = groundedMdv;

                // Parked or taxiing aircraft (< 22 m/s surface speed) are buried in zero-Doppler
                // clutter at every aspect; rolling aircraft must also clear radial MDV.
                if (surfaceSpeed < ParkedSurfaceSpeedMps || radialSpeed < groundedMdv)
                {
                    eval.Rejected = true;
                    eval.Reason = ClutterRejectReason.ParkedInGroundClutter;
                }
                return eval;
            }

            // Airborne target: look-up against open sky is never rejected by ground clutter.
            float clutterWeight = ComputeLookDownClutterWeight(sample.InGroundClutter, sample.GroundClutterDistMeters);
            if (clutterWeight <= 0.05f)
                return eval;

            float notchBase = sample.IsMissileSeeker ? AirborneNotchBaseSeekerMps : AirborneNotchBaseRadarMps;
            float effectiveMdv = notchBase * clutterWeight;
            eval.EffectiveMdvMps = effectiveMdv;

            if (radialSpeed < effectiveMdv)
            {
                eval.Rejected = true;
                eval.Reason = ClutterRejectReason.LookDownDopplerNotch;
            }

            return eval;
        }

        /// <summary>
        /// Evaluates whether a TSD/Link-16 selected air target is parked/taxiing on the ground
        /// and therefore invalid for radar-guided AAM datalink launch.
        /// Note: Airborne targets beaming ownship remain valid for Link-16 launch because off-board
        /// sensors can track them; the missile's own seeker evaluates clutter upon going pitbull.
        /// </summary>
        public static bool IsBlockedForAamDatalinkLaunch(
            bool hasFlightInfo,
            bool isLanded,
            Vector3 targetWorldVelocity,
            Vector3 surfaceVelocity,
            bool hasHeightAgl,
            float heightAglMeters,
            float rotorRpm)
        {
            Vector3 relVel = hasFlightInfo ? (targetWorldVelocity - surfaceVelocity) : targetWorldVelocity;
            float surfaceSpeed = relVel.magnitude;

            bool effectiveGrounded = IsEffectivelyGrounded(
                hasFlightInfo,
                isLanded,
                surfaceSpeed,
                hasHeightAgl,
                heightAglMeters,
                rotorRpm);

            if (!effectiveGrounded)
                return false;

            if (HasHermRotorBreakout(true, rotorRpm))
                return false;

            return surfaceSpeed < GroundedMdvRadarMps;
        }

        /// <summary>
        /// Updates track-memory coast timer for an established STT/TWS/missile lock.
        /// Returns true once the target has remained continuously inside the clutter gate
        /// longer than the applicable coast duration.
        /// </summary>
        public static bool ShouldDropHeldTrack(
            ClutterEvaluation eval,
            float nowTime,
            ref float clutterEntryTime)
        {
            if (!eval.Rejected)
            {
                clutterEntryTime = -1.0f;
                return false;
            }

            if (clutterEntryTime < 0.0f)
            {
                clutterEntryTime = nowTime;
                return false;
            }

            float coastLimit = eval.Reason == ClutterRejectReason.ParkedInGroundClutter
                ? CoastGroundedSeconds
                : CoastAirborneNotchSeconds;

            return (nowTime - clutterEntryTime) >= coastLimit;
        }

        private static float Clamp01(float v)
        {
            if (v < 0.0f) return 0.0f;
            if (v > 1.0f) return 1.0f;
            return v;
        }
    }
}
