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

    public enum ModernAamClass
    {
        None = 0,
        Aim120D = 1,
        Aim260 = 2,
        Aim424 = 3
    }

    public enum MotorPhase { Unknown, First, SecondBurn, SecondCoast }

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

        // 4D Active Seeker Range + Doppler/Velocity Correlation Gate:
        // Scores pitbull/reacquire candidates by both spatial error and radial/3D velocity error
        // so active missiles pick the assigned bandit out of tight merges instead of nearest-3D-only.
        public const float SeekerDopplerScoreWeight = 12.0f;      // 1 m/s radial mismatch ~= 12 m position error
        public const float SeekerVelocityScoreWeight = 4.0f;      // 1 m/s 3D vel mismatch ~= 4 m position error
        public const float SeekerGuidedMaxDopplerDeltaMps = 140.0f;
        public const float SeekerGuidedMaxVelDeltaMps = 240.0f;
        public const float SeekerCoastMaxDopplerDeltaMps = 220.0f;
        public const float SeekerCoastMaxVelDeltaMps = 340.0f;
        public const float SeekerRailSafetySeconds = 3.5f;

        // AESA / Modern Active-Seeker Monopulse Kinematic Chaff Rejection:
        // Tightens range/Doppler tracking gates when target has strong radial velocity separation
        // from zero-Doppler chaff clouds; widens smoothly back to stock inside the notch region.
        public const float AesaChaffNotchRadialLowMps = 25.0f;
        public const float AesaChaffNotchRadialHighMps = 55.0f;
        public const float AesaMinRangeGateScale = 0.60f;   // 20 m -> 12 m
        public const float AesaMinVelGateScale = 0.40f;     // 10 m/s -> 4.0 m/s

        // Modern two-way datalink mid-course retargeting envelope (AIM-120D / AIM-260A / AIM-424).
        public const float RetargetMinRangeMeters = 6000.0f;
        public const float RetargetMaxOffNoseDegrees = 42.0f;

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

        /// <summary>
        /// Evaluates a candidate radar return for an active-radar AAM seeker using a 4D
        /// range + radial-Doppler + 3D-velocity correlation gate (no magic IFF team check).
        /// Returns true if the candidate passes the gate, with a lower score indicating a better match.
        /// In maddog mode (no datalink velocity/position prediction), scores by strongest radar return
        /// signal (or closest range if returnSignal is unavailable).
        /// </summary>
        public static bool ScoreActiveSeekerCandidate(
            Vector3 seekerPosition,
            Vector3 estTargetPos,
            Vector3 estTargetVel,
            float maxPosErrorMeters,
            bool maddog,
            bool hasActiveDatalink,
            Vector3 candidatePos,
            Vector3 candidateVel,
            float candidateReturnSignal,
            out float score)
        {
            if (maddog)
            {
                // Maddog active seeker has no target prediction: locks strongest radar return
                // in the cone regardless of team (higher returnSignal -> lower score).
                if (candidateReturnSignal > 1e-6f)
                {
                    score = 1.0f / candidateReturnSignal;
                }
                else
                {
                    score = (candidatePos - seekerPosition).magnitude;
                }
                return true;
            }

            float posDist = (candidatePos - estTargetPos).magnitude;
            if (posDist > maxPosErrorMeters)
            {
                score = float.MaxValue;
                return false;
            }

            float estVelSqr = estTargetVel.sqrMagnitude;
            if (estVelSqr <= 25.0f)
            {
                score = posDist;
                return true;
            }

            Vector3 los = candidatePos - seekerPosition;
            float losMag = los.magnitude;
            Vector3 velDelta = candidateVel - estTargetVel;
            float velDeltaMag = velDelta.magnitude;
            float dopplerDelta = losMag > 1e-3f
                ? Math.Abs(Vector3.Dot(los / losMag, velDelta))
                : velDeltaMag;

            float maxDoppler = hasActiveDatalink ? SeekerGuidedMaxDopplerDeltaMps : SeekerCoastMaxDopplerDeltaMps;
            float maxVel = hasActiveDatalink ? SeekerGuidedMaxVelDeltaMps : SeekerCoastMaxVelDeltaMps;

            if (dopplerDelta > maxDoppler && velDeltaMag > maxVel)
            {
                score = float.MaxValue;
                return false;
            }

            score = posDist +
                    (SeekerDopplerScoreWeight * dopplerDelta) +
                    (SeekerVelocityScoreWeight * velDeltaMag);
            return true;
        }

        /// <summary>
        /// Computes monopulse/Doppler tracking gate scale factors for modern AESA (freqHop)
        /// radars and active-radar AAM seekers. High radial closing speed yields tight gates
        /// that reject zero-Doppler chaff clouds; beaming into the notch widens gates back
        /// to stock where chaff genuinely overlaps the target's Doppler bin.
        /// </summary>
        public static float ComputeAesaGateScale(
            bool isAesaOrActiveSeeker,
            float targetRadialSpeedMps,
            bool isVelocityGate)
        {
            if (!isAesaOrActiveSeeker)
                return 1.0f;

            float absRadial = Math.Abs(targetRadialSpeedMps);
            float t = Clamp01((absRadial - AesaChaffNotchRadialLowMps) /
                              (AesaChaffNotchRadialHighMps - AesaChaffNotchRadialLowMps));
            float minScale = isVelocityGate ? AesaMinVelGateScale : AesaMinRangeGateScale;
            return 1.0f + (minScale - 1.0f) * t;
        }

        // Match the projectile, not the aircraft or pilot name appended by the game.
        private static bool IsAim(string name, string model)
        {
            if (string.IsNullOrEmpty(name) || !name.StartsWith("AIM", StringComparison.OrdinalIgnoreCase))
                return false;
            int start = name.Length > 3 && name[3] == '-' ? 4 : 3;
            int end = start + model.Length;
            return end <= name.Length && (end == name.Length || name[end] == ' ' || name[end] == '(') &&
                   string.Compare(name, start, model, 0, model.Length, StringComparison.OrdinalIgnoreCase) == 0;
        }

        // The stock C-model racks load Weapons/Missiles/AIM-120. A passive bearing
        // and a local radar lock do not require a two-way aircraft datalink.
        internal static bool SupportsEnhancedHoj(string name) =>
            IsAim(name, "120") || IsAim(name, "120C") || ClassifyModernBvrAam(name) != ModernAamClass.None;

        /// <summary>
        /// Classifies whether a missile actor/prefab name is a modern two-way datalink BVR AAM
        /// (AIM-120D, AIM-260A, AIM-424). Legacy one-way missiles (AIM-120 / AIM-120C, AIM-54,
        /// AIM-7) return ModernAamClass.None.
        /// </summary>
        public static ModernAamClass ClassifyModernBvrAam(string missileName)
        {
            if (IsAim(missileName, "424")) return ModernAamClass.Aim424;
            if (IsAim(missileName, "260A") || IsAim(missileName, "260")) return ModernAamClass.Aim260;
            if (IsAim(missileName, "120D")) return ModernAamClass.Aim120D;

            return ModernAamClass.None;
        }

        public static string GetModernAamTag(ModernAamClass aamClass)
        {
            switch (aamClass)
            {
                case ModernAamClass.Aim424:  return "424";
                case ModernAamClass.Aim260:  return "260";
                case ModernAamClass.Aim120D: return "120D";
                default:                     return "";
            }
        }

        /// <summary>
        /// Schedules range-adaptive energy-management loft for modern BVR missiles (AIM-120D,
        /// AIM-260A, AIM-424): climbs into thin upper air at long range and flattens smoothly
        /// into direct terminal intercept inside pitbull/short range.
        /// </summary>
        public static void ComputeAdaptiveLoftForClass(
            ModernAamClass aamClass,
            float rangeMeters,
            float missileAltMeters,
            bool isPitbull,
            out float loftAngleDeg,
            out float maxBallisticOffset,
            out float maxLoftAltOverT)
        {
            float termRange, highRange, maxLoftDeg, maxOffset, maxAltCap, softCeiling;
            switch (aamClass)
            {
                case ModernAamClass.Aim424:
                    termRange = 22000f; highRange = 55000f; maxLoftDeg = 32f; maxOffset = 100f; maxAltCap = 15500f; softCeiling = 16500f;
                    break;
                case ModernAamClass.Aim260:
                    termRange = 18000f; highRange = 45000f; maxLoftDeg = 28f; maxOffset = 95f; maxAltCap = 13000f; softCeiling = 15500f;
                    break;
                case ModernAamClass.Aim120D:
                default:
                    termRange = 14000f; highRange = 35000f; maxLoftDeg = 24f; maxOffset = 85f; maxAltCap = 10000f; softCeiling = 14500f;
                    break;
            }

            if (isPitbull || rangeMeters <= termRange)
            {
                loftAngleDeg = 8f;
                maxBallisticOffset = 15f;
                maxLoftAltOverT = 1500f;
                return;
            }

            float t = Clamp01((rangeMeters - termRange) / (highRange - termRange));
            loftAngleDeg = 12f + (maxLoftDeg - 12f) * t;
            maxBallisticOffset = 25f + (maxOffset - 25f) * t;
            maxLoftAltOverT = 2500f + (maxAltCap - 2500f) * t;

            if (missileAltMeters > softCeiling)
            {
                float over = Clamp01((missileAltMeters - softCeiling) / 4000f);
                loftAngleDeg *= 1f - 0.65f * over;
                maxBallisticOffset *= 1f - 0.50f * over;
            }
        }

        /// <summary>
        /// Validates whether an airborne pre-pitbull modern two-way missile can accept a mid-course
        /// TSD retarget onto a newly selected hostile air track inside its forward kinematic cone.
        /// </summary>
        public static bool CanMidCourseRetarget(
            ModernAamClass aamClass,
            Vector3 missilePos,
            Vector3 missileForward,
            Vector3 candidatePos,
            bool isHostile,
            bool isAlive,
            bool isAirRole)
        {
            if (aamClass == ModernAamClass.None || !isHostile || !isAlive || !isAirRole)
                return false;

            float maxRange = aamClass == ModernAamClass.Aim424 ? 450000f
                           : aamClass == ModernAamClass.Aim260 ? 280000f
                           : 180000f;

            Vector3 toCand = candidatePos - missilePos;
            float dist = toCand.magnitude;
            if (dist < RetargetMinRangeMeters || dist > maxRange)
                return false;

            return Vector3.Angle(missileForward, toCand) <= RetargetMaxOffNoseDegrees;
        }

        /// <summary>
        /// Formats a compact unified HUD two-way datalink telemetry line for AIM-120D, AIM-260A, or AIM-424.
        /// </summary>
        public static string FormatTwoWayTelemetry(
            ModernAamClass aamClass,
            bool isPitbull,
            bool isHoj,
            bool hasDatalink,
            bool retargeted,
            MotorPhase phase,
            float timeToImpactSec,
            string native = null)
        {
            string mode = isHoj ? "HOJ" : isPitbull ? "ACT" : !hasDatalink ? "INS" : retargeted ? "RTG" : "DL";
            string pulse = phase == MotorPhase.First ? " P1" : phase == MotorPhase.SecondBurn ? " P2*" :
                phase == MotorPhase.SecondCoast ? " P2" : "";

            // The F-16 reports HOJ signal strength instead of TTI. Keep the phase on
            // that row too, but never replace an active seeker lock with a stale signal.
            if (!string.IsNullOrEmpty(native))
            {
                if (native.EndsWith(" LOST", StringComparison.Ordinal)) return native;
                if (mode != "ACT" && native.Contains(" HOJ: ")) return native + pulse;
            }
            int secs = timeToImpactSec > 0f && timeToImpactSec < 999f ? Mathf.RoundToInt(timeToImpactSec) : -1;
            string tti = secs >= 0 ? secs + "s" : "--";
            return GetModernAamTag(aamClass) + " " + mode + " " + tti + pulse;
        }

        private static float Clamp01(float v)
        {
            if (v < 0.0f) return 0.0f;
            if (v > 1.0f) return 1.0f;
            return v;
        }
    }
}
