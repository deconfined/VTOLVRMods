using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace F22RealismMod
{
    /// <summary>
    /// Predictive Auto-GCAS (Automatic Ground Collision Avoidance System) for the F-22A Raptor.
    ///
    /// Modeled after the real USAF / AFRL / Lockheed Martin Auto-GCAS:
    /// - Runs real-time 3D 2-phase turn-aware recovery trajectory prediction (~20 Hz): roll-to-wings-level
    ///   followed by a speed-scaled 5G pull-up arc sampled against terrain heightmaps, physics
    ///   colliders (cliffs, buildings, carriers), and ocean level.
    /// - Uses load-factor-aware gravity sag and live flight-path turn rate so aggressive upright
    ///   banked canyon/NOE turns stay nuisance-free while dives, bunts, knife-edge slicing, and
    ///   inverted dives still recover reliably.
    /// - Displays native collimated HUD converging chevrons (&gt;   &lt;) centered on the Velocity
    ///   Vector (FPM) as time-to-available-recovery drops below warning lead time; snaps to &gt;&lt; (X)
    ///   + FLY UP with Betty "PULL UP" audio when Auto-GCAS takes control.
    /// - Drives the F-22A's native FlightAssist FBW + 2D TVC cleanly (rolls upright first if
    ///   inverted so it never pulls into the ground, pulls ~5.2G up to ~7.5G on steep rising
    ///   terrain, retracts airbrakes, disengages conflicting autopilot modes, and works even
    ///   while the pilot is G-LOC'd).
    /// - Automatically inhibited when landing gear is down, on the ground, or below ~117 kt.
    /// - Pilot can cycle AGCAS NORM (35 m / ~115 ft, default) / LOW (15 m / ~50 ft) / OFF on MFD
    ///   OptionsPage (L5) or instantly override an active recovery by pushing the stick deliberately
    ///   forward (&gt; 60% for 0.18 s).
    /// </summary>
    internal static class AutoGcasRegistry
    {
        private static readonly Dictionary<int, AssistBinding> ByFlightAssistId =
            new Dictionary<int, AssistBinding>();
        private static readonly List<AutoGcasController> Controllers = new List<AutoGcasController>();
        private static WeakReference unloadedMod;

        internal static bool Unloaded => unloadedMod != null && ReferenceEquals(unloadedMod.Target, Main.Instance);

        internal static readonly AccessTools.FieldRef<FlightAssist, Vector3> FlightAssistStickRef =
            AccessTools.FieldRefAccess<FlightAssist, Vector3>("stick");

        public static void AttachIfF22(PlayerVehicleSetup pvs)
        {
            if (Unloaded || pvs == null || pvs.gameObject == null)
                return;

            if (!TsdPrecisionTargeting.IsF22GameObject(pvs.gameObject))
                return;

            var controller = pvs.gameObject.GetComponent<AutoGcasController>();
            if (controller == null)
            {
                pvs.gameObject.AddComponent<AutoGcasController>();
            }
            else
            {
                // Setup can run again on a pooled airframe with different components.
                controller.enabled = false;
                controller.enabled = true;
            }
        }

        internal static void Track(AutoGcasController controller)
        {
            if (!Controllers.Contains(controller)) Controllers.Add(controller);
        }

        internal static void Forget(AutoGcasController controller)
        {
            Controllers.Remove(controller);
        }

        internal static void Register(AssistBinding binding)
        {
            ByFlightAssistId[binding.Id] = binding;
        }

        internal static void Unregister(AssistBinding binding)
        {
            AssistBinding current;
            if (ByFlightAssistId.TryGetValue(binding.Id, out current) && current == binding)
                ByFlightAssistId.Remove(binding.Id);
        }

        internal static bool TryGetBinding(FlightAssist fa, out AssistBinding binding)
        {
            if (fa != null && ByFlightAssistId.TryGetValue(fa.GetInstanceID(), out binding) &&
                binding.Assist == fa && binding.Controller != null && binding.Controller.HasLocalControl())
                return true;
            binding = null;
            return false;
        }

        public static void Cleanup()
        {
            unloadedMod = new WeakReference(Main.Instance);
            // Includes controllers waiting for their first frame or a local cockpit.
            while (Controllers.Count > 0)
            {
                int last = Controllers.Count - 1;
                var controller = Controllers[last];
                Controllers.RemoveAt(last);
                if (controller == null) continue;
                controller.enabled = false;
                UnityEngine.Object.Destroy(controller);
            }
            ByFlightAssistId.Clear();
        }
    }

    internal sealed class AssistBinding
    {
        internal readonly AutoGcasController Controller;
        internal readonly FlightAssist Assist;
        internal readonly int Id;
        internal ControlHandoff Input;

        internal AssistBinding(AutoGcasController controller, FlightAssist assist)
        {
            Controller = controller;
            Assist = assist;
            Id = assist.GetInstanceID();
            Input.Pilot = AutoGcasRegistry.FlightAssistStickRef(assist);
        }
    }

    internal struct ControlHandoff
    {
        internal Vector3 Pilot;
        private bool applied;

        // The destination may still contain last tick's output. Never blend from it.
        internal void Apply(ref Vector3 stick, Vector3 command, float pilotWeight)
        {
            stick = pilotWeight <= 0f ? command : pilotWeight >= 1f ? Pilot : Vector3.Lerp(command, Pilot, pilotWeight);
            applied = true;
        }

        internal void Restore(ref Vector3 stick)
        {
            if (!applied) return;
            stick = Pilot;
            applied = false;
        }
    }

    internal static class PitchSchedule
    {
        private const float LowKp = 3.0f;
        private const float MidKp = 1.05f;
        private const float HighKp = 0.90f;
        private const float LowKi = 1.30f;
        private const float MaxKi = 4.20f;
        private const float MinAuthority = 0.30f;
        private const float LowMaxIntegralOutput = 0.18f;
        private const float HighMaxIntegralOutput = 0.34f;

        internal static float GetPitchAuthority(AeroPitchFactorByAirspeed.SurfaceSetting[] settings,
            AeroController.ControlSurfaceTransform[] surfaces)
        {
            if (settings == null || settings.Length == 0 || surfaces == null) return 1f;

            // Use the least attenuated output, so a weaker surface cannot amplify its partner.
            float strongest = MinAuthority;
            foreach (var setting in settings)
            {
                if (setting == null || (uint)setting.idx >= (uint)surfaces.Length) return 1f;
                var surface = surfaces[setting.idx];
                if (surface == null || setting.factor == 0f) return 1f;
                float ratio = surface.pitchFactor / setting.factor;
                if (!(ratio > 0f && ratio < 1f)) return 1f;
                strongest = Math.Max(strongest, ratio);
            }
            return strongest;
        }

        internal static void Apply(PID pid, ref float accumulator, float indicatedAirspeed,
            float pitchAuthority)
        {
            float kp;
            if (indicatedAirspeed <= 180f)
                kp = LowKp;
            else if (indicatedAirspeed < 360f)
                kp = LowKp + (MidKp - LowKp) * ((indicatedAirspeed - 180f) / 180f);
            else if (indicatedAirspeed < 440f)
                kp = MidKp + (HighKp - MidKp) * ((indicatedAirspeed - 360f) / 80f);
            else
                kp = HighKp;

            // The pitch-rate integrator supplies the F-22A's synthetic static pitch stability.
            // Scale ki inversely with live stabilator authority so closed-loop stiffness stays
            // above the supersonic negative static margin as AeroPitchFactorByAirspeed ramps
            // pitchFactor down to 0.30 above Mach 1.3, while keeping kp low for high-IAS damping.
            float auth = (pitchAuthority > 0f && pitchAuthority < 1f)
                ? Math.Max(MinAuthority, pitchAuthority)
                : 1f;
            float ki = Math.Min(MaxKi, Math.Max(LowKi, LowKi / auth));
            float tAuth = Math.Max(0f, Math.Min(1f, (1f - auth) / (1f - MinAuthority)));
            float maxIntegralOutput = LowMaxIntegralOutput + (HighMaxIntegralOutput - LowMaxIntegralOutput) * tAuth;
            float limit = maxIntegralOutput / ki;
            SetGains(pid, ref accumulator, kp, ki, 0f, -limit, limit);
        }

        internal static void SetGains(PID pid, ref float accumulator, float kp, float ki, float kd,
            float iMin, float iMax)
        {
            if (pid.kp == kp && pid.ki == ki && pid.kd == kd && pid.iMin == iMin && pid.iMax == iMax)
                return;

            if (pid.ki != ki)
                accumulator = ki == 0f ? 0f : (float)((double)pid.ki * accumulator / ki);
            accumulator = Math.Max(iMin, Math.Min(iMax, accumulator));
            pid.kp = kp;
            pid.ki = ki;
            pid.kd = kd;
            pid.iMin = iMin;
            pid.iMax = iMax;
        }
    }

    internal sealed class AutoGcasController : MonoBehaviour
    {
        private enum GcasMode
        {
            Norm,
            Low,
            Off
        }

        private enum GcasState
        {
            Idle,
            Warning,
            Recovering,
            BlendOut
        }

        // Tuning constants (F-22A Raptor)
        private const float PredictIntervalSec = 0.05f;       // 20 Hz trajectory solver
        private const float MinArmedSpeedMs = 60.0f;          // ~117 kt
        private const float NormBufferMeters = 35.0f;         // ~115 ft AGL (default NORM mode)
        private const float LowBufferMeters = 15.0f;          // ~50 ft AGL (combat NOE LOW mode)
        private const float NormWarningLeadTimeSec = 2.2f;    // HUD chevrons appear at T_avail < 2.2 s
        private const float LowWarningLeadTimeSec = 1.5f;     // tighter NOE chevron window
        private const float RollRateEstimateDegSec = 220.0f;  // realistic upright roll rate estimate
        private const float FbwLatencySec = 0.10f;            // pitch/roll onset delay
        private const float NominalPullG = 5.2f;              // crisp recovery below 8G G-LOC threshold
        private const float MaxUrgentPullG = 7.5f;            // escalates only for steep rising cliffs
        private const float MinRecoveryDurationSec = 0.30f;
        private const float BlendOutDurationSec = 0.40f;
        private const float PilotOverridePushThreshold = 0.60f; // +X = push nose down
        private const float PilotOverrideHoldSec = 0.18f;
        private const float PilotOverrideCooldownSec = 4.0f;

        private bool initialized;
        private int activationFrame;
        private Transform localTf;
        private GcasMode gcasMode = GcasMode.Norm;
        private GcasState state = GcasState.Idle;

        private FlightInfo flightInfo;
        private Rigidbody rb;
        private readonly List<AssistBinding> bindings = new List<AssistBinding>();
        private AssistBinding mainBinding;
        private FlightAssist mainFlightAssist => mainBinding.Assist;
        private AeroPitchFactorByAirspeed pitchFactor;
        private FAPitchPIDSpeedCurve pitchSpeedCurve;
        private VTOLAutoPilot vtolAutoPilot;
        private GearAnimator gearAnimator;
        private FlightWarnings flightWarnings;

        private static readonly AccessTools.FieldRef<PID, float> PitchAccumulator = ResolvePitchAccumulator();

        private static AccessTools.FieldRef<PID, float> ResolvePitchAccumulator()
        {
            var field = AccessTools.Field(typeof(PID), "acc");
            if (field == null || field.IsStatic || field.IsInitOnly || field.FieldType != typeof(float))
                return null;
            return AccessTools.FieldRefAccess<PID, float>(field.Name);
        }

        private PID scheduledPitchPid;
        private bool originalIntegratorCurve;
        private bool originalUsePCurve;
        private float originalOverGReduction;
        private float originalKp, originalKi, originalKd, originalIMin, originalIMax;

        // Live control / state variables
        private Vector3 lastPilotStick => mainBinding.Input.Pilot;
        private Vector3 activeRecoveryCmd;
        private Vector3 prevHorizDir;
        private bool hasPrevHorizDir;
        private float smoothedYawRateRadSec;
        private float smoothedPlayerGs = 1.0f;
        private float smoothedPullStick;
        private float smoothedRollStick;
        private float recoveryGTrim;
        private readonly float[] probeTimes = new float[3];
        private float nextPredictTime;
        private float timeToAvailSec = 99f;
        private float currentMinMargin = 999f;
        private float recoveryStartTime;
        private float blendStartTime;
        private float overridePushTimer;
        private float overrideCooldownUntil;
        private float statusFlashUntil;
        private string statusFlashText = string.Empty;
        private bool pullUpWarningActive;

        // HUD elements
        private GameObject hudChevronRoot;
        private RectTransform leftChevronTf;
        private RectTransform rightChevronTf;
        private Text flyUpText;
        private Text hudStatusText;

        // MFD Options toggle label
        private Text mfdToggleLabelText;
        private GameObject hudStatusRoot;
        private GameObject mfdLabelRoot;
        private MFDPage togglePage;
        private MFDPage.MFDButtonInfo toggleButton;
        private MFDPage.MFDButtonInfo previousButton;

        public bool IsOverridingControls
        {
            get { return initialized && (state == GcasState.Recovering || state == GcasState.BlendOut); }
        }

        private void OnEnable()
        {
            if (AutoGcasRegistry.Unloaded)
            {
                enabled = false;
                return;
            }
            AutoGcasRegistry.Track(this);
            activationFrame = Time.frameCount;
        }

        private void Initialize()
        {
            flightInfo = GetComponent<FlightInfo>() ?? GetComponentInChildren<FlightInfo>(true);
            rb = GetComponent<Rigidbody>();
            FlightAssist[] allFlightAssists = GetComponentsInChildren<FlightAssist>(true);
            vtolAutoPilot = GetComponent<VTOLAutoPilot>() ?? GetComponentInChildren<VTOLAutoPilot>(true);
            gearAnimator = GetComponentInChildren<GearAnimator>(true);
            flightWarnings = GetComponent<FlightWarnings>() ?? GetComponentInChildren<FlightWarnings>(true);

            if (flightInfo == null || rb == null || allFlightAssists.Length == 0)
            {
                Main.LogWarn("Auto-GCAS could not find required flight components on F-22A; disabling.");
                enabled = false;
                return;
            }

            for (int i = 0; i < allFlightAssists.Length; i++)
            {
                FlightAssist fa = allFlightAssists[i];
                if (fa == null) continue;
                var binding = new AssistBinding(this, fa);
                bindings.Add(binding);
                AutoGcasRegistry.Register(binding);
                if (mainBinding == null || (fa.pitchGLimiter && fa.gameObject == gameObject))
                    mainBinding = binding;
            }

            if (PitchAccumulator == null)
                Main.LogWarn("PID.acc unavailable; leaving the game's pitch settings unchanged.");

            foreach (var factor in GetComponentsInChildren<AeroPitchFactorByAirspeed>())
            {
                if (!IsMainPitchFactor(factor)) continue;
                pitchFactor = factor;
                break;
            }

            foreach (var curve in GetComponentsInChildren<FAPitchPIDSpeedCurve>(true))
            {
                if (curve != null && curve.flightAssist == mainFlightAssist)
                {
                    pitchSpeedCurve = curve;
                    break;
                }
            }

            BuildHudSymbology(localTf);
            InstallMfdOptionsToggle(localTf);

            initialized = true;
            Main.Log("F-22A Auto-GCAS initialized (mode=NORM default, NORM/LOW/OFF on MFD OPT->L5, turn-aware 5.2G terrain recovery, forward-stick override).");
        }

        internal bool HasLocalControl()
        {
            if (!initialized) return false;
            if (localTf != null && localTf.parent == transform && localTf.gameObject.activeInHierarchy &&
                flightInfo != null && rb != null && mainFlightAssist != null)
                return true;

            // Harmony may run before Update sees an ownership change.
            Deactivate();
            return false;
        }

        private void OnDisable()
        {
            Deactivate();
        }

        private void OnDestroy()
        {
            AutoGcasRegistry.Forget(this);
        }

        private void Deactivate()
        {
            ReturnControl();
            initialized = false;
            activationFrame = Time.frameCount;
            foreach (var binding in bindings) AutoGcasRegistry.Unregister(binding);
            bindings.Clear();
            RestoreFbwSettings();
            mainBinding = null;
            pitchFactor = null;
            pitchSpeedCurve = null;
            localTf = null;
            flightInfo = null;
            rb = null;
            vtolAutoPilot = null;
            gearAnimator = null;
            flightWarnings = null;
            overrideCooldownUntil = statusFlashUntil = nextPredictTime = 0f;
            timeToAvailSec = 99f;
            hasPrevHorizDir = false;
            smoothedYawRateRadSec = 0f;
            smoothedPlayerGs = 1f;

            RemoveDisplay(ref hudChevronRoot);
            RemoveDisplay(ref hudStatusRoot);
            RemoveDisplay(ref mfdLabelRoot);
            leftChevronTf = rightChevronTf = null;
            flyUpText = hudStatusText = mfdToggleLabelText = null;
            RemoveMfdOptionsToggle();
        }

        private static void RemoveDisplay(ref GameObject root)
        {
            if (root != null)
            {
                root.SetActive(false);
                Destroy(root);
            }
            root = null;
        }

        private bool IsMainPitchFactor(AeroPitchFactorByAirspeed factor)
        {
            return factor != null && factor.isActiveAndEnabled && factor.flightInfo == flightInfo &&
                mainFlightAssist.flightInfo == flightInfo && factor.aeroController != null &&
                factor.aeroController.isActiveAndEnabled && mainFlightAssist.outputs != null &&
                Array.IndexOf(mainFlightAssist.outputs, factor.aeroController) >= 0;
        }

        private void UpdateFbwGainSchedule(FlightAssist fa)
        {
            if (PitchAccumulator == null || fa != mainFlightAssist) return;
            if (scheduledPitchPid != fa.pitchPID)
            {
                RestoreFbwSettings();
                if (fa.pitchPID == null) return;
                scheduledPitchPid = fa.pitchPID;
                originalIntegratorCurve = fa.usePitchIntegratorCurve;
                originalOverGReduction = fa.overGReductionMult;
                if (pitchSpeedCurve != null)
                    originalUsePCurve = pitchSpeedCurve.usePCurve;
                originalKp = scheduledPitchPid.kp;
                originalKi = scheduledPitchPid.ki;
                originalKd = scheduledPitchPid.kd;
                originalIMin = scheduledPitchPid.iMin;
                originalIMax = scheduledPitchPid.iMax;
            }
            if (scheduledPitchPid == null) return;

            float ias = flightInfo.indicatedAirspeed;
            fa.usePitchIntegratorCurve = false;
            if (pitchSpeedCurve != null)
                pitchSpeedCurve.usePCurve = false;
            float authority = IsMainPitchFactor(pitchFactor)
                ? PitchSchedule.GetPitchAuthority(pitchFactor.surfaceIndices, pitchFactor.aeroController.controlSurfaces)
                : 1f;
            PitchSchedule.Apply(scheduledPitchPid, ref PitchAccumulator(scheduledPitchPid), ias, authority);
            fa.overGReductionMult = Mathf.Lerp(2.4f, 1.5f, Mathf.InverseLerp(180.0f, 360.0f, ias));
        }

        private void RestoreFbwSettings()
        {
            if (scheduledPitchPid == null) return;
            if (mainFlightAssist != null)
            {
                mainFlightAssist.usePitchIntegratorCurve = originalIntegratorCurve;
                mainFlightAssist.overGReductionMult = originalOverGReduction;
            }
            if (pitchSpeedCurve != null)
            {
                pitchSpeedCurve.usePCurve = originalUsePCurve;
            }
            PitchSchedule.SetGains(scheduledPitchPid, ref PitchAccumulator(scheduledPitchPid),
                originalKp, originalKi, originalKd, originalIMin, originalIMax);
            scheduledPitchPid = null;
        }

        internal void ApplyToFlightAssistBeforeFixedUpdate(AssistBinding binding)
        {
            UpdateFbwGainSchedule(binding.Assist);
            if (!IsOverridingControls) return;
            if (!IsArmed() || BlendFinished())
            {
                ReturnControl();
                return;
            }

            float pilotWeight = state == GcasState.BlendOut ? (Time.time - blendStartTime) / BlendOutDurationSec : 0f;
            binding.Input.Apply(ref AutoGcasRegistry.FlightAssistStickRef(binding.Assist), activeRecoveryCmd, pilotWeight);
        }

        private bool BlendFinished()
        {
            return state == GcasState.BlendOut && Time.time - blendStartTime >= BlendOutDurationSec;
        }

        private void ReturnControl()
        {
            if (IsOverridingControls)
            {
                foreach (var binding in bindings)
                {
                    if (binding.Assist != null)
                        binding.Input.Restore(ref AutoGcasRegistry.FlightAssistStickRef(binding.Assist));
                }
            }
            state = GcasState.Idle;
            overridePushTimer = 0f;
            StopPullUpWarning();
        }

        private void FixedUpdate()
        {
            if (!HasLocalControl())
                return;

            // Track smoothed flight-path turn rate and load factor for nuisance-free canyon maneuvering
            UpdateFlightKinematics(Time.fixedDeltaTime);

            // Check pilot override while actively recovering (deliberate forward push > 60% for 0.18 s)
            if (state == GcasState.Recovering)
            {
                if (lastPilotStick.x > PilotOverridePushThreshold)
                {
                    overridePushTimer += Time.fixedDeltaTime;
                    if (overridePushTimer >= PilotOverrideHoldSec)
                    {
                        TriggerPilotOverride();
                        return;
                    }
                }
                else
                {
                    overridePushTimer = 0f;
                }
            }
            else
            {
                overridePushTimer = 0f;
            }

            // Finish blend-out transition
            if (BlendFinished()) ReturnControl();

            if (!IsArmed())
            {
                if (state != GcasState.Idle) ReturnControl();
                timeToAvailSec = 99f;
                return;
            }

            // Run 3D trajectory solver at 20 Hz
            if (Time.time >= nextPredictTime)
            {
                nextPredictTime = Time.time + PredictIntervalSec;
                EvaluatePredictiveEnvelope();
            }

            // Update active recovery FBW command every physics tick
            if (state == GcasState.Recovering)
            {
                UpdateRecoveryCommand();
            }
        }

        private void Update()
        {
            if (!initialized)
            {
                // Wait one frame for setup without leaving a coroutine pending on disable.
                if (Time.frameCount == activationFrame) return;
                if (localTf == null) localTf = transform.Find("Local");
                if (localTf == null)
                {
                    enabled = false;
                    return;
                }
                if (!localTf.gameObject.activeInHierarchy) return;
                Initialize();
            }
            if (HasLocalControl()) UpdateHudDisplay();
        }

        private void UpdateFlightKinematics(float dt)
        {
            if (dt <= 1e-4f) return;

            float rawG = Mathf.Clamp(flightInfo.playerGs, -4.0f, 12.0f);
            smoothedPlayerGs = Mathf.Lerp(smoothedPlayerGs, rawG, Mathf.Clamp01(dt * 7.0f));

            Vector3 vel = rb.velocity;
            Vector3 horizVel = new Vector3(vel.x, 0f, vel.z);
            float horizSpeed = horizVel.magnitude;
            if (horizSpeed > 40f)
            {
                Vector3 curHorizDir = horizVel / horizSpeed;
                if (hasPrevHorizDir)
                {
                    float instYawRate = Vector3.SignedAngle(prevHorizDir, curHorizDir, Vector3.up) * Mathf.Deg2Rad / dt;
                    instYawRate = Mathf.Clamp(instYawRate, -0.40f, 0.40f);
                    smoothedYawRateRadSec = Mathf.Lerp(smoothedYawRateRadSec, instYawRate, Mathf.Clamp01(dt * 8.0f));
                }
                prevHorizDir = curHorizDir;
                hasPrevHorizDir = true;
            }
            else
            {
                smoothedYawRateRadSec = 0f;
                hasPrevHorizDir = false;
            }
        }

        private float GetSafetyBufferMeters()
        {
            return (gcasMode == GcasMode.Low) ? LowBufferMeters : NormBufferMeters;
        }

        private float GetWarningLeadTimeSec()
        {
            return (gcasMode == GcasMode.Low) ? LowWarningLeadTimeSec : NormWarningLeadTimeSec;
        }

        private bool IsArmed()
        {
            if (gcasMode == GcasMode.Off) return false;
            if (Time.time < overrideCooldownUntil) return false;
            if (flightInfo.isLanded) return false;
            if (rb.velocity.sqrMagnitude < MinArmedSpeedMs * MinArmedSpeedMs) return false;
            if (gearAnimator != null && gearAnimator.GetCurrentState() != GearAnimator.GearStates.Retracted)
                return false;
            if (mainFlightAssist != null && !mainFlightAssist.assistEnabled)
                return false;
            return true;
        }

        private void EvaluatePredictiveEnvelope()
        {
            float marginNow = SimulateRecoveryClearance(0f);
            currentMinMargin = marginNow;

            if (state == GcasState.Recovering)
            {
                timeToAvailSec = 0f;

                // Release once safely climbing, reasonably upright, and forward trajectory is clear
                // (tighter release in LOW mode keeps jet low under SAM radar envelopes)
                Vector3 vel = rb.velocity;
                float speed = vel.magnitude;
                float gammaDeg = Mathf.Asin(Mathf.Clamp(vel.y / Mathf.Max(speed, 1f), -1f, 1f)) * Mathf.Rad2Deg;
                float absRollErr = Mathf.Abs(GetSignedRollErrorDeg());

                bool isLow = (gcasMode == GcasMode.Low);
                float reqGamma = isLow ? 2.5f : 4.0f;
                float reqClimb = isLow ? 4.0f : 6.0f;
                float reqRoll = isLow ? 30.0f : 25.0f;
                float reqMargin = isLow ? 10.0f : 18.0f;

                if ((Time.time - recoveryStartTime) >= MinRecoveryDurationSec &&
                    gammaDeg >= reqGamma &&
                    vel.y >= reqClimb &&
                    absRollErr < reqRoll &&
                    marginNow > reqMargin)
                {
                    BeginBlendOut();
                }
                return;
            }

            if (marginNow <= 0f)
            {
                timeToAvailSec = 0f;
                EngageRecovery();
                return;
            }

            // Quick early-out when well above terrain (> 240 m margin on immediate recovery)
            if (marginNow > 240f && rb.velocity.y > -25f)
            {
                timeToAvailSec = 99f;
                if (state == GcasState.Warning)
                    state = GcasState.Idle;
                return;
            }

            // Compute Time-To-Available-Recovery (T_avail) for smooth converging HUD chevrons
            float leadTime = GetWarningLeadTimeSec();
            probeTimes[0] = leadTime * 0.35f;
            probeTimes[1] = leadTime * 0.68f;
            probeTimes[2] = leadTime;

            float prevT = 0f;
            float prevM = marginNow;
            float tAvail = 99f;

            for (int i = 0; i < probeTimes.Length; i++)
            {
                float tProbe = probeTimes[i];
                float mProbe = SimulateRecoveryClearance(tProbe);
                if (mProbe <= 0f)
                {
                    float frac = (prevM > 0f && (prevM - mProbe) > 0.01f)
                        ? Mathf.Clamp01(prevM / (prevM - mProbe))
                        : 0f;
                    tAvail = Mathf.Lerp(prevT, tProbe, frac);
                    break;
                }
                prevT = tProbe;
                prevM = mProbe;
            }

            timeToAvailSec = tAvail;
            if (tAvail < leadTime)
            {
                if (state == GcasState.Idle)
                    state = GcasState.Warning;
            }
            else if (state == GcasState.Warning)
            {
                state = GcasState.Idle;
            }
        }

        /// <summary>
        /// Simulates waiting <paramref name="delaySec"/> along the jet's active turn/flight path,
        /// rolling wings upright if banked steeply/inverted, then pulling a speed-scaled 5G recovery
        /// arc until climbing safely. Returns minimum clearance (meters) above (ground + mode buffer).
        /// &lt;= 0 means pull-up must begin now.
        /// </summary>
        private float SimulateRecoveryClearance(float delaySec)
        {
            Vector3 p = rb.position;
            Vector3 v = rb.velocity;
            float speed = v.magnitude;
            if (speed < 30f) return 999f;

            float bufferMeters = GetSafetyBufferMeters();

            Vector3 dir = v / speed;
            float gamma = Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f));

            Vector3 horizDir = new Vector3(dir.x, 0f, dir.z);
            if (horizDir.sqrMagnitude < 1e-4f)
            {
                Vector3 fwd = transform.forward;
                horizDir = new Vector3(fwd.x, 0f, fwd.z);
                if (horizDir.sqrMagnitude < 1e-4f)
                    horizDir = Vector3.forward;
            }
            horizDir.Normalize();

            float absBankDeg = Mathf.Abs(GetSignedRollErrorDeg());
            float minMargin = 9999f;

            // Load-factor-aware gravity sag:
            // An upright 60-80 deg banked level turn pulling 2-5G has uprightLiftG >= 1.0 -> ZERO fake sag.
            // Unloaded knife-edge, negative-G bunts, or inverted attitudes have uprightLiftG < 1.0 -> real sag.
            float uprightLiftG = smoothedPlayerGs * Mathf.Cos(absBankDeg * Mathf.Deg2Rad);
            float netSagAccel = Mathf.Clamp((1.0f - uprightLiftG) * 9.81f, 0f, 12.0f);

            // Mild upright push-over (e.g. gently leveling off after cresting a hill) shouldn't cry wolf
            // over the full 2s chevron window; full sag always applies when banked > 70 deg or hard bunt (< 0.35G).
            float phase0Sag = (absBankDeg > 70f || smoothedPlayerGs < 0.35f) ? netSagAccel : (netSagAccel * 0.40f);

            // During Phase 1 roll-out: upright loaded turns have no fake sag; steep/inverted roll-out must unload.
            float rollUnloadSag = Mathf.Lerp(0f, 7.5f, Mathf.InverseLerp(70f, 110f, absBankDeg));
            float phase1Sag = Mathf.Max(netSagAccel, rollUnloadSag);

            // Live horizontal flight-path turn rate for canyon/ridge turn awareness (ignored when inverted)
            float activeYawRate = (absBankDeg < 105f && speed > 55f)
                ? Mathf.Clamp(smoothedYawRateRadSec, -0.35f, 0.35f)
                : 0f;

            // Phase 0: Reaction delay before recovery begins (tracks pilot's current horizontal turn)
            if (delaySec > 0.01f)
            {
                int dSteps = Mathf.Clamp(Mathf.CeilToInt(delaySec / 0.35f), 1, 6);
                float dDt = delaySec / dSteps;
                for (int i = 0; i < dSteps; i++)
                {
                    if (Mathf.Abs(activeYawRate) > 0.005f)
                    {
                        Quaternion yawStep = Quaternion.AngleAxis(activeYawRate * Mathf.Rad2Deg * dDt, Vector3.up);
                        horizDir = yawStep * horizDir;
                        horizDir.y = 0f;
                        horizDir.Normalize();
                        Vector3 hv = yawStep * new Vector3(v.x, 0f, v.z);
                        v.x = hv.x;
                        v.z = hv.z;
                    }

                    p += v * dDt;
                    v.y -= phase0Sag * dDt;
                    float gnd = SampleGroundAltitude(p, (p - rb.position).sqrMagnitude < 2600f * 2600f);
                    float m = p.y - (gnd + bufferMeters);
                    if (m < minMargin) minMargin = m;
                    if (minMargin <= -80f) return minMargin;
                }
                speed = Mathf.Max(v.magnitude, 30f);
                dir = v / speed;
                gamma = Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f));
            }

            // Phase 1: Roll-to-wings-level (only needed above 45 deg bank) + FBW onset latency
            float tRoll = Mathf.Max(0f, (absBankDeg - 45f) / RollRateEstimateDegSec) + FbwLatencySec;
            int rSteps = (tRoll > 0.30f) ? 3 : 2;
            float rDt = tRoll / rSteps;
            for (int i = 0; i < rSteps; i++)
            {
                if (Mathf.Abs(activeYawRate) > 0.005f)
                {
                    Quaternion yawStep = Quaternion.AngleAxis(0.5f * activeYawRate * Mathf.Rad2Deg * rDt, Vector3.up);
                    horizDir = yawStep * horizDir;
                    horizDir.y = 0f;
                    horizDir.Normalize();
                    Vector3 hv = yawStep * new Vector3(v.x, 0f, v.z);
                    v.x = hv.x;
                    v.z = hv.z;
                }

                p += v * rDt;
                v.y -= phase1Sag * rDt;
                float gnd = SampleGroundAltitude(p, (p - rb.position).sqrMagnitude < 2600f * 2600f);
                float m = p.y - (gnd + bufferMeters);
                if (m < minMargin) minMargin = m;
                if (minMargin <= -80f) return minMargin;
            }

            speed = Mathf.Max(v.magnitude, 30f);
            gamma = Mathf.Asin(Mathf.Clamp(v.y / speed, -1f, 1f));

            // Phase 2: Realistic 5G pull-up arc (aerodynamically scaled at low speed, 0.95x factor)
            float speedRatio = Mathf.Clamp(speed / 150f, 0.45f, 1f);
            float availG = Mathf.Clamp(5.0f * speedRatio * speedRatio, 2.4f, 5.0f);
            float dt = 0.18f;
            float elapsedArc = 0f;

            for (int step = 0; step < 24; step++)
            {
                float netAccel = Mathf.Max(1.0f, (availG - Mathf.Cos(gamma)) * 9.81f * 0.95f);
                float dGamma = (netAccel / speed) * dt;
                gamma = Mathf.Min(gamma + dGamma, 0.45f); // cap simulated climb around +26 deg

                Vector3 stepDir = horizDir * Mathf.Cos(gamma) + Vector3.up * Mathf.Sin(gamma);
                p += stepDir * (speed * dt);
                elapsedArc += dt;

                bool nearEnough = (p - rb.position).sqrMagnitude < 2600f * 2600f;
                float gnd = SampleGroundAltitude(p, nearEnough);
                float m = p.y - (gnd + bufferMeters);
                if (m < minMargin) minMargin = m;
                if (minMargin <= -80f) return minMargin;

                // Stop once climbing cleanly AND forward ridge/cliff clearance is confirmed
                if (gamma >= 0.14f && elapsedArc >= 1.35f && m > 30f)
                    break;
            }

            return minMargin;
        }

        private float SampleGroundAltitude(Vector3 worldPos, bool useRaycast)
        {
            float waterH = WaterPhysics.instance != null ? WaterPhysics.instance.height : 0f;
            float groundY = waterH;

            VTMapGenerator mapGen = VTMapGenerator.fetch;
            if (mapGen != null)
            {
                float hmY = waterH + mapGen.GetHeightmapAltitude(worldPos);
                if (hmY > groundY) groundY = hmY;
            }

            // Avoid raycasting downward onto our own airframe colliders within 28 m horizontally
            float dx = worldPos.x - rb.position.x;
            float dz = worldPos.z - rb.position.z;
            if ((dx * dx + dz * dz) < 28f * 28f)
            {
                if (flightInfo != null && flightInfo.radarAltitude >= 0f && flightInfo.radarAltitude < 3000f)
                {
                    float radarGnd = rb.position.y - flightInfo.radarAltitude;
                    if (radarGnd > groundY) groundY = radarGnd;
                }
                return groundY;
            }

            if (useRaycast)
            {
                float castTop = Mathf.Max(worldPos.y + 450f, groundY + 450f);
                RaycastHit hit;
                if (Physics.Raycast(
                    new Vector3(worldPos.x, castTop, worldPos.z),
                    Vector3.down,
                    out hit,
                    3000f,
                    1,
                    QueryTriggerInteraction.Ignore))
                {
                    if (hit.transform == null || hit.transform.root != transform.root)
                    {
                        if (hit.point.y > groundY) groundY = hit.point.y;
                    }
                }
            }

            return groundY;
        }

        /// <summary>
        /// Signed roll error (degrees, -180..+180) from wings-level upright.
        /// Positive = banked right (needs positive stick.z = roll left).
        /// Negative = banked left (needs negative stick.z = roll right).
        /// Returns 0 in near-vertical dives (|pitch| &gt; 80 deg) so pull-up starts immediately.
        /// </summary>
        private float GetSignedRollErrorDeg()
        {
            Vector3 fwd = transform.forward;
            Vector3 refUp = Vector3.ProjectOnPlane(Vector3.up, fwd);
            if (refUp.sqrMagnitude < 0.025f)
                return 0f;

            refUp.Normalize();
            float sinErr = Vector3.Dot(Vector3.Cross(transform.up, refUp), fwd);
            float cosErr = Vector3.Dot(transform.up, refUp);
            return Mathf.Atan2(sinErr, cosErr) * Mathf.Rad2Deg;
        }

        private void EngageRecovery()
        {
            state = GcasState.Recovering;
            recoveryStartTime = Time.time;
            overridePushTimer = 0f;
            smoothedPullStick = Mathf.Clamp01(-lastPilotStick.x);
            smoothedRollStick = Mathf.Clamp(lastPilotStick.z, -1.0f, 1.0f);
            recoveryGTrim = 0f;

            if (vtolAutoPilot != null)
            {
                vtolAutoPilot.AllOff();
            }

            if (mainFlightAssist != null)
            {
                mainFlightAssist.SetBrakes(0f);
            }

            StartPullUpWarning();
            UpdateRecoveryCommand();
            Main.Log("F-22A Auto-GCAS ENGAGED (alt=" + Mathf.RoundToInt(flightInfo.radarAltitude) +
                     "m, speed=" + Mathf.RoundToInt(rb.velocity.magnitude) + "m/s, margin=" +
                     Mathf.RoundToInt(currentMinMargin) + "m).");
        }

        private void UpdateRecoveryCommand()
        {
            float dt = Time.fixedDeltaTime;
            float rollErrDeg = GetSignedRollErrorDeg();
            float absRollErr = Mathf.Abs(rollErrDeg);

            // Roll upright via shortest path (positive stick.z = roll left in Unity/VTOL VR)
            float desiredRoll = Mathf.Clamp(rollErrDeg / 28.0f, -1.0f, 1.0f);
            smoothedRollStick = Mathf.MoveTowards(smoothedRollStick, desiredRoll, 4.5f * dt);

            // Roll-first gate: never pull full G while inverted (> 75 deg bank)
            float pullAuth = Mathf.InverseLerp(75.0f, 30.0f, absRollErr);

            // Escalate target G smoothly from 5.2G up to 7.5G only if terrain clearance is urgent
            float targetG = Mathf.Lerp(NominalPullG, MaxUrgentPullG, Mathf.InverseLerp(-5.0f, -60.0f, currentMinMargin));

            Vector3 vel = rb.velocity;
            float speed = Mathf.Max(vel.magnitude, 40.0f);
            float sinGamma = Mathf.Clamp(vel.y / speed, -1.0f, 1.0f);
            float cosGamma = Mathf.Sqrt(Mathf.Max(0.0f, 1.0f - sinGamma * sinGamma));

            float pitchRateMax = (mainFlightAssist != null && mainFlightAssist.pitchAngVel > 0.1f)
                ? mainFlightAssist.pitchAngVel
                : 0.75f;

            float speedScale = 1.0f;
            if (mainFlightAssist != null &&
                mainFlightAssist.useSpeedInputCurve &&
                mainFlightAssist.speedInputCurve != null &&
                mainFlightAssist.speedInputCurve.length > 0)
            {
                speedScale = Mathf.Clamp(mainFlightAssist.speedInputCurve.Evaluate(flightInfo.indicatedAirspeed), 0.25f, 1.5f);
            }

            // Exact physics feedforward pitch rate for a steady targetG pull-up:
            // omega = (targetG - cos(gamma)) * g / v, mapped directly to FlightAssist's pitch-rate stick.
            float effectivePitchRate = Mathf.Max(pitchRateMax * speedScale, 0.15f);
            float targetOmega = Mathf.Max(0.05f, (targetG - cosGamma) * 9.81f / speed);
            float ffPull = Mathf.Clamp(targetOmega / effectivePitchRate, 0.08f, 1.0f);

            // Gentle, smoothed PI trim around feedforward (eliminates stairstep oscillation against high-gain FBW)
            float gErr = targetG - smoothedPlayerGs;
            if (pullAuth > 0.75f)
            {
                recoveryGTrim = Mathf.Clamp(recoveryGTrim + gErr * 0.045f * dt, -0.10f, 0.25f);
            }

            float desiredPull = Mathf.Clamp(ffPull + recoveryGTrim + gErr * 0.022f, 0.08f, 1.0f) * pullAuth;

            // Smooth G-onset / rate-limited stick slew (crisp ~0.15 s onset, zero snap/stairstepping)
            float slewRate = (desiredPull > smoothedPullStick) ? 2.4f : 1.6f;
            smoothedPullStick = Mathf.MoveTowards(smoothedPullStick, desiredPull, slewRate * dt);

            // Verified FlightAssist sign convention: stick.x < 0 = PULL UP (nose up)!
            activeRecoveryCmd = new Vector3(-smoothedPullStick, 0f, smoothedRollStick);

            // Keep airbrakes stowed during recovery
            if (mainFlightAssist != null)
            {
                mainFlightAssist.SetBrakes(0f);
            }
        }

        private void BeginBlendOut()
        {
            StopPullUpWarning();
            state = GcasState.BlendOut;
            blendStartTime = Time.time;
            Main.Log("F-22A Auto-GCAS released control back to pilot.");
        }

        private void TriggerPilotOverride()
        {
            ReturnControl();
            overrideCooldownUntil = Time.time + PilotOverrideCooldownSec;
            Main.Log("F-22A Auto-GCAS overridden by pilot forward stick input (" + PilotOverrideCooldownSec + "s inhibit).");
        }

        private void StartPullUpWarning()
        {
            if (pullUpWarningActive || flightWarnings == null)
                return;
            pullUpWarningActive = true;
            try
            {
                flightWarnings.AddCommonWarningContinuous(FlightWarnings.CommonWarnings.PullUp);
            }
            catch
            {
            }
        }

        private void StopPullUpWarning()
        {
            if (!pullUpWarningActive) return;
            pullUpWarningActive = false;
            if (flightWarnings == null) return;
            try
            {
                flightWarnings.RemoveCommonWarning(FlightWarnings.CommonWarnings.PullUp);
            }
            catch
            {
            }
        }

        public void ToggleAutoGcas()
        {
            if (!HasLocalControl()) return;
            if (gcasMode == GcasMode.Norm)
            {
                gcasMode = GcasMode.Low;
                statusFlashText = "AGCAS LOW";
                statusFlashUntil = Time.time + 2.0f;
            }
            else if (gcasMode == GcasMode.Low)
            {
                gcasMode = GcasMode.Off;
                ReturnControl();
            }
            else
            {
                gcasMode = GcasMode.Norm;
                statusFlashText = "AGCAS NORM";
                statusFlashUntil = Time.time + 2.0f;
            }

            UpdateMfdToggleText();
            Main.Log("F-22A Auto-GCAS mode set to " + gcasMode.ToString().ToUpperInvariant() + ".");
        }

        private void UpdateMfdToggleText()
        {
            if (mfdToggleLabelText != null)
            {
                switch (gcasMode)
                {
                    case GcasMode.Low:
                        mfdToggleLabelText.text = "AGCAS: LOW";
                        break;
                    case GcasMode.Off:
                        mfdToggleLabelText.text = "AGCAS: OFF";
                        break;
                    default:
                        mfdToggleLabelText.text = "AGCAS: NORM";
                        break;
                }
            }
        }

        private void BuildHudSymbology(Transform localTf)
        {
            try
            {
                Transform collHud = localTf.Find("HUDCanvas/GlassMask/GlassMask (1)/HudParent/CollimatedHud");
                if (collHud == null)
                {
                    HUDVelVector hvv = GetComponentInChildren<HUDVelVector>(true);
                    if (hvv != null) collHud = hvv.transform.parent;
                }
                if (collHud == null) return;

                Transform velVec = collHud.Find("VelocityVector");
                if (velVec == null) return;

                // Borrow native HUD green material, color, and font from existing HUD elements
                Image vvImg = velVec.GetComponent<Image>();
                Material hudMat = vvImg != null ? vvImg.material : null;
                Color hudColor = vvImg != null ? vvImg.color : new Color(0.15f, 1f, 0.25f, 0.95f);

                Font hudFont = null;
                Transform cwTextTf = collHud.Find("CollisionWarning/Text");
                if (cwTextTf != null)
                {
                    Text cwText = cwTextTf.GetComponent<Text>();
                    if (cwText != null)
                    {
                        hudFont = cwText.font;
                        if (hudMat == null) hudMat = cwText.material;
                    }
                }
                if (hudFont == null)
                {
                    Text anyText = collHud.GetComponentInChildren<Text>(true);
                    if (anyText != null) hudFont = anyText.font;
                }

                // 1. Converging chevrons (>   <) + FLY UP parented under VelocityVector (tracks FPM!)
                hudChevronRoot = new GameObject("AutoGcasChevrons");
                RectTransform rootRt = hudChevronRoot.AddComponent<RectTransform>();
                rootRt.SetParent(velVec, false);
                rootRt.localPosition = Vector3.zero;
                rootRt.localRotation = Quaternion.identity;
                rootRt.localScale = Vector3.one;
                rootRt.sizeDelta = new Vector2(100f, 100f);

                leftChevronTf = CreateChevron(rootRt, "LeftChevron", true, hudMat, hudColor);
                rightChevronTf = CreateChevron(rootRt, "RightChevron", false, hudMat, hudColor);

                // FLY UP label centered cleanly below the X
                GameObject flyUpGo = new GameObject("FlyUpText");
                RectTransform fuRt = flyUpGo.AddComponent<RectTransform>();
                fuRt.SetParent(rootRt, false);
                fuRt.anchoredPosition = new Vector2(0f, -44f);
                fuRt.localPosition = new Vector3(0f, -44f, 0f);
                fuRt.localRotation = Quaternion.identity;
                fuRt.localScale = Vector3.one;
                fuRt.sizeDelta = new Vector2(260f, 60f);

                flyUpText = flyUpGo.AddComponent<Text>();
                flyUpText.font = hudFont;
                flyUpText.material = hudMat;
                flyUpText.color = hudColor;
                flyUpText.fontSize = 34;
                flyUpText.alignment = TextAnchor.MiddleCenter;
                flyUpText.horizontalOverflow = HorizontalWrapMode.Overflow;
                flyUpText.verticalOverflow = VerticalWrapMode.Overflow;
                flyUpText.raycastTarget = false;
                flyUpText.text = "FLY UP";
                flyUpGo.SetActive(false);

                hudChevronRoot.SetActive(false);

                // 2. Non-intrusive HUD status line (only shown for AGCAS OFF / OVRD / toggle confirm)
                GameObject statusGo = hudStatusRoot = new GameObject("AutoGcasStatusText");
                RectTransform stRt = statusGo.AddComponent<RectTransform>();
                stRt.SetParent(collHud, false);
                stRt.anchoredPosition = new Vector2(0f, -186f);
                stRt.localPosition = new Vector3(0f, -186f, 0f);
                stRt.localRotation = Quaternion.identity;
                stRt.localScale = Vector3.one;
                stRt.sizeDelta = new Vector2(300f, 50f);

                hudStatusText = statusGo.AddComponent<Text>();
                hudStatusText.font = hudFont;
                hudStatusText.material = hudMat;
                hudStatusText.color = hudColor;
                hudStatusText.fontSize = 24;
                hudStatusText.alignment = TextAnchor.MiddleCenter;
                hudStatusText.horizontalOverflow = HorizontalWrapMode.Overflow;
                hudStatusText.verticalOverflow = VerticalWrapMode.Overflow;
                hudStatusText.raycastTarget = false;
                hudStatusText.text = string.Empty;
                statusGo.SetActive(false);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error building F-22A Auto-GCAS HUD symbology: " + ex.Message);
            }
        }

        private static RectTransform CreateChevron(Transform parent, string name, bool isLeft, Material mat, Color col)
        {
            GameObject go = new GameObject(name);
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.localPosition = Vector3.zero;
            rt.localRotation = Quaternion.identity;
            rt.localScale = Vector3.one;
            rt.sizeDelta = new Vector2(40f, 40f);

            const float armLen = 28f;
            const float armThick = 3.5f;
            const float angleDeg = 38f;
            float dx = 0.5f * armLen * Mathf.Cos(angleDeg * Mathf.Deg2Rad);
            float dy = 0.5f * armLen * Mathf.Sin(angleDeg * Mathf.Deg2Rad);
            float sign = isLeft ? -1f : 1f;

            CreateHudBar(rt, "TopArm", new Vector2(sign * dx, dy), sign * angleDeg, armLen, armThick, mat, col);
            CreateHudBar(rt, "BotArm", new Vector2(sign * dx, -dy), -sign * angleDeg, armLen, armThick, mat, col);
            return rt;
        }

        private static void CreateHudBar(Transform parent, string name, Vector2 pos, float rotZ, float w, float h, Material mat, Color col)
        {
            GameObject go = new GameObject(name);
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.localPosition = new Vector3(pos.x, pos.y, 0f);
            rt.localEulerAngles = new Vector3(0f, 0f, rotZ);
            rt.localScale = Vector3.one;
            rt.sizeDelta = new Vector2(w, h);

            Image img = go.AddComponent<Image>();
            img.material = mat;
            img.color = col;
            img.raycastTarget = false;
        }

        private void UpdateHudDisplay()
        {
            float leadTime = GetWarningLeadTimeSec();

            if (hudChevronRoot != null)
            {
                if (state == GcasState.Recovering)
                {
                    if (!hudChevronRoot.activeSelf) hudChevronRoot.SetActive(true);
                    leftChevronTf.anchoredPosition = Vector2.zero;
                    rightChevronTf.anchoredPosition = Vector2.zero;

                    if (flyUpText != null)
                    {
                        bool flashOn = ((int)(Time.time * 6f) % 2) == 0;
                        flyUpText.gameObject.SetActive(flashOn);
                    }
                }
                else if (state == GcasState.Warning && timeToAvailSec < leadTime)
                {
                    if (!hudChevronRoot.activeSelf) hudChevronRoot.SetActive(true);
                    float norm = Mathf.Clamp01(timeToAvailSec / leadTime);
                    float sep = Mathf.Lerp(12f, 138f, norm);
                    leftChevronTf.anchoredPosition = new Vector2(-sep, 0f);
                    rightChevronTf.anchoredPosition = new Vector2(sep, 0f);

                    if (flyUpText != null && flyUpText.gameObject.activeSelf)
                        flyUpText.gameObject.SetActive(false);
                }
                else
                {
                    if (hudChevronRoot.activeSelf) hudChevronRoot.SetActive(false);
                    if (flyUpText != null && flyUpText.gameObject.activeSelf)
                        flyUpText.gameObject.SetActive(false);
                }
            }

            if (hudStatusText != null)
            {
                string msg = null;
                if (gcasMode == GcasMode.Off)
                {
                    msg = "AGCAS OFF";
                }
                else if (Time.time < overrideCooldownUntil)
                {
                    msg = "AGCAS OVRD";
                }
                else if (state == GcasState.Recovering)
                {
                    msg = "AUTO GCAS";
                }
                else if (Time.time < statusFlashUntil)
                {
                    msg = statusFlashText;
                }
                else if (gcasMode == GcasMode.Low)
                {
                    msg = "AGCAS LOW";
                }

                if (!string.IsNullOrEmpty(msg))
                {
                    if (hudStatusText.text != msg) hudStatusText.text = msg;
                    if (!hudStatusText.gameObject.activeSelf) hudStatusText.gameObject.SetActive(true);
                }
                else if (hudStatusText.gameObject.activeSelf)
                {
                    hudStatusText.gameObject.SetActive(false);
                }
            }
        }

        private void RemoveMfdOptionsToggle()
        {
            if (toggleButton == null) return;
            toggleButton.OnPress.RemoveListener(ToggleAutoGcas);
            var page = togglePage;
            var oldButton = previousButton;
            var buttons = page != null ? page.buttons : null;
            int index = buttons != null ? Array.IndexOf(buttons, toggleButton) : -1;
            togglePage = null;
            toggleButton = previousButton = null;
            if (index < 0) return; // Another owner has already replaced our entry.

            if (oldButton != null)
            {
                buttons[index] = oldButton;
            }
            else
            {
                var remaining = new MFDPage.MFDButtonInfo[buttons.Length - 1];
                Array.Copy(buttons, remaining, index);
                Array.Copy(buttons, index + 1, remaining, index, remaining.Length - index);
                page.buttons = remaining;
            }

            if (!page.isOpen || page.mfd == null || page.mfd.activePage != page) return;
            if (oldButton != null)
                page.SetPageButton(oldButton);
            else
                page.mfd.SetButton(MFD.MFDButtons.L5, string.Empty, string.Empty, null, null, null);
        }

        private void InstallMfdOptionsToggle(Transform localTf)
        {
            try
            {
                MFDPage[] pages = localTf.GetComponentsInChildren<MFDPage>(true);
                MFDPage optionsPage = null;
                for (int i = 0; i < pages.Length; i++)
                {
                    if (pages[i] != null && string.Equals(pages[i].pageName, "options", StringComparison.OrdinalIgnoreCase))
                    {
                        optionsPage = pages[i];
                        break;
                    }
                }
                if (optionsPage == null) return;

                // Clone AltWarnOptionsLabel box for identical native MFD styling at L5
                Transform altWarnLbl = optionsPage.transform.Find("AltWarnOptionsLabel");
                if (altWarnLbl != null && optionsPage.transform.Find("AgcasOptionsLabel") == null)
                {
                    GameObject clone = mfdLabelRoot = Instantiate(altWarnLbl.gameObject, optionsPage.transform);
                    clone.name = "AgcasOptionsLabel";

                    // Strip localization components so our dynamic ON/OFF label isn't overwritten
                    MonoBehaviour[] mbs = clone.GetComponentsInChildren<MonoBehaviour>(true);
                    for (int i = 0; i < mbs.Length; i++)
                    {
                        if (mbs[i] != null && mbs[i].GetType().Name.IndexOf("Localization", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            Destroy(mbs[i]);
                        }
                    }

                    RectTransform srcRt = altWarnLbl as RectTransform;
                    RectTransform dstRt = clone.transform as RectTransform;
                    if (srcRt != null && dstRt != null)
                    {
                        float targetY = Mathf.Max(srcRt.anchoredPosition.y - 19.6f, -42.0f);
                        dstRt.anchoredPosition = new Vector2(srcRt.anchoredPosition.x, targetY);
                        Vector3 lp = dstRt.localPosition;
                        lp.z = 0f;
                        dstRt.localPosition = lp;
                    }

                    mfdToggleLabelText = clone.GetComponentInChildren<Text>(true);
                    UpdateMfdToggleText();
                }

                // Append L5 button to OptionsPage.buttons
                MFDPage.MFDButtonInfo agcasBtn = new MFDPage.MFDButtonInfo();
                agcasBtn.button = MFD.MFDButtons.L5;
                agcasBtn.label = string.Empty;
                agcasBtn.toolTip = "Cycle Auto-GCAS (NORM / LOW / OFF)";
                agcasBtn.OnPress = new UnityEvent();
                agcasBtn.OnHold = new UnityEvent();
                agcasBtn.OnRelease = new UnityEvent();
                togglePage = optionsPage;
                toggleButton = agcasBtn;
                agcasBtn.OnPress.AddListener(ToggleAutoGcas);

                MFDPage.MFDButtonInfo[] existing = optionsPage.buttons ?? new MFDPage.MFDButtonInfo[0];
                int replaceIdx = -1;
                for (int i = 0; i < existing.Length; i++)
                {
                    if (existing[i] != null && existing[i].button == MFD.MFDButtons.L5)
                    {
                        replaceIdx = i;
                        break;
                    }
                }

                if (replaceIdx >= 0)
                {
                    previousButton = existing[replaceIdx];
                    existing[replaceIdx] = agcasBtn;
                }
                else
                {
                    MFDPage.MFDButtonInfo[] expanded = new MFDPage.MFDButtonInfo[existing.Length + 1];
                    Array.Copy(existing, expanded, existing.Length);
                    expanded[existing.Length] = agcasBtn;
                    optionsPage.buttons = expanded;
                }

                if (optionsPage.isOpen && optionsPage.mfd != null)
                {
                    optionsPage.SetPageButton(agcasBtn);
                }
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error installing F-22A Auto-GCAS MFD toggle: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(FlightAssist), "SetPitchYawRoll")]
    internal static class FlightAssist_SetPitchYawRoll_AutoGcas_Patch
    {
        private static void Prefix(FlightAssist __instance, Vector3 pitchYawRoll)
        {
            AssistBinding binding;
            if (AutoGcasRegistry.TryGetBinding(__instance, out binding))
                binding.Input.Pilot = pitchYawRoll;
        }
    }

    [HarmonyPatch(typeof(FlightAssist), "FixedUpdate")]
    internal static class FlightAssist_FixedUpdate_AutoGcas_Patch
    {
        private static void Prefix(FlightAssist __instance)
        {
            AssistBinding binding;
            if (AutoGcasRegistry.TryGetBinding(__instance, out binding))
                binding.Controller.ApplyToFlightAssistBeforeFixedUpdate(binding);
        }
    }
}
