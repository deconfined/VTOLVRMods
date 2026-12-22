using UnityEngine;

namespace AH94StabilityMod
{
    internal enum AH94FmcMode
    {
        Acah = 0, // Apache-style Attitude Hold + low-speed Heading Hold + damped SAS + torque mix
        Sas = 1,  // Pure damped rate SAS + expo + torque mix (no auto attitude/heading hold)
        Raw = 2   // Stock VTOL VR AH-94 baseline (for instant in-flight A/B comparison)
    }

    /// <summary>
    /// Pure-managed flight-control shaping, attitude/heading hold, and collective-to-tail
    /// torque feedforward math for the AH-94 Dragonfly.
    /// Kept free of HarmonyLib static initializers so offline regression tests execute directly.
    ///
    /// Sign conventions (verified against VTOL VR FlightAssist &amp; VTOLAutoPilot):
    /// - stick.x &gt; 0 : push cyclic forward -&gt; pitch nose DOWN (+localAngVel.x, +noseDownDeg)
    /// - stick.y &gt; 0 : right pedal / twist right -&gt; yaw nose RIGHT (+localAngVel.y)
    /// - stick.z &gt; 0 : cyclic left -&gt; roll LEFT wing down (+localAngVel.z, +leftBankDeg)
    /// - Main rotor reaction torque pushes +Y (yaw RIGHT), so collective feedforward is NEGATIVE (-y).
    /// - VTOL VR PID.Evaluate computes errorVel = -(err - lastErr)/dt, so damping requires kd &lt; 0.
    /// </summary>
    internal static class AH94StabilityLogic
    {
        // Tuned center-stick throw options (degrees of tilt for 100% pitch/roll; stock is 8 deg)
        internal static readonly float[] CenterStickThrowOptionsDeg = new float[] { 18f, 24f, 12f, 8f };
        internal const float CenterStickYawLimitDeg = 32f;

        // Tuned FlightAssist target rates (rad/s; stock AH-94 is 2.5 / 2.0 / 2.5)
        internal const float TunedPitchAngVel = 1.35f; // ~77 deg/s
        internal const float TunedRollAngVel = 1.65f;  // ~95 deg/s
        internal const float TunedYawAngVel = 1.35f;   // ~77 deg/s

        // Tuned FlightAssist rate PIDs (negative kd = damping in VTOL VR PID.Evaluate).
        // Wide integral caps ensure heavy collective, asymmetric ordnance, and tail-rotor roll moment never saturate.
        internal const float PitchKp = 1.35f;
        internal const float PitchKi = 1.60f;
        internal const float PitchKd = -0.14f;
        internal const float PitchIMax = 0.40f; // +-64% cyclic pitch integral authority

        internal const float RollKp = 1.35f;
        internal const float RollKi = 1.80f;
        internal const float RollKd = -0.14f;
        internal const float RollIMax = 0.45f;  // +-81% cyclic roll integral authority

        internal const float YawKp = 1.55f;
        internal const float YawKi = 2.40f;
        internal const float YawKd = -0.16f;
        internal const float YawIMax = 0.55f;   // full pedal integral authority

        // Keep stock FlightAssist fixed-wing yawStabilityFactor disabled (0.0) so tail-rotor translating
        // tendency never induces right-yaw pull; FMC handles helicopter heading hold & turn coordination directly.
        internal const float TunedYawStabilityFactor = 0.0f;
        internal const float TunedYawStabilityDamper = 0.0f;

        // Input shaping
        internal const float CyclicDeadzone = 0.030f;
        internal const float CyclicHoldThreshold = 0.045f;
        internal const float CyclicExpo = 0.65f;
        internal const float YawDeadzone = 0.055f;
        internal const float YawHoldThreshold = 0.065f;
        internal const float YawExpo = 0.60f;

        // Attitude & Heading Hold / Turn-Coordination outer-loop parameters
        internal const float MaxHoldPitchDeg = 24f;
        internal const float MaxHoldRollDeg = 35f;
        internal const float HoverLevelSnapSpeedMs = 12f;
        internal const float HoverPitchSnapDeg = 2.5f;
        internal const float CruiseLevelRollSnapSpeedMs = 14f;
        internal const float CruiseLevelRollSnapDeg = 4.5f;
        internal const float HeadingHoldMaxAirspeedMs = 18f; // below 18 m/s always hold heading; above 18 m/s hold when wings level, coordinate turns when banked
        internal const float StraightTrackMaxBankDeg = 5.5f;
        internal const float PitchHoldKp = 0.035f;
        internal const float PitchHoldKd = 0.004f;
        internal const float RollHoldKp = 0.034f;
        internal const float RollHoldKd = 0.0038f;
        internal const float HeadingHoldKp = 0.032f;
        internal const float HeadingHoldKd = 0.0038f;
        internal const float MaxOuterHoldStick = 0.48f;

        // Forward-flight coordinated turn & slip-ball centering gains
        internal const float SlipBallGain = 0.014f;
        internal const float MaxCoordYawRadSec = 0.65f;
        internal const float MaxCoordYawStick = 0.45f;

        // Collective-to-tail-rotor counter-torque feedforward (negative = left pedal opposing +Y main-rotor torque)
        internal const float CollectiveTorqueFeedforwardGain = -0.34f;
        // Collective-to-cyclic left-roll feedforward (positive = left cyclic countering high-pylon tail-rotor right-roll moment)
        internal const float CollectiveRollFeedforwardGain = 0.055f;

        // Bumpless automatic rotor trim transfer rates (1/s) & clamp bounds
        internal const float AutoTrimPitchRollRate = 1.15f;
        internal const float AutoTrimYawRate = 1.50f;
        internal const float AutoTrimPitchRollMax = 0.65f;
        internal const float AutoTrimYawMax = 0.80f;

        /// <summary>
        /// Shapes raw stick input [-1, 1] with a clean center deadzone and smooth cubic exponential
        /// curve: y = (1 - expo)*u + expo*u^3, preserving full 100% authority at full deflection.
        /// </summary>
        internal static float ShapeAxis(float raw, float deadzone, float expo)
        {
            float abs = Mathf.Abs(raw);
            float dz = Mathf.Clamp(deadzone, 0f, 0.45f);
            if (abs <= dz)
                return 0f;

            float norm = Mathf.Clamp01((abs - dz) / (1f - dz));
            float e = Mathf.Clamp01(expo);
            float curved = (1f - e) * norm + e * norm * norm * norm;
            return Mathf.Sign(raw) * curved;
        }

        /// <summary>
        /// Computes center-stick VRJoystick pyrStickLimits for a selected cyclic throw angle.
        /// </summary>
        internal static Vector3 ComputeCenterStickLimits(float cyclicThrowDeg)
        {
            float c = Mathf.Clamp(cyclicThrowDeg, 6f, 35f);
            return new Vector3(c, CenterStickYawLimitDeg, c);
        }

        /// <summary>
        /// Computes nose-down pitch (+ = nose down, matching +stick.x) and left-bank roll
        /// (+ = left wing down, matching +stick.z) directly from aircraft basis vectors.
        /// </summary>
        internal static void ExtractAttitudeDeg(
            Vector3 forward,
            Vector3 right,
            Vector3 up,
            out float noseDownDeg,
            out float leftBankDeg)
        {
            noseDownDeg = Mathf.Asin(Mathf.Clamp(-forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            leftBankDeg = Mathf.Atan2(right.y, up.y) * Mathf.Rad2Deg;
        }

        /// <summary>
        /// Outer-loop PD attitude hold outputting a normalized FlightAssist rate command [-maxStick, +maxStick].
        /// Positive error (target &gt; current) produces positive command; positive angular rate damps overshoot.
        /// </summary>
        internal static float ComputeAttitudeHoldCommand(
            float currentDeg,
            float targetDeg,
            float currentRateDegSec,
            float kp,
            float kd,
            float maxStick)
        {
            float err = targetDeg - currentDeg;
            float cmd = err * kp - currentRateDegSec * kd;
            return Mathf.Clamp(cmd, -maxStick, maxStick);
        }

        /// <summary>
        /// Outer-loop PD heading hold outputting a normalized FlightAssist yaw rate command.
        /// Positive yawRightErrDeg means desired heading is to the right (+stick.y = yaw right).
        /// </summary>
        internal static float ComputeHeadingHoldCommand(
            float yawRightErrDeg,
            float yawRateDegSec,
            float kp,
            float kd,
            float maxStick)
        {
            float cmd = yawRightErrDeg * kp - yawRateDegSec * kd;
            return Mathf.Clamp(cmd, -maxStick, maxStick);
        }

        /// <summary>
        /// Computes instantaneous collective-to-tail-rotor counter-torque feedforward pedal bias.
        /// Returns a negative value (left pedal) opposing the main rotor's +Y right-yaw reaction torque,
        /// tapering smoothly in forward flight as the vertical tail fin provides aerodynamic weathervaning.
        /// </summary>
        internal static float ComputeCollectiveTorqueFeedforward(
            float collectiveInput,
            float rotorRpmFraction,
            float airspeedMs)
        {
            float coll = Mathf.Clamp01(collectiveInput);
            float rpm = Mathf.Clamp01(rotorRpmFraction);
            float speedFade = 1f - 0.40f * Mathf.InverseLerp(30f, 80f, airspeedMs);
            return CollectiveTorqueFeedforwardGain * coll * rpm * speedFade;
        }

        /// <summary>
        /// Computes collective-linked left-roll (+z) cyclic feedforward countering the high-mounted
        /// tail rotor's rightward thrust rolling moment (+Y x +X = -Z right roll in Unity coords).
        /// </summary>
        internal static float ComputeCollectiveRollFeedforward(
            float collectiveInput,
            float rotorRpmFraction,
            float airspeedMs)
        {
            float coll = Mathf.Clamp01(collectiveInput);
            float rpm = Mathf.Clamp01(rotorRpmFraction);
            float speedFade = 1f - 0.35f * Mathf.InverseLerp(30f, 80f, airspeedMs);
            return CollectiveRollFeedforwardGain * coll * rpm * speedFade;
        }

        /// <summary>
        /// Computes forward-flight turn-coordination and slip-ball centering yaw rate command.
        /// Positive leftBankDeg (left wing down) commands negative yaw (turn left).
        /// Positive slipAngleDeg (velocity vector to the right of nose) commands positive yaw (nose right into wind).
        /// </summary>
        internal static float ComputeCoordinatedTurnYawCommand(
            float leftBankDeg,
            float slipAngleDeg,
            float airspeedMs)
        {
            float blend = Mathf.InverseLerp(12f, 22f, airspeedMs);
            if (blend <= 0.001f)
                return 0f;

            float clampedBank = Mathf.Clamp(leftBankDeg, -45f, 45f);
            float coordRateRadSec = -(9.81f * Mathf.Tan(clampedBank * Mathf.Deg2Rad)) / Mathf.Max(airspeedMs, 15f);
            coordRateRadSec = Mathf.Clamp(coordRateRadSec, -MaxCoordYawRadSec, MaxCoordYawRadSec);

            float turnStick = coordRateRadSec / Mathf.Max(TunedYawAngVel, 0.5f);
            float slipStick = Mathf.Clamp(slipAngleDeg * SlipBallGain, -0.25f, 0.25f);
            return Mathf.Clamp((turnStick + slipStick) * blend, -MaxCoordYawStick, MaxCoordYawStick);
        }

        /// <summary>
        /// Bumplessly transfers sustained FlightAssist PID integral effort (ki * pidAcc) into the
        /// rotor's physical pyrTrim channel, leaving total steady-state blade command mathematically
        /// invariant (trim + ki*acc == constant) while re-centering the PID integrator near zero.
        /// </summary>
        internal static void StepBumplessAutoTrim(
            ref float rotorTrim,
            ref float pidAcc,
            float pidKi,
            float transferRate,
            float maxTrim,
            float dt)
        {
            if (pidKi <= 1e-4f || transferRate <= 0f || dt <= 0f)
                return;

            float pidI = pidKi * pidAcc;
            float frac = Mathf.Clamp01(transferRate * dt);
            float desiredDelta = pidI * frac;
            float nextTrim = Mathf.Clamp(rotorTrim + desiredDelta, -maxTrim, maxTrim);
            float appliedDelta = nextTrim - rotorTrim;
            if (Mathf.Abs(appliedDelta) > 1e-6f)
            {
                rotorTrim = nextTrim;
                pidAcc -= appliedDelta / pidKi;
            }
        }

        /// <summary>
        /// Determines whether FMC Attitude/Heading Hold should be active on this physics step.
        /// Always yields when landed, in non-ACAH mode, when VTOL VR autopilot holds are active,
        /// when collective is at ground idle, or when the pilot deliberately dials cockpit SAS off.
        /// </summary>
        internal static bool ShouldRunAcahHold(
            AH94FmcMode mode,
            bool isLanded,
            bool anyAutoPilotActive,
            float collectiveInput,
            float inputBlend)
        {
            if (mode != AH94FmcMode.Acah) return false;
            if (isLanded || anyAutoPilotActive) return false;
            if (collectiveInput < 0.12f) return false;
            if (inputBlend > 0.85f) return false;
            return true;
        }
    }

    /// <summary>
    /// Stateful per-aircraft Attitude &amp; Heading Hold capture/release tracker (pure managed, unit-testable).
    /// Waits for angular rate to settle (or a short timeout) after centering the stick before locking
    /// the target attitude so releasing the stick never causes snap-back bounce.
    /// </summary>
    internal struct AH94AcahHoldState
    {
        private bool pitchCaptured;
        private float pitchCenteredTime;
        private float targetNoseDownDeg;

        private bool rollCaptured;
        private float rollCenteredTime;
        private float targetLeftBankDeg;

        private bool headingCaptured;
        private float yawCenteredTime;
        private Vector3 targetHeadingDir;

        internal bool PitchCaptured => pitchCaptured;
        internal float TargetNoseDownDeg => targetNoseDownDeg;
        internal bool RollCaptured => rollCaptured;
        internal float TargetLeftBankDeg => targetLeftBankDeg;
        internal bool HeadingCaptured => headingCaptured;
        internal Vector3 TargetHeadingDir => targetHeadingDir;

        internal void Reset()
        {
            pitchCaptured = false;
            rollCaptured = false;
            headingCaptured = false;
            pitchCenteredTime = 0f;
            rollCenteredTime = 0f;
            yawCenteredTime = 0f;
        }

        internal Vector3 EvaluateStick(
            Vector3 rawStick,
            float noseDownDeg,
            float leftBankDeg,
            Vector3 horizForward,
            Vector3 localAngVelDegSec,
            float airspeedMs,
            float dt)
        {
            return EvaluateStick(rawStick, noseDownDeg, leftBankDeg, horizForward, horizForward, localAngVelDegSec, airspeedMs, dt);
        }

        internal Vector3 EvaluateStick(
            Vector3 rawStick,
            float noseDownDeg,
            float leftBankDeg,
            Vector3 horizForward,
            Vector3 horizVelocity,
            Vector3 localAngVelDegSec,
            float airspeedMs,
            float dt)
        {
            Vector3 cmd = Vector3.zero;

            // --- Pitch Attitude Hold ---
            if (Mathf.Abs(rawStick.x) >= AH94StabilityLogic.CyclicHoldThreshold)
            {
                pitchCaptured = false;
                pitchCenteredTime = 0f;
                cmd.x = AH94StabilityLogic.ShapeAxis(rawStick.x, AH94StabilityLogic.CyclicDeadzone, AH94StabilityLogic.CyclicExpo);
            }
            else
            {
                pitchCenteredTime += dt;
                if (!pitchCaptured && (Mathf.Abs(localAngVelDegSec.x) < 12f || pitchCenteredTime >= 0.12f))
                {
                    targetNoseDownDeg = Mathf.Clamp(noseDownDeg, -AH94StabilityLogic.MaxHoldPitchDeg, AH94StabilityLogic.MaxHoldPitchDeg);
                    if (airspeedMs < AH94StabilityLogic.HoverLevelSnapSpeedMs &&
                        Mathf.Abs(targetNoseDownDeg) < AH94StabilityLogic.HoverPitchSnapDeg)
                    {
                        targetNoseDownDeg = 0f;
                    }
                    pitchCaptured = true;
                }

                if (pitchCaptured)
                {
                    cmd.x = AH94StabilityLogic.ComputeAttitudeHoldCommand(
                        noseDownDeg,
                        targetNoseDownDeg,
                        localAngVelDegSec.x,
                        AH94StabilityLogic.PitchHoldKp,
                        AH94StabilityLogic.PitchHoldKd,
                        AH94StabilityLogic.MaxOuterHoldStick);
                }
            }

            // --- Roll Attitude Hold ---
            // In hover, preserves exact pilot bank (e.g. +3 deg left bank to cancel translating tendency).
            // In forward flight, snaps near-level releases cleanly to 0 deg wings-level so tail-rotor roll torque
            // can never pull the captured target into a slight right bank during stick release.
            bool rollStickActive = Mathf.Abs(rawStick.z) >= AH94StabilityLogic.CyclicHoldThreshold;
            if (rollStickActive)
            {
                rollCaptured = false;
                rollCenteredTime = 0f;
                cmd.z = AH94StabilityLogic.ShapeAxis(rawStick.z, AH94StabilityLogic.CyclicDeadzone, AH94StabilityLogic.CyclicExpo);
            }
            else
            {
                rollCenteredTime += dt;
                if (!rollCaptured && (Mathf.Abs(localAngVelDegSec.z) < 15f || rollCenteredTime >= 0.10f))
                {
                    targetLeftBankDeg = Mathf.Clamp(leftBankDeg, -AH94StabilityLogic.MaxHoldRollDeg, AH94StabilityLogic.MaxHoldRollDeg);
                    if (airspeedMs >= AH94StabilityLogic.CruiseLevelRollSnapSpeedMs &&
                        Mathf.Abs(targetLeftBankDeg) < AH94StabilityLogic.CruiseLevelRollSnapDeg)
                    {
                        targetLeftBankDeg = 0f;
                    }
                    rollCaptured = true;
                }

                if (rollCaptured)
                {
                    cmd.z = AH94StabilityLogic.ComputeAttitudeHoldCommand(
                        leftBankDeg,
                        targetLeftBankDeg,
                        localAngVelDegSec.z,
                        AH94StabilityLogic.RollHoldKp,
                        AH94StabilityLogic.RollHoldKd,
                        AH94StabilityLogic.MaxOuterHoldStick);
                }
            }

            // --- Yaw Heading Hold (hover & wings-level cruise) + Coordinated Turn / Ball-Centering (banked cruise) ---
            bool yawStickActive = Mathf.Abs(rawStick.y) >= AH94StabilityLogic.YawHoldThreshold;
            bool inForwardFlight = airspeedMs >= AH94StabilityLogic.HeadingHoldMaxAirspeedMs;
            bool bankingInCruise = inForwardFlight && (rollStickActive || Mathf.Abs(leftBankDeg) >= AH94StabilityLogic.StraightTrackMaxBankDeg);

            if (yawStickActive)
            {
                headingCaptured = false;
                yawCenteredTime = 0f;
                cmd.y = AH94StabilityLogic.ShapeAxis(rawStick.y, AH94StabilityLogic.YawDeadzone, AH94StabilityLogic.YawExpo);
            }
            else if (bankingInCruise)
            {
                headingCaptured = false;
                yawCenteredTime = 0f;
                float slipAngleDeg = 0f;
                if (horizForward.sqrMagnitude > 0.01f && horizVelocity.sqrMagnitude > 4f)
                    slipAngleDeg = Vector3.SignedAngle(horizForward.normalized, horizVelocity.normalized, Vector3.up);
                cmd.y = AH94StabilityLogic.ComputeCoordinatedTurnYawCommand(leftBankDeg, slipAngleDeg, airspeedMs);
            }
            else if (horizForward.sqrMagnitude > 0.01f)
            {
                Vector3 fwdN = horizForward.normalized;
                yawCenteredTime += dt;
                if (!headingCaptured && (Mathf.Abs(localAngVelDegSec.y) < 12f || yawCenteredTime >= 0.14f))
                {
                    targetHeadingDir = fwdN;
                    headingCaptured = true;
                }

                if (headingCaptured)
                {
                    float yawRightErr = Vector3.SignedAngle(fwdN, targetHeadingDir, Vector3.up);
                    cmd.y = AH94StabilityLogic.ComputeHeadingHoldCommand(
                        yawRightErr,
                        localAngVelDegSec.y,
                        AH94StabilityLogic.HeadingHoldKp,
                        AH94StabilityLogic.HeadingHoldKd,
                        AH94StabilityLogic.MaxOuterHoldStick);
                }
            }
            else
            {
                headingCaptured = false;
                yawCenteredTime = 0f;
                cmd.y = 0f;
            }

            return cmd;
        }
    }
}
