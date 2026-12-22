using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace F16RealismMod
{
    /// <summary>
    /// Predictive Auto-GCAS + Auto-ACAS + Auto Deep-Stall Recovery for the F-16C/D Block 70/72 Viper.
    ///
    /// Modeled after the USAF / AFRL / Lockheed Martin F-16 Auto-GCAS (the first operational fighter
    /// Auto-GCAS, fielded on F-16C/D Block 40/50 in 2014):
    /// - Real-time 3D 2-phase turn-aware recovery trajectory solver (~20 Hz): roll-to-wings-level
    ///   followed by a speed-scaled 5G pull-up arc sampled against terrain heightmaps, physics
    ///   colliders, and ocean.
    /// - Load-factor-aware gravity sag and live flight-path turn rate keep upright banked canyon/NOE
    ///   turns nuisance-free while still recovering dives, bunts, knife-edge slicing, and inverted dives.
    /// - Native collimated HUD converging chevrons (&gt;   &lt;) centered on the Velocity Vector (FPM)
    ///   when T_avail drops below warning lead time; snaps to &gt;&lt; (X) + FLY UP with Betty "PULL UP"
    ///   audio on recovery.
    /// - Drives the F-16's native FlightAssist FBW cleanly (rolls upright first if inverted so it
    ///   never pulls into terrain, pulls ~5.2G escalating up to ~7.5G on steep rising cliffs, retracts
    ///   speedbrakes, disengages conflicting autopilot modes, and recovers unconscious G-LOC'd pilots).
    /// - Automatically inhibited with landing gear down, on the ground, or below ~117 kt.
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

        public static bool IsF16GameObject(GameObject go)
        {
            if (go == null) return false;

            ExternalVehicleInfo ext = go.GetComponent<ExternalVehicleInfo>();
            if (ext != null && !string.IsNullOrEmpty(ext.vehicleName))
            {
                return string.Equals(ext.vehicleName, F16LoadoutPatch.F16VehicleName, StringComparison.OrdinalIgnoreCase);
            }

            string nm = go.name ?? string.Empty;
            return nm.StartsWith("F-16", StringComparison.OrdinalIgnoreCase) ||
                   nm.StartsWith("Viper", StringComparison.OrdinalIgnoreCase);
        }

        public static void AttachIfF16(PlayerVehicleSetup pvs)
        {
            if (Unloaded || pvs == null || pvs.gameObject == null)
                return;

            if (!IsF16GameObject(pvs.gameObject))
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

    /// <summary>
    /// Pure-managed 3D Closest Point of Approach (CPA) solver for Block 70/72 Auto-ACAS
    /// (Automatic Air Collision Avoidance System) and Block 60/70 Auto Deep-Stall Recovery.
    /// </summary>
    internal static class F16AcasLogic
    {
        internal const float LookaheadSec = 4.5f;
        internal const float WarningTimeSec = 3.0f;
        internal const float WarningDistMeters = 95.0f;
        internal const float TriggerTimeSec = 1.6f;
        internal const float TriggerDistMeters = 42.0f;
        internal const float MinClosingSpeedMs = 18.0f;
        internal const float DeepStallEnterAoaDeg = 42.0f;
        internal const float DeepStallExitAoaDeg = 22.0f;
        internal const float DeepStallMaxIasMs = 62.0f;

        /// <summary>
        /// Computes 3D Closest Point of Approach between ownship and another aircraft within [0, maxLookaheadSec].
        /// Returns true if closing faster than MinClosingSpeedMs and CPA occurs ahead in time.
        /// </summary>
        internal static bool ComputeCpa(
            Vector3 ownPos,
            Vector3 ownVel,
            Vector3 otherPos,
            Vector3 otherVel,
            float maxLookaheadSec,
            out float timeToCpaSec,
            out float minDistMeters,
            out Vector3 separationAtCpa)
        {
            Vector3 relPos = otherPos - ownPos;
            Vector3 relVel = otherVel - ownVel;
            float relVelSqr = relVel.sqrMagnitude;
            float curDist = relPos.magnitude;

            if (curDist < 1f)
            {
                timeToCpaSec = 0f;
                minDistMeters = curDist;
                separationAtCpa = -relPos;
                return true;
            }

            // Positive closing speed when moving toward each other (relPos . relVel < 0)
            float closingSpeed = -Vector3.Dot(relPos, relVel) / curDist;
            if (closingSpeed < MinClosingSpeedMs || relVelSqr < 1e-3f)
            {
                timeToCpaSec = 99f;
                minDistMeters = curDist;
                separationAtCpa = Vector3.zero;
                return false;
            }

            float t = Mathf.Clamp(-Vector3.Dot(relPos, relVel) / relVelSqr, 0f, maxLookaheadSec);
            Vector3 relAtCpa = relPos + relVel * t;
            timeToCpaSec = t;
            minDistMeters = relAtCpa.magnitude;
            // Vector pointing AWAY from the conflicting aircraft at CPA
            separationAtCpa = -relAtCpa;
            return true;
        }

        internal static bool ShouldTriggerAcasRecovery(float timeToCpaSec, float minDistMeters)
        {
            return timeToCpaSec >= 0.05f && timeToCpaSec <= TriggerTimeSec && minDistMeters <= TriggerDistMeters;
        }

        internal static bool ShouldTriggerAcasWarning(float timeToCpaSec, float minDistMeters)
        {
            return timeToCpaSec >= 0.05f && timeToCpaSec <= WarningTimeSec && minDistMeters <= WarningDistMeters;
        }

        internal static bool ShouldEngageDeepStallRecovery(
            float absAoaDeg,
            float indicatedAirspeedMs,
            bool isLanded,
            bool gearRetracted)
        {
            return !isLanded && gearRetracted &&
                   absAoaDeg >= DeepStallEnterAoaDeg &&
                   indicatedAirspeedMs <= DeepStallMaxIasMs;
        }

        internal static bool ShouldReleaseDeepStallRecovery(float absAoaDeg, float indicatedAirspeedMs)
        {
            return absAoaDeg <= DeepStallExitAoaDeg || indicatedAirspeedMs >= 85.0f;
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

        private enum RecoveryCause
        {
            None,
            TerrainGcas,
            AirCollisionAcas,
            DeepStall
        }

        // Tuning constants (F-16C Block 50+)
        private const float PredictIntervalSec = 0.05f;
        private const float MinArmedSpeedMs = 60.0f;          // ~117 kt
        private const float NormBufferMeters = 35.0f;         // ~115 ft AGL (default NORM mode)
        private const float LowBufferMeters = 15.0f;          // ~50 ft AGL (combat NOE LOW mode)
        private const float NormWarningLeadTimeSec = 2.2f;    // HUD chevrons appear at T_avail < 2.2 s
        private const float LowWarningLeadTimeSec = 1.5f;     // tighter NOE chevron window
        private const float RollRateEstimateDegSec = 220.0f;
        private const float FbwLatencySec = 0.10f;
        private const float NominalPullG = 5.2f;              // crisp recovery below G-LOC threshold
        private const float MaxUrgentPullG = 7.5f;            // escalates only for steep rising cliffs
        private const float MinRecoveryDurationSec = 0.30f;
        private const float BlendOutDurationSec = 0.40f;
        private const float PilotOverridePushThreshold = 0.60f;
        private const float PilotOverrideHoldSec = 0.18f;
        private const float PilotOverrideCooldownSec = 4.0f;

        private bool initialized;
        private int activationFrame;
        private Transform localTf;
        private GcasMode gcasMode = GcasMode.Norm;
        private GcasState state = GcasState.Idle;
        private RecoveryCause recoveryCause = RecoveryCause.None;
        private Actor myActor;
        private Vector3 acasEscapeWorldDir = Vector3.up;
        private float acasWarningUntil;

        private FlightInfo flightInfo;
        private Rigidbody rb;
        private readonly List<AssistBinding> bindings = new List<AssistBinding>();
        private AssistBinding mainBinding;
        private FlightAssist mainFlightAssist => mainBinding.Assist;
        private VTOLAutoPilot vtolAutoPilot;
        private GearAnimator gearAnimator;
        private FlightWarnings flightWarnings;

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

        private GameObject hudChevronRoot;
        private RectTransform leftChevronTf;
        private RectTransform rightChevronTf;
        private Text flyUpText;
        private Text hudStatusText;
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
            myActor = GetComponent<Actor>();
            flightInfo = GetComponent<FlightInfo>() ?? GetComponentInChildren<FlightInfo>(true);
            rb = GetComponent<Rigidbody>();
            FlightAssist[] allFlightAssists = GetComponentsInChildren<FlightAssist>(true);
            vtolAutoPilot = GetComponent<VTOLAutoPilot>() ?? GetComponentInChildren<VTOLAutoPilot>(true);
            gearAnimator = GetComponentInChildren<GearAnimator>(true);
            flightWarnings = GetComponent<FlightWarnings>() ?? GetComponentInChildren<FlightWarnings>(true);

            if (flightInfo == null || rb == null || allFlightAssists.Length == 0)
            {
                Main.LogWarn("Auto-GCAS could not find required flight components on F-16C; disabling.");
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

            BuildHudSymbology(localTf);
            InstallMfdOptionsToggle(localTf);

            initialized = true;
            Main.Log("F-16C Auto-GCAS initialized (mode=NORM default, NORM/LOW/OFF on MFD OPT->L5, turn-aware 5.2G terrain recovery, forward-stick override).");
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
            mainBinding = null;
            localTf = null;
            myActor = null;
            flightInfo = null;
            rb = null;
            recoveryCause = RecoveryCause.None;
            acasWarningUntil = 0f;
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

        private bool IsDeepStallArmed()
        {
            if (gcasMode == GcasMode.Off) return false;
            if (Time.time < overrideCooldownUntil) return false;
            if (flightInfo.isLanded) return false;
            if (gearAnimator != null && gearAnimator.GetCurrentState() != GearAnimator.GearStates.Retracted)
                return false;
            if (mainFlightAssist != null && !mainFlightAssist.assistEnabled)
                return false;
            return true;
        }

        internal void ApplyToFlightAssistBeforeFixedUpdate(AssistBinding binding)
        {
            if (!IsOverridingControls) return;
            bool armedNow = recoveryCause == RecoveryCause.DeepStall ? IsDeepStallArmed() : IsArmed();
            if (!armedNow || BlendFinished())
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
            recoveryCause = RecoveryCause.None;
            overridePushTimer = 0f;
            StopPullUpWarning();
        }

        private void FixedUpdate()
        {
            if (!HasLocalControl())
                return;

            UpdateFlightKinematics(Time.fixedDeltaTime);

            if (state == GcasState.Recovering)
            {
                bool pilotOverrideStick = recoveryCause == RecoveryCause.DeepStall
                    ? (-lastPilotStick.x > PilotOverridePushThreshold)
                    : (lastPilotStick.x > PilotOverridePushThreshold);
                if (pilotOverrideStick)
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

            if (BlendFinished()) ReturnControl();

            // Auto Deep-Stall Recovery works even below MinArmedSpeedMs (deep stall occurs at low IAS < 120 kt)
            bool gearRetracted = gearAnimator == null || gearAnimator.GetCurrentState() == GearAnimator.GearStates.Retracted;
            bool canAutoProtect = IsDeepStallArmed();

            if (canAutoProtect && state == GcasState.Recovering && recoveryCause == RecoveryCause.DeepStall)
            {
                if (F16AcasLogic.ShouldReleaseDeepStallRecovery(Mathf.Abs(flightInfo.aoa), flightInfo.indicatedAirspeed) &&
                    (Time.time - recoveryStartTime) >= MinRecoveryDurationSec)
                {
                    BeginBlendOut();
                }
                else
                {
                    UpdateDeepStallRecoveryCommand();
                }
                return;
            }

            if (canAutoProtect && state != GcasState.Recovering &&
                F16AcasLogic.ShouldEngageDeepStallRecovery(Mathf.Abs(flightInfo.aoa), flightInfo.indicatedAirspeed, flightInfo.isLanded, gearRetracted))
            {
                EngageDeepStallRecovery();
                return;
            }

            if (!IsArmed())
            {
                if (state != GcasState.Idle) ReturnControl();
                timeToAvailSec = 99f;
                return;
            }

            if (Time.time >= nextPredictTime)
            {
                nextPredictTime = Time.time + PredictIntervalSec;
                EvaluatePredictiveEnvelope();
                // Auto-ACAS runs whenever Auto-GCAS is not actively pulling away from terrain
                if (recoveryCause != RecoveryCause.TerrainGcas)
                    EvaluateAutoAcas();
            }

            if (state == GcasState.Recovering)
            {
                if (recoveryCause == RecoveryCause.AirCollisionAcas)
                    UpdateAcasRecoveryCommand();
                else if (recoveryCause == RecoveryCause.DeepStall)
                    UpdateDeepStallRecoveryCommand();
                else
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

            // Terrain Auto-GCAS always preempts Auto-ACAS or Deep-Stall if ground margin hits zero
            if (marginNow <= 0f && state == GcasState.Recovering && recoveryCause != RecoveryCause.TerrainGcas)
            {
                timeToAvailSec = 0f;
                EngageRecovery();
                return;
            }

            if (state == GcasState.Recovering && recoveryCause == RecoveryCause.TerrainGcas)
            {
                timeToAvailSec = 0f;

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

            if (marginNow > 240f && rb.velocity.y > -25f)
            {
                timeToAvailSec = 99f;
                if (state == GcasState.Warning)
                    state = GcasState.Idle;
                return;
            }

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

            float uprightLiftG = smoothedPlayerGs * Mathf.Cos(absBankDeg * Mathf.Deg2Rad);
            float netSagAccel = Mathf.Clamp((1.0f - uprightLiftG) * 9.81f, 0f, 12.0f);
            float phase0Sag = (absBankDeg > 70f || smoothedPlayerGs < 0.35f) ? netSagAccel : (netSagAccel * 0.40f);
            float rollUnloadSag = Mathf.Lerp(0f, 7.5f, Mathf.InverseLerp(70f, 110f, absBankDeg));
            float phase1Sag = Mathf.Max(netSagAccel, rollUnloadSag);

            float activeYawRate = (absBankDeg < 105f && speed > 55f)
                ? Mathf.Clamp(smoothedYawRateRadSec, -0.35f, 0.35f)
                : 0f;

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

            float speedRatio = Mathf.Clamp(speed / 150f, 0.45f, 1f);
            float availG = Mathf.Clamp(5.0f * speedRatio * speedRatio, 2.4f, 5.0f);
            float dt = 0.18f;
            float elapsedArc = 0f;

            for (int step = 0; step < 24; step++)
            {
                float netAccel = Mathf.Max(1.0f, (availG - Mathf.Cos(gamma)) * 9.81f * 0.95f);
                float dGamma = (netAccel / speed) * dt;
                gamma = Mathf.Min(gamma + dGamma, 0.45f);

                Vector3 stepDir = horizDir * Mathf.Cos(gamma) + Vector3.up * Mathf.Sin(gamma);
                p += stepDir * (speed * dt);
                elapsedArc += dt;

                bool nearEnough = (p - rb.position).sqrMagnitude < 2600f * 2600f;
                float gnd = SampleGroundAltitude(p, nearEnough);
                float m = p.y - (gnd + bufferMeters);
                if (m < minMargin) minMargin = m;
                if (minMargin <= -80f) return minMargin;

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
            recoveryCause = RecoveryCause.TerrainGcas;
            recoveryStartTime = Time.time;
            overridePushTimer = 0f;
            smoothedPullStick = Mathf.Clamp01(-lastPilotStick.x);
            smoothedRollStick = Mathf.Clamp(lastPilotStick.z, -1.0f, 1.0f);
            recoveryGTrim = 0f;

            if (vtolAutoPilot != null)
                vtolAutoPilot.AllOff();

            if (mainFlightAssist != null)
                mainFlightAssist.SetBrakes(0f);

            StartPullUpWarning();
            UpdateRecoveryCommand();
            Main.Log("F-16C Auto-GCAS ENGAGED (alt=" + Mathf.RoundToInt(flightInfo.radarAltitude) +
                     "m, speed=" + Mathf.RoundToInt(rb.velocity.magnitude) + "m/s, margin=" +
                     Mathf.RoundToInt(currentMinMargin) + "m).");
        }

        private void UpdateRecoveryCommand()
        {
            float dt = Time.fixedDeltaTime;
            float rollErrDeg = GetSignedRollErrorDeg();
            float absRollErr = Mathf.Abs(rollErrDeg);

            float desiredRoll = Mathf.Clamp(rollErrDeg / 28.0f, -1.0f, 1.0f);
            smoothedRollStick = Mathf.MoveTowards(smoothedRollStick, desiredRoll, 4.5f * dt);

            float pullAuth = Mathf.InverseLerp(75.0f, 30.0f, absRollErr);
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

            float effectivePitchRate = Mathf.Max(pitchRateMax * speedScale, 0.15f);
            float targetOmega = Mathf.Max(0.05f, (targetG - cosGamma) * 9.81f / speed);
            float ffPull = Mathf.Clamp(targetOmega / effectivePitchRate, 0.08f, 1.0f);

            float gErr = targetG - smoothedPlayerGs;
            if (pullAuth > 0.75f)
            {
                recoveryGTrim = Mathf.Clamp(recoveryGTrim + gErr * 0.045f * dt, -0.10f, 0.25f);
            }

            float desiredPull = Mathf.Clamp(ffPull + recoveryGTrim + gErr * 0.022f, 0.08f, 1.0f) * pullAuth;
            float slewRate = (desiredPull > smoothedPullStick) ? 2.4f : 1.6f;
            smoothedPullStick = Mathf.MoveTowards(smoothedPullStick, desiredPull, slewRate * dt);

            activeRecoveryCmd = new Vector3(-smoothedPullStick, 0f, smoothedRollStick);

            if (mainFlightAssist != null)
                mainFlightAssist.SetBrakes(0f);
        }

        private void EvaluateAutoAcas()
        {
            if (myActor == null || !myActor.alive || rb == null) return;
            TargetManager tm = TargetManager.instance;
            if (tm == null || tm.allActors == null) return;

            Vector3 ownPos = rb.position;
            Vector3 ownVel = rb.velocity;
            float bestT = 99f;
            float bestMinDist = 9999f;
            Vector3 bestSep = Vector3.up;
            bool threatFound = false;

            for (int i = 0; i < tm.allActors.Count; i++)
            {
                Actor other = tm.allActors[i];
                if (other == null || other == myActor || !other.alive || !other.gameObject.activeInHierarchy)
                    continue;
                Actor.Roles role = other.finalCombatRole != Actor.Roles.None ? other.finalCombatRole : other.role;
                if (role != Actor.Roles.Air) continue;
                if (other.velocity.sqrMagnitude < 25f * 25f) continue; // ignore parked aircraft on runway/carrier

                Vector3 dPos = other.position - ownPos;
                if (dPos.sqrMagnitude > 1600f * 1600f) continue;

                float tCpa, minDist;
                Vector3 sep;
                if (!F16AcasLogic.ComputeCpa(ownPos, ownVel, other.position, other.velocity, F16AcasLogic.LookaheadSec,
                        out tCpa, out minDist, out sep))
                    continue;

                if (minDist < bestMinDist)
                {
                    bestMinDist = minDist;
                    bestT = tCpa;
                    bestSep = sep;
                    threatFound = true;
                }
            }

            if (state == GcasState.Recovering && recoveryCause == RecoveryCause.AirCollisionAcas)
            {
                if ((Time.time - recoveryStartTime) >= MinRecoveryDurationSec &&
                    (!threatFound || bestMinDist > F16AcasLogic.WarningDistMeters * 0.85f || bestT > F16AcasLogic.WarningTimeSec))
                {
                    BeginBlendOut();
                }
                else if (threatFound)
                {
                    acasEscapeWorldDir = ChooseSafeAcasEscapeDir(bestSep);
                }
                return;
            }

            if (!threatFound) return;

            if (F16AcasLogic.ShouldTriggerAcasRecovery(bestT, bestMinDist))
            {
                EngageAcasRecovery(ChooseSafeAcasEscapeDir(bestSep), bestMinDist, bestT);
            }
            else if (F16AcasLogic.ShouldTriggerAcasWarning(bestT, bestMinDist))
            {
                acasWarningUntil = Time.time + 0.35f;
            }
        }

        private Vector3 ChooseSafeAcasEscapeDir(Vector3 separationAtCpa)
        {
            Vector3 dir = separationAtCpa.sqrMagnitude > 1e-3f ? separationAtCpa.normalized : Vector3.up;
            // Bias escape away from terrain when flying below 400 m AGL
            if (flightInfo != null && flightInfo.radarAltitude < 400f && dir.y < 0.25f)
            {
                dir.y = 0.55f;
                dir.Normalize();
            }
            return dir;
        }

        private void EngageAcasRecovery(Vector3 escapeDir, float minDist, float tCpa)
        {
            state = GcasState.Recovering;
            recoveryCause = RecoveryCause.AirCollisionAcas;
            recoveryStartTime = Time.time;
            overridePushTimer = 0f;
            acasEscapeWorldDir = escapeDir;
            smoothedPullStick = Mathf.Clamp01(-lastPilotStick.x);
            smoothedRollStick = Mathf.Clamp(lastPilotStick.z, -1f, 1f);
            if (vtolAutoPilot != null) vtolAutoPilot.AllOff();
            StartPullUpWarning();
            UpdateAcasRecoveryCommand();
            Main.Log("F-16C Auto-ACAS ENGAGED (minDist=" + Mathf.RoundToInt(minDist) + "m, tCPA=" + tCpa.ToString("0.1") + "s).");
        }

        private void UpdateAcasRecoveryCommand()
        {
            float dt = Time.fixedDeltaTime;
            Vector3 fwd = transform.forward;
            Vector3 desiredLift = Vector3.ProjectOnPlane(acasEscapeWorldDir, fwd);
            if (desiredLift.sqrMagnitude < 0.01f) desiredLift = Vector3.ProjectOnPlane(Vector3.up, fwd);
            desiredLift.Normalize();

            float sinErr = Vector3.Dot(Vector3.Cross(transform.up, desiredLift), fwd);
            float cosErr = Vector3.Dot(transform.up, desiredLift);
            float rollErrDeg = Mathf.Atan2(sinErr, cosErr) * Mathf.Rad2Deg;

            float desiredRoll = Mathf.Clamp(rollErrDeg / 26f, -1f, 1f);
            smoothedRollStick = Mathf.MoveTowards(smoothedRollStick, desiredRoll, 5.0f * dt);

            float pullAuth = Mathf.InverseLerp(80f, 25f, Mathf.Abs(rollErrDeg));
            float desiredPull = 0.65f * pullAuth;
            smoothedPullStick = Mathf.MoveTowards(smoothedPullStick, desiredPull, 2.8f * dt);
            activeRecoveryCmd = new Vector3(-smoothedPullStick, 0f, smoothedRollStick);
        }

        private void EngageDeepStallRecovery()
        {
            state = GcasState.Recovering;
            recoveryCause = RecoveryCause.DeepStall;
            recoveryStartTime = Time.time;
            overridePushTimer = 0f;
            smoothedPullStick = 0f;
            smoothedRollStick = 0f;
            if (vtolAutoPilot != null) vtolAutoPilot.AllOff();
            if (mainFlightAssist != null) mainFlightAssist.SetBrakes(0f);
            UpdateDeepStallRecoveryCommand();
            Main.Log("F-16C Block 70 Auto Deep-Stall Recovery ENGAGED (AoA=" + Mathf.RoundToInt(flightInfo.aoa) + " deg).");
        }

        private void UpdateDeepStallRecoveryCommand()
        {
            float dt = Time.fixedDeltaTime;
            float rollErr = GetSignedRollErrorDeg();
            float desiredRoll = Mathf.Clamp(rollErr / 40f, -0.5f, 0.5f);
            smoothedRollStick = Mathf.MoveTowards(smoothedRollStick, desiredRoll, 3.0f * dt);
            // Pitch nose down (+X stick) smoothly to break deep-stall hang
            float noseDown = flightInfo != null && flightInfo.aoa < 0f ? -0.65f : 0.72f;
            activeRecoveryCmd = new Vector3(noseDown, 0f, smoothedRollStick);
        }

        private void BeginBlendOut()
        {
            StopPullUpWarning();
            state = GcasState.BlendOut;
            blendStartTime = Time.time;
            Main.Log("F-16C Auto-GCAS released control back to pilot.");
        }

        private void TriggerPilotOverride()
        {
            ReturnControl();
            overrideCooldownUntil = Time.time + PilotOverrideCooldownSec;
            Main.Log("F-16C Auto-GCAS overridden by pilot forward stick input (" + PilotOverrideCooldownSec + "s inhibit).");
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
            Main.Log("F-16C Auto-GCAS mode set to " + gcasMode.ToString().ToUpperInvariant() + ".");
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

                hudChevronRoot = new GameObject("AutoGcasChevrons");
                RectTransform rootRt = hudChevronRoot.AddComponent<RectTransform>();
                rootRt.SetParent(velVec, false);
                rootRt.localPosition = Vector3.zero;
                rootRt.localRotation = Quaternion.identity;
                rootRt.localScale = Vector3.one;
                rootRt.sizeDelta = new Vector2(100f, 100f);

                leftChevronTf = CreateChevron(rootRt, "LeftChevron", true, hudMat, hudColor);
                rightChevronTf = CreateChevron(rootRt, "RightChevron", false, hudMat, hudColor);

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
                Main.LogWarn("Error building F-16C Auto-GCAS HUD symbology: " + ex.Message);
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
                    if (recoveryCause == RecoveryCause.AirCollisionAcas) msg = "AUTO ACAS";
                    else if (recoveryCause == RecoveryCause.DeepStall) msg = "DEEP STALL";
                    else msg = "AUTO GCAS";
                }
                else if (Time.time < acasWarningUntil)
                {
                    msg = "TRAFFIC";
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

                Transform altWarnLbl = optionsPage.transform.Find("AltWarnOptionsLabel");
                if (altWarnLbl != null && optionsPage.transform.Find("AgcasOptionsLabel") == null)
                {
                    GameObject clone = mfdLabelRoot = Instantiate(altWarnLbl.gameObject, optionsPage.transform);
                    clone.name = "AgcasOptionsLabel";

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
                Main.LogWarn("Error installing F-16C Auto-GCAS MFD toggle: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlight")]
    internal static class PlayerVehicleSetup_SetupForFlight_F16Gcas_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try
            {
                AutoGcasRegistry.AttachIfF16(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error attaching F-16C Auto-GCAS in SetupForFlight: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlightMP")]
    internal static class PlayerVehicleSetup_SetupForFlightMP_F16Gcas_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try
            {
                AutoGcasRegistry.AttachIfF16(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error attaching F-16C Auto-GCAS in SetupForFlightMP: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(FlightAssist), "SetPitchYawRoll")]
    internal static class FlightAssist_SetPitchYawRoll_F16Gcas_Patch
    {
        private static void Prefix(FlightAssist __instance, Vector3 pitchYawRoll)
        {
            AssistBinding binding;
            if (AutoGcasRegistry.TryGetBinding(__instance, out binding))
                binding.Input.Pilot = pitchYawRoll;
        }
    }

    [HarmonyPatch(typeof(FlightAssist), "FixedUpdate")]
    internal static class FlightAssist_FixedUpdate_F16Gcas_Patch
    {
        private static void Prefix(FlightAssist __instance)
        {
            AssistBinding binding;
            if (AutoGcasRegistry.TryGetBinding(__instance, out binding))
                binding.Controller.ApplyToFlightAssistBeforeFixedUpdate(binding);
        }
    }
}
