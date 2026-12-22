using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using VTOLVR.DLC.Rotorcraft;

namespace AH94StabilityMod
{
    /// <summary>
    /// Reversible MFD bezel button wrapper (restores displaced/added buttons cleanly on unload).
    /// </summary>
    internal sealed class AH94PageButton
    {
        private readonly MFDPage page;
        private readonly MFDPage.MFDButtonInfo previous;
        private bool restored;

        internal readonly MFDPage.MFDButtonInfo Button;

        internal static bool IsOccupied(MFDPage page, MFD.MFDButtons slot)
        {
            if (page == null || page.buttons == null) return false;
            for (int i = 0; i < page.buttons.Length; i++)
            {
                if (page.buttons[i] != null && page.buttons[i].button == slot)
                    return true;
            }
            return false;
        }

        internal AH94PageButton(MFDPage page, MFDPage.MFDButtonInfo button)
        {
            this.page = page;
            Button = button;
            if (page == null || button == null)
            {
                restored = true;
                return;
            }

            MFDPage.MFDButtonInfo[] existing = page.buttons ?? new MFDPage.MFDButtonInfo[0];
            int idx = -1;
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i] != null && existing[i].button == button.button)
                {
                    idx = i;
                    break;
                }
            }

            if (idx >= 0)
            {
                previous = existing[idx];
                existing[idx] = button;
            }
            else
            {
                var expanded = new MFDPage.MFDButtonInfo[existing.Length + 1];
                Array.Copy(existing, expanded, existing.Length);
                expanded[existing.Length] = button;
                page.buttons = expanded;
            }

            Refresh();
        }

        internal void Refresh()
        {
            if (restored || page == null || Button == null) return;
            if (page.isOpen && page.mfd != null && page.mfd.activePage == page)
                page.SetPageButton(Button);
        }

        internal void Restore()
        {
            if (restored) return;
            restored = true;
            if (page == null || Button == null) return;

            MFDPage.MFDButtonInfo[] buttons = page.buttons;
            int idx = buttons != null ? Array.IndexOf(buttons, Button) : -1;
            if (idx < 0) return;

            if (previous != null)
            {
                buttons[idx] = previous;
            }
            else
            {
                var shrunk = new MFDPage.MFDButtonInfo[buttons.Length - 1];
                Array.Copy(buttons, shrunk, idx);
                Array.Copy(buttons, idx + 1, shrunk, idx, shrunk.Length - idx);
                page.buttons = shrunk;
            }

            if (page.isOpen && page.mfd != null && page.mfd.activePage == page)
            {
                if (previous != null)
                    page.SetPageButton(previous);
                else
                    page.mfd.SetButton(Button.button, string.Empty, string.Empty, null, null, null);
            }
        }
    }

    internal static class AH94StabilityPatch
    {
        private static readonly AccessTools.FieldRef<FlightAssist, Vector3> StickRef =
            AccessTools.FieldRefAccess<FlightAssist, Vector3>("stick");
        private static readonly AccessTools.FieldRef<FlightAssist, float> InputBlendRef =
            AccessTools.FieldRefAccess<FlightAssist, float>("inputBlend");
        internal static readonly AccessTools.FieldRef<PID, float> PidAccRef =
            AccessTools.FieldRefAccess<PID, float>("acc");

        private static readonly Dictionary<FlightAssist, AH94StabilityController> RegisteredAssists =
            new Dictionary<FlightAssist, AH94StabilityController>();

        // Persisted across respawns in the same play session
        private static AH94FmcMode sessionMode = AH94FmcMode.Acah;
        private static int sessionCenterThrowIdx = 0; // default 18 deg

        internal static AH94FmcMode SessionMode
        {
            get => sessionMode;
            set => sessionMode = value;
        }

        internal static int SessionCenterThrowIdx
        {
            get => sessionCenterThrowIdx;
            set => sessionCenterThrowIdx = value;
        }

        internal static bool IsAH94GameObject(GameObject go)
        {
            if (go == null) return false;
            string nm = go.name ?? string.Empty;
            if (nm.IndexOf("proxy", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            if (nm.StartsWith("AH-94", StringComparison.OrdinalIgnoreCase))
                return true;

            VehicleMaster vm = go.GetComponent<VehicleMaster>();
            if (vm != null && vm.playerVehicle != null &&
                string.Equals(vm.playerVehicle.vehicleName, "AH-94", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        internal static void ApplyToSpawnedAH94(PlayerVehicleSetup pvs)
        {
            if (pvs == null || pvs.gameObject == null || !IsAH94GameObject(pvs.gameObject))
                return;

            var ctrl = pvs.gameObject.GetComponent<AH94StabilityController>();
            if (ctrl == null)
                ctrl = pvs.gameObject.AddComponent<AH94StabilityController>();
            ctrl.InitializeForVehicle(pvs.gameObject);
        }

        internal static void AttachToExistingAH94s()
        {
            foreach (PlayerVehicleSetup pvs in UnityEngine.Object.FindObjectsOfType<PlayerVehicleSetup>())
            {
                if (pvs != null && IsAH94GameObject(pvs.gameObject))
                    ApplyToSpawnedAH94(pvs);
            }
        }

        internal static void RegisterFlightAssist(FlightAssist fa, AH94StabilityController ctrl)
        {
            if (fa != null && ctrl != null)
                RegisteredAssists[fa] = ctrl;
        }

        internal static void UnregisterFlightAssist(FlightAssist fa)
        {
            if (!ReferenceEquals(fa, null))
                RegisteredAssists.Remove(fa);
        }

        internal static void OnBeforeFlightAssistFixedUpdate(FlightAssist fa)
        {
            if (fa == null) return;
            AH94StabilityController ctrl;
            if (!RegisteredAssists.TryGetValue(fa, out ctrl) || ctrl == null)
                return;

            ctrl.PreFlightAssistFixedUpdate(ref StickRef(fa), InputBlendRef(fa));
        }

        internal static void OnAfterFlightAssistFixedUpdate(FlightAssist fa)
        {
            if (fa == null) return;
            AH94StabilityController ctrl;
            if (!RegisteredAssists.TryGetValue(fa, out ctrl) || ctrl == null)
                return;

            ctrl.PostFlightAssistFixedUpdate(ref StickRef(fa), InputBlendRef(fa));
        }

        internal static void Cleanup()
        {
            foreach (var c in Resources.FindObjectsOfTypeAll<AH94StabilityController>())
            {
                if (c != null)
                {
                    c.Shutdown();
                    UnityEngine.Object.Destroy(c);
                }
            }
            RegisteredAssists.Clear();
        }
    }

    internal sealed class AH94StabilityController : MonoBehaviour
    {
        private struct PidBackup
        {
            internal float Kp, Ki, Kd, IMin, IMax;

            internal static PidBackup Capture(PID p)
            {
                return new PidBackup { Kp = p.kp, Ki = p.ki, Kd = p.kd, IMin = p.iMin, IMax = p.iMax };
            }

            internal void Restore(PID p)
            {
                if (p == null) return;
                p.kp = Kp; p.ki = Ki; p.kd = Kd; p.iMin = IMin; p.iMax = IMax;
            }
        }

        private struct CenterStickBackup
        {
            internal VRJoystick Stick;
            internal Vector3 OrigLimits;
        }

        private struct SasKnobBackup
        {
            internal VRTwistKnob Knob;
            internal float OrigStartValue;
        }

        private bool initStarted;
        private bool initialized;
        private bool shutdown;
        private bool baselineCaptured;

        private Rigidbody rb;
        private FlightInfo flightInfo;
        private FlightAssist flightAssist;
        private VTOLAutoPilot vtolAp;
        private HelicopterRotor mainRotor;
        private HelicopterRotor tailRotor;

        // Baseline backups for 100% clean RAW mode & unload restoration
        private float origPitchAngVel, origYawAngVel, origRollAngVel;
        private PidBackup origPitchPid, origYawPid, origRollPid;
        private float origYawStabFactor, origYawStabDamper;
        private bool origUseSpeedInputCurve;
        private AnimationCurve origSpeedInputCurve;
        private AnimationCurve tunedSpeedInputCurve;
        private readonly List<CenterStickBackup> centerSticks = new List<CenterStickBackup>();
        private readonly List<SasKnobBackup> sasKnobs = new List<SasKnobBackup>();
        private bool appliedAutoTrim;

        // MFD controls (OPT -> L1: FMC mode, OPT -> R1: Center Stick throw)
        private readonly List<AH94PageButton> fmcButtons = new List<AH94PageButton>();
        private readonly List<AH94PageButton> ctrButtons = new List<AH94PageButton>();
        private readonly List<UnityEvent> optActivatedEvents = new List<UnityEvent>();

        // Live FMC state
        private AH94FmcMode mode = AH94FmcMode.Acah;
        private int centerThrowIdx;
        private AH94AcahHoldState holdState;
        private bool stickOverriddenThisTick;
        private Vector3 savedRawStick;

        public void InitializeForVehicle(GameObject ah94Root)
        {
            if (initStarted || shutdown) return;
            initStarted = true;
            StartCoroutine(SetupAfterFrame(ah94Root));
        }

        private IEnumerator SetupAfterFrame(GameObject ah94Root)
        {
            yield return null;
            if (shutdown || initialized || ah94Root == null) yield break;

            try
            {
                SetupController(ah94Root);
            }
            catch (Exception ex)
            {
                Main.LogError("Error initializing AH-94 stability controller: " + ex);
                Shutdown();
                Destroy(this);
            }
        }

        private void SetupController(GameObject ah94Root)
        {
            rb = ah94Root.GetComponent<Rigidbody>();
            flightInfo = ah94Root.GetComponent<FlightInfo>() ?? ah94Root.GetComponentInChildren<FlightInfo>(true);
            flightAssist = ah94Root.GetComponent<FlightAssist>();
            vtolAp = ah94Root.GetComponent<VTOLAutoPilot>();

            if (flightAssist == null)
            {
                Destroy(this);
                return;
            }

            // Locate MainRotor and TailRotor
            HelicopterRotor[] rotors = ah94Root.GetComponentsInChildren<HelicopterRotor>(true);
            for (int i = 0; i < rotors.Length; i++)
            {
                HelicopterRotor r = rotors[i];
                if (r == null) continue;
                string rn = r.gameObject.name;
                if (rn.IndexOf("MainRotor", StringComparison.OrdinalIgnoreCase) >= 0)
                    mainRotor = r;
                else if (rn.IndexOf("TailRotor", StringComparison.OrdinalIgnoreCase) >= 0)
                    tailRotor = r;
            }

            // Capture complete stock FlightAssist baseline
            origPitchAngVel = flightAssist.pitchAngVel;
            origYawAngVel = flightAssist.yawAngVel;
            origRollAngVel = flightAssist.rollAngVel;
            if (flightAssist.pitchPID != null) origPitchPid = PidBackup.Capture(flightAssist.pitchPID);
            if (flightAssist.yawPID != null) origYawPid = PidBackup.Capture(flightAssist.yawPID);
            if (flightAssist.rollPID != null) origRollPid = PidBackup.Capture(flightAssist.rollPID);
            origYawStabFactor = flightAssist.yawStabilityFactor;
            origYawStabDamper = flightAssist.yawStabilityDamper;
            origUseSpeedInputCurve = flightAssist.useSpeedInputCurve;
            origSpeedInputCurve = flightAssist.speedInputCurve;

            tunedSpeedInputCurve = new AnimationCurve(
                new Keyframe(0f, 1.00f),
                new Keyframe(30f, 1.00f),
                new Keyframe(80f, 0.72f));

            // Discover all center-stick VRJoysticks (ControlModes.Position == 1; rear + front cockpits)
            VRJoystick[] joysticks = ah94Root.GetComponentsInChildren<VRJoystick>(true);
            for (int i = 0; i < joysticks.Length; i++)
            {
                VRJoystick js = joysticks[i];
                if (js == null) continue;
                if (js.controlMode == VRJoystick.ControlModes.Position && js.pyrStickLimits.x > 0.5f)
                {
                    centerSticks.Add(new CenterStickBackup
                    {
                        Stick = js,
                        OrigLimits = js.pyrStickLimits
                    });
                }
            }

            baselineCaptured = true;

            mode = AH94StabilityPatch.SessionMode;
            centerThrowIdx = Mathf.Clamp(AH94StabilityPatch.SessionCenterThrowIdx, 0, AH94StabilityLogic.CenterStickThrowOptionsDeg.Length - 1);

            ApplyFlightAssistProfile();
            ApplyCenterStickThrow();

            // Capture SAS knob startValues & set cleanly to FULL (0.0 inputBlend) on spawn,
            // defeating VRTwistKnob.Start()'s 1-frame coroutine reset (which otherwise restores 0.5!)
            CaptureSasKnobs(ah94Root);
            if (mode != AH94FmcMode.Raw)
            {
                SetInitialSasFull();
                StartCoroutine(EnforceInitialSasAfterKnobStart());
            }

            InstallMfdButtons(ah94Root);
            AH94StabilityPatch.RegisterFlightAssist(flightAssist, this);
            initialized = true;

            Main.Log("AH-94 FMC initialized (mode=" + mode + ", centerStickThrow=" +
                     GetActiveCenterThrowDeg() + " deg, centerSticksFound=" + centerSticks.Count +
                     ", mainRotor=" + (mainRotor != null) + ", tailRotor=" + (tailRotor != null) + ").");
        }

        private void CaptureSasKnobs(GameObject ah94Root)
        {
            sasKnobs.Clear();
            VRTwistKnob[] knobs = ah94Root.GetComponentsInChildren<VRTwistKnob>(true);
            for (int i = 0; i < knobs.Length; i++)
            {
                VRTwistKnob k = knobs[i];
                if (k == null || k.gameObject == null) continue;
                if (k.gameObject.name.IndexOf("SASAdjust", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    sasKnobs.Add(new SasKnobBackup { Knob = k, OrigStartValue = k.startValue });
                }
            }
        }

        private void SetInitialSasFull()
        {
            if (vtolAp != null)
                vtolAp.SetNonAPInputBlend(0f);
            if (flightAssist != null)
                flightAssist.SetInputBlend(0f);

            for (int i = 0; i < sasKnobs.Count; i++)
            {
                VRTwistKnob k = sasKnobs[i].Knob;
                if (k == null) continue;
                k.startValue = 0f;
                k.SetKnobValue(0f); // 0.0 = FULL SAS on AH-94 SASAdjustRear / SASAdjustFront
            }
        }

        private IEnumerator EnforceInitialSasAfterKnobStart()
        {
            // VRTwistKnob.Start() yields one frame and then invokes SetKnobValue(startValue);
            // in MP, PassengerOnlyObjects can activate several frames after SetupForFlightMP.
            // Re-assert FULL SAS cleanly through initial spawn settle, then yield control to the pilot.
            for (int i = 0; i < 4; i++)
            {
                yield return null;
                if (shutdown || mode == AH94FmcMode.Raw) yield break;
                SetInitialSasFull();
            }
            yield return new WaitForSeconds(0.5f);
            if (!shutdown && mode != AH94FmcMode.Raw)
                SetInitialSasFull();
        }

        private float GetActiveCenterThrowDeg()
        {
            return AH94StabilityLogic.CenterStickThrowOptionsDeg[centerThrowIdx];
        }

        private void ApplyCenterStickThrow()
        {
            if (!baselineCaptured) return;
            Vector3 targetLimits = (mode == AH94FmcMode.Raw)
                ? Vector3.zero
                : AH94StabilityLogic.ComputeCenterStickLimits(GetActiveCenterThrowDeg());

            for (int i = 0; i < centerSticks.Count; i++)
            {
                VRJoystick js = centerSticks[i].Stick;
                if (js == null) continue;
                js.pyrStickLimits = (mode == AH94FmcMode.Raw) ? centerSticks[i].OrigLimits : targetLimits;
            }
        }

        private void ApplyFlightAssistProfile()
        {
            if (!baselineCaptured || flightAssist == null) return;

            if (mode == AH94FmcMode.Raw)
            {
                flightAssist.pitchAngVel = origPitchAngVel;
                flightAssist.yawAngVel = origYawAngVel;
                flightAssist.rollAngVel = origRollAngVel;
                origPitchPid.Restore(flightAssist.pitchPID);
                origYawPid.Restore(flightAssist.yawPID);
                origRollPid.Restore(flightAssist.rollPID);
                flightAssist.yawStabilityFactor = origYawStabFactor;
                flightAssist.yawStabilityDamper = origYawStabDamper;
                flightAssist.useSpeedInputCurve = origUseSpeedInputCurve;
                flightAssist.speedInputCurve = origSpeedInputCurve;
                holdState.Reset();
                return;
            }

            flightAssist.pitchAngVel = AH94StabilityLogic.TunedPitchAngVel;
            flightAssist.rollAngVel = AH94StabilityLogic.TunedRollAngVel;
            flightAssist.yawAngVel = AH94StabilityLogic.TunedYawAngVel;

            if (flightAssist.pitchPID != null)
            {
                flightAssist.pitchPID.kp = AH94StabilityLogic.PitchKp;
                flightAssist.pitchPID.ki = AH94StabilityLogic.PitchKi;
                flightAssist.pitchPID.kd = AH94StabilityLogic.PitchKd;
                flightAssist.pitchPID.iMin = -AH94StabilityLogic.PitchIMax;
                flightAssist.pitchPID.iMax = AH94StabilityLogic.PitchIMax;
            }

            if (flightAssist.rollPID != null)
            {
                flightAssist.rollPID.kp = AH94StabilityLogic.RollKp;
                flightAssist.rollPID.ki = AH94StabilityLogic.RollKi;
                flightAssist.rollPID.kd = AH94StabilityLogic.RollKd;
                flightAssist.rollPID.iMin = -AH94StabilityLogic.RollIMax;
                flightAssist.rollPID.iMax = AH94StabilityLogic.RollIMax;
            }

            if (flightAssist.yawPID != null)
            {
                flightAssist.yawPID.kp = AH94StabilityLogic.YawKp;
                flightAssist.yawPID.ki = AH94StabilityLogic.YawKi;
                flightAssist.yawPID.kd = AH94StabilityLogic.YawKd;
                flightAssist.yawPID.iMin = -AH94StabilityLogic.YawIMax;
                flightAssist.yawPID.iMax = AH94StabilityLogic.YawIMax;
            }

            flightAssist.yawStabilityFactor = AH94StabilityLogic.TunedYawStabilityFactor;
            flightAssist.yawStabilityDamper = AH94StabilityLogic.TunedYawStabilityDamper;
            flightAssist.useSpeedInputCurve = true;
            flightAssist.speedInputCurve = tunedSpeedInputCurve;
        }

        private bool IsAnyAutoPilotActive()
        {
            return vtolAp != null &&
                   (vtolAp.hoverMode || vtolAp.altitudeHold || vtolAp.headingHold || vtolAp.navMode || vtolAp.speedMode);
        }

        internal void PreFlightAssistFixedUpdate(ref Vector3 stick, float inputBlend)
        {
            stickOverriddenThisTick = false;
            if (!initialized || shutdown || mode == AH94FmcMode.Raw)
                return;

            // Never interfere with VTOL VR's Hover/Alt/Hdg/Nav/Speed autopilot
            bool apActive = IsAnyAutoPilotActive();
            if (apActive)
            {
                holdState.Reset();
                return;
            }

            // On the ground or if pilot dialed cockpit SAS knob all the way OFF: only shape manual stick softly
            bool isLanded = flightInfo != null && flightInfo.isLanded;
            float collective = mainRotor != null ? mainRotor.CurrentCollective() : 0f;

            savedRawStick = stick;
            stickOverriddenThisTick = true;

            if (AH94StabilityLogic.ShouldRunAcahHold(mode, isLanded, apActive, collective, inputBlend) && rb != null)
            {
                Transform tf = rb.transform;
                float noseDownDeg, leftBankDeg;
                AH94StabilityLogic.ExtractAttitudeDeg(tf.forward, tf.right, tf.up, out noseDownDeg, out leftBankDeg);

                Vector3 localAngVelDeg = tf.InverseTransformVector(rb.angularVelocity) * Mathf.Rad2Deg;
                Vector3 horizFwd = new Vector3(tf.forward.x, 0f, tf.forward.z);
                Vector3 horizVel = new Vector3(rb.velocity.x, 0f, rb.velocity.z);
                float airspeed = flightInfo != null ? flightInfo.airspeed : rb.velocity.magnitude;

                stick = holdState.EvaluateStick(
                    savedRawStick,
                    noseDownDeg,
                    leftBankDeg,
                    horizFwd,
                    horizVel,
                    localAngVelDeg,
                    airspeed,
                    Time.fixedDeltaTime);
            }
            else
            {
                holdState.Reset();
                stick = new Vector3(
                    AH94StabilityLogic.ShapeAxis(savedRawStick.x, AH94StabilityLogic.CyclicDeadzone, AH94StabilityLogic.CyclicExpo),
                    AH94StabilityLogic.ShapeAxis(savedRawStick.y, AH94StabilityLogic.YawDeadzone, AH94StabilityLogic.YawExpo),
                    AH94StabilityLogic.ShapeAxis(savedRawStick.z, AH94StabilityLogic.CyclicDeadzone, AH94StabilityLogic.CyclicExpo));
            }
        }

        internal void PostFlightAssistFixedUpdate(ref Vector3 stick, float inputBlend)
        {
            if (stickOverriddenThisTick)
            {
                stick = savedRawStick;
                stickOverriddenThisTick = false;
            }

            if (!initialized || shutdown || mode == AH94FmcMode.Raw || tailRotor == null || mainRotor == null)
                return;
            if (IsAnyAutoPilotActive() || inputBlend > 0.85f)
                return;

            float dt = Time.fixedDeltaTime;
            bool isLanded = flightInfo != null && flightInfo.isLanded;
            float collective = mainRotor.CurrentCollective();

            // On the deck at idle collective, smoothly unwind auto-trim back to neutral
            if (isLanded && collective <= 0.08f)
            {
                if (appliedAutoTrim)
                {
                    Vector3 mTrim = mainRotor.pyrTrim;
                    mTrim.x = Mathf.MoveTowards(mTrim.x, 0f, 1.5f * dt);
                    mTrim.z = Mathf.MoveTowards(mTrim.z, 0f, 1.5f * dt);
                    mainRotor.pyrTrim = mTrim;

                    Vector3 tTrim = tailRotor.pyrTrim;
                    tTrim.y = Mathf.MoveTowards(tTrim.y, 0f, 1.5f * dt);
                    tailRotor.pyrTrim = tTrim;

                    if (Mathf.Abs(mTrim.x) < 1e-3f && Mathf.Abs(mTrim.z) < 1e-3f && Mathf.Abs(tTrim.y) < 1e-3f)
                        appliedAutoTrim = false;
                }
                return;
            }

            if (collective <= 0.08f)
                return;

            float rpmFrac = 1f;
            if (mainRotor.inputShaft != null)
            {
                // Main rotor nominal RPM = 40000 * 0.0078 = 312 RPM
                rpmFrac = Mathf.Clamp01(mainRotor.inputShaft.outputRPM / 290f);
            }

            float airspeed = flightInfo != null ? flightInfo.airspeed : (rb != null ? rb.velocity.magnitude : 0f);

            // 1. Collective-to-tail counter-torque feedforward (-y = left pedal opposing +Y main-rotor torque)
            float yawFf = AH94StabilityLogic.ComputeCollectiveTorqueFeedforward(collective, rpmFrac, airspeed);
            if (Mathf.Abs(yawFf) > 1e-4f)
            {
                Vector3 tailPyr = tailRotor.CurrentPYR();
                tailPyr.y = Mathf.Clamp(tailPyr.y + yawFf, -1f, 1f);
                tailRotor.SetPitchYawRoll(tailPyr);
            }

            // 2. Collective-to-cyclic left-roll feedforward (+z = left cyclic opposing high tail-rotor pylon right-roll moment)
            float rollFf = AH94StabilityLogic.ComputeCollectiveRollFeedforward(collective, rpmFrac, airspeed);
            if (Mathf.Abs(rollFf) > 1e-4f)
            {
                Vector3 mainPyr = mainRotor.CurrentPYR();
                mainPyr.z = Mathf.Clamp(mainPyr.z + rollFf, -1f, 1f);
                mainRotor.SetPitchYawRoll(mainPyr);
            }

            // 3. Bumpless Automatic Rotor Trim (active in manual ACAH & SAS flight):
            //    Smoothly transfers sustained PID integral effort into MainRotor.pyrTrim & TailRotor.pyrTrim
            //    so the helicopter flies dead straight hands-off with zero constant left-roll / left-rudder holding.
            if (!isLanded && collective >= 0.12f && inputBlend <= 0.35f && flightAssist != null)
            {
                if (flightAssist.pitchPID != null && Mathf.Abs(savedRawStick.x) < AH94StabilityLogic.CyclicHoldThreshold)
                {
                    Vector3 mTrim = mainRotor.pyrTrim;
                    AH94StabilityLogic.StepBumplessAutoTrim(
                        ref mTrim.x,
                        ref AH94StabilityPatch.PidAccRef(flightAssist.pitchPID),
                        flightAssist.pitchPID.ki,
                        AH94StabilityLogic.AutoTrimPitchRollRate,
                        AH94StabilityLogic.AutoTrimPitchRollMax,
                        dt);
                    mainRotor.pyrTrim = mTrim;
                    appliedAutoTrim = true;
                }

                if (flightAssist.rollPID != null && Mathf.Abs(savedRawStick.z) < AH94StabilityLogic.CyclicHoldThreshold)
                {
                    Vector3 mTrim = mainRotor.pyrTrim;
                    AH94StabilityLogic.StepBumplessAutoTrim(
                        ref mTrim.z,
                        ref AH94StabilityPatch.PidAccRef(flightAssist.rollPID),
                        flightAssist.rollPID.ki,
                        AH94StabilityLogic.AutoTrimPitchRollRate,
                        AH94StabilityLogic.AutoTrimPitchRollMax,
                        dt);
                    mainRotor.pyrTrim = mTrim;
                    appliedAutoTrim = true;
                }

                if (flightAssist.yawPID != null && Mathf.Abs(savedRawStick.y) < AH94StabilityLogic.YawHoldThreshold)
                {
                    Vector3 tTrim = tailRotor.pyrTrim;
                    AH94StabilityLogic.StepBumplessAutoTrim(
                        ref tTrim.y,
                        ref AH94StabilityPatch.PidAccRef(flightAssist.yawPID),
                        flightAssist.yawPID.ki,
                        AH94StabilityLogic.AutoTrimYawRate,
                        AH94StabilityLogic.AutoTrimYawMax,
                        dt);
                    tailRotor.pyrTrim = tTrim;
                    appliedAutoTrim = true;
                }
            }
        }

        private void InstallMfdButtons(GameObject ah94Root)
        {
            MFDPage[] pages = ah94Root.GetComponentsInChildren<MFDPage>(true);
            for (int i = 0; i < pages.Length; i++)
            {
                MFDPage page = pages[i];
                if (page == null || !string.Equals(page.pageName, "options", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!AH94PageButton.IsOccupied(page, MFD.MFDButtons.L1))
                {
                    var fmcInfo = new MFDPage.MFDButtonInfo
                    {
                        button = MFD.MFDButtons.L1,
                        label = GetFmcLabel(),
                        toolTip = "Cycle AH-94 FMC Mode (ACAH Attitude Hold / SAS Rate / RAW Stock)",
                        OnPress = new UnityEvent(),
                        OnHold = new UnityEvent(),
                        OnRelease = new UnityEvent()
                    };
                    fmcInfo.OnPress.AddListener(CycleFmcMode);
                    fmcButtons.Add(new AH94PageButton(page, fmcInfo));
                }

                if (!AH94PageButton.IsOccupied(page, MFD.MFDButtons.R1))
                {
                    var ctrInfo = new MFDPage.MFDButtonInfo
                    {
                        button = MFD.MFDButtons.R1,
                        label = GetCenterThrowLabel(),
                        toolTip = "Cycle Center-Stick Cyclic Throw Angle (18 / 24 / 12 / 8 deg)",
                        OnPress = new UnityEvent(),
                        OnHold = new UnityEvent(),
                        OnRelease = new UnityEvent()
                    };
                    ctrInfo.OnPress.AddListener(CycleCenterStickThrow);
                    ctrButtons.Add(new AH94PageButton(page, ctrInfo));
                }

                if (page.OnActivatePage != null)
                {
                    page.OnActivatePage.AddListener(RefreshMfdButtons);
                    optActivatedEvents.Add(page.OnActivatePage);
                }
            }
        }

        private string GetFmcLabel()
        {
            switch (mode)
            {
                case AH94FmcMode.Acah: return "FMC:ACAH";
                case AH94FmcMode.Sas: return "FMC:SAS";
                default: return "FMC:RAW";
            }
        }

        private string GetCenterThrowLabel()
        {
            return mode == AH94FmcMode.Raw
                ? "CTR:8*"
                : "CTR:" + Mathf.RoundToInt(GetActiveCenterThrowDeg());
        }

        private void RefreshMfdButtons()
        {
            string fmcLbl = GetFmcLabel();
            for (int i = 0; i < fmcButtons.Count; i++)
            {
                fmcButtons[i].Button.label = fmcLbl;
                fmcButtons[i].Refresh();
            }

            string ctrLbl = GetCenterThrowLabel();
            for (int i = 0; i < ctrButtons.Count; i++)
            {
                ctrButtons[i].Button.label = ctrLbl;
                ctrButtons[i].Refresh();
            }
        }

        public void CycleFmcMode()
        {
            if (shutdown) return;
            mode = (AH94FmcMode)(((int)mode + 1) % 3);
            AH94StabilityPatch.SessionMode = mode;
            holdState.Reset();
            ApplyFlightAssistProfile();
            ApplyCenterStickThrow();
            RefreshMfdButtons();
            Main.Log("AH-94 FMC mode switched to " + mode + ".");
        }

        public void CycleCenterStickThrow()
        {
            if (shutdown) return;
            centerThrowIdx = (centerThrowIdx + 1) % AH94StabilityLogic.CenterStickThrowOptionsDeg.Length;
            AH94StabilityPatch.SessionCenterThrowIdx = centerThrowIdx;
            if (mode == AH94FmcMode.Raw)
            {
                mode = AH94FmcMode.Acah;
                AH94StabilityPatch.SessionMode = mode;
                ApplyFlightAssistProfile();
            }
            ApplyCenterStickThrow();
            RefreshMfdButtons();
            Main.Log("AH-94 Center-Stick throw set to +-" + Mathf.RoundToInt(GetActiveCenterThrowDeg()) + " deg.");
        }

        internal void Shutdown()
        {
            if (shutdown) return;
            shutdown = true;
            initialized = false;
            enabled = false;
            StopAllCoroutines();

            AH94StabilityPatch.UnregisterFlightAssist(flightAssist);

            if (baselineCaptured)
            {
                if (flightAssist != null)
                {
                    flightAssist.pitchAngVel = origPitchAngVel;
                    flightAssist.yawAngVel = origYawAngVel;
                    flightAssist.rollAngVel = origRollAngVel;
                    origPitchPid.Restore(flightAssist.pitchPID);
                    origYawPid.Restore(flightAssist.yawPID);
                    origRollPid.Restore(flightAssist.rollPID);
                    flightAssist.yawStabilityFactor = origYawStabFactor;
                    flightAssist.yawStabilityDamper = origYawStabDamper;
                    flightAssist.useSpeedInputCurve = origUseSpeedInputCurve;
                    flightAssist.speedInputCurve = origSpeedInputCurve;
                }

                for (int i = 0; i < centerSticks.Count; i++)
                {
                    if (centerSticks[i].Stick != null)
                        centerSticks[i].Stick.pyrStickLimits = centerSticks[i].OrigLimits;
                }

                for (int i = 0; i < sasKnobs.Count; i++)
                {
                    if (sasKnobs[i].Knob != null)
                        sasKnobs[i].Knob.startValue = sasKnobs[i].OrigStartValue;
                }

                if (appliedAutoTrim)
                {
                    if (mainRotor != null) mainRotor.pyrTrim = Vector3.zero;
                    if (tailRotor != null) tailRotor.pyrTrim = Vector3.zero;
                    appliedAutoTrim = false;
                }
            }

            for (int i = 0; i < optActivatedEvents.Count; i++)
            {
                try { optActivatedEvents[i]?.RemoveListener(RefreshMfdButtons); } catch { }
            }
            optActivatedEvents.Clear();

            for (int i = 0; i < fmcButtons.Count; i++)
            {
                try
                {
                    fmcButtons[i].Button.OnPress.RemoveListener(CycleFmcMode);
                    fmcButtons[i].Restore();
                }
                catch { }
            }
            fmcButtons.Clear();

            for (int i = 0; i < ctrButtons.Count; i++)
            {
                try
                {
                    ctrButtons[i].Button.OnPress.RemoveListener(CycleCenterStickThrow);
                    ctrButtons[i].Restore();
                }
                catch { }
            }
            ctrButtons.Clear();
            centerSticks.Clear();
            sasKnobs.Clear();
        }

        private void OnDestroy()
        {
            Shutdown();
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlight")]
    internal static class PlayerVehicleSetup_SetupForFlight_AH94Stability_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { AH94StabilityPatch.ApplyToSpawnedAH94(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing AH-94 stability in SetupForFlight: " + ex); }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlightMP")]
    internal static class PlayerVehicleSetup_SetupForFlightMP_AH94Stability_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { AH94StabilityPatch.ApplyToSpawnedAH94(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing AH-94 stability in SetupForFlightMP: " + ex); }
        }
    }

    [HarmonyPatch(typeof(FlightAssist), "FixedUpdate")]
    internal static class FlightAssist_FixedUpdate_AH94Stability_Patch
    {
        private static void Prefix(FlightAssist __instance)
        {
            AH94StabilityPatch.OnBeforeFlightAssistFixedUpdate(__instance);
        }

        private static void Postfix(FlightAssist __instance)
        {
            AH94StabilityPatch.OnAfterFlightAssistFixedUpdate(__instance);
        }
    }
}
