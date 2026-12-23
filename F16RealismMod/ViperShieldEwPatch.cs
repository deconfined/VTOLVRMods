using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace F16RealismMod
{
    internal enum ViperShieldMode
    {
        AutoDrfm = 0, // Automatic DRFM RGPO/decoy self-protection on locking/high-threat emitters
        AutoSam = 1,  // Automatic noise/DRFM priority against SAM/naval threats
        AutoAir = 2,  // Automatic noise/DRFM priority against enemy fighter radars
        Manual = 3,   // Pilot-assigned TSD/ARAD jamming only
        Standby = 4   // Passive DRWR only, all jammers inhibited
    }

    internal struct ViperThreat
    {
        internal ModuleRWR.RWRContact Contact;
        internal EMBands Band;
        internal bool IsLocked;
        internal float DistanceMeters;
        internal float Score;
        internal int EligibleSlots;
        internal int ActiveSlot;
        internal float HeldSeconds;
    }

    /// <summary>
    /// Pure-managed threat scoring and EM-band classification for AN/ALQ-254(V)1 Viper Shield.
    /// </summary>
    internal static class ViperShieldLogic
    {
        internal const float DrwrSensitivity = 1450f;
        internal const float DrwrPrecisionDeg = 0.12f;
        internal const float HtsBoostPrecisionDeg = 0.08f;

        internal const float MinAssignmentHoldSeconds = 2.5f;
        internal const float TargetSwitchScoreHysteresis = 25f;

        internal static EMBands ClassifyBand(float freqGhz, bool isAirTarget, bool isShip)
        {
            // Match VTOL VR Radar.GetEMBand(freq) thresholds exactly (< 3 GHz Low, < 8 GHz Mid, >= 8 GHz High)
            // so JamRoutine's internal DRFM SetEMBand(Radar.GetEMBand(contact.frequency)) never disagrees.
            if (freqGhz > 0.01f)
            {
                if (freqGhz < 3.0f) return EMBands.Low;
                if (freqGhz < 8.0f) return EMBands.Mid;
                return EMBands.High;
            }
            if (isAirTarget) return EMBands.High;
            if (isShip) return EMBands.Mid;
            return EMBands.Mid;
        }

        /// <summary>
        /// Decides whether an already-configured transmitter needs a StopJam/BeginJam restart.
        /// Critically, in DRFM mode RadarJammer.JamRoutine self-tracks the emitter's exact EM band from
        /// Radar.GetEMBand(contact.frequency), so restarting on band difference causes an infinite 0.35s loop.
        /// </summary>
        internal static bool NeedsTransmitterRestart(
            bool isTransmitting,
            bool sameActor,
            RadarJammer.TransmitModes currentMode,
            RadarJammer.TransmitModes desiredMode,
            EMBands currentBand,
            EMBands desiredBand,
            float secondsSinceAssigned)
        {
            if (!isTransmitting)
                return true;
            if (!sameActor)
                return true;

            if (currentMode != desiredMode)
            {
                // Escalate NOISE -> DRFM immediately when an emitter locks us;
                // hold DRFM -> NOISE briefly so flickering locks don't spam StopJam/BeginJam.
                if (desiredMode == RadarJammer.TransmitModes.DRFM)
                    return true;
                return secondsSinceAssigned >= MinAssignmentHoldSeconds;
            }

            if (desiredMode == RadarJammer.TransmitModes.DRFM)
                return false;

            return currentBand != desiredBand && secondsSinceAssigned >= MinAssignmentHoldSeconds;
        }

        internal static bool ShouldHoldCurrentTarget(
            bool currentStillActive,
            bool currentIsLocked,
            float currentScore,
            bool challengerIsLocked,
            float challengerScore,
            float secondsSinceAssigned)
        {
            if (!currentStillActive)
                return false;
            if (challengerIsLocked && !currentIsLocked)
                return false;
            if (secondsSinceAssigned < MinAssignmentHoldSeconds)
                return true;
            return challengerScore < currentScore + TargetSwitchScoreHysteresis;
        }

        internal static float ScoreThreat(
            ViperShieldMode mode,
            bool isLocked,
            bool isAir,
            bool isGroundOrShip,
            float signalStrength,
            float distanceMeters)
        {
            if (mode == ViperShieldMode.Standby || mode == ViperShieldMode.Manual)
                return -1f;

            float score = 0f;
            if (isLocked) score += 100f;
            score += Mathf.Clamp(signalStrength * 20f, 0f, 40f);
            score += Mathf.Clamp01(1f - distanceMeters / 90000f) * 35f;

            if (mode == ViperShieldMode.AutoSam)
            {
                if (isGroundOrShip) score += 60f;
                else if (isAir) score += 10f;
            }
            else if (mode == ViperShieldMode.AutoAir)
            {
                if (isAir) score += 60f;
                else if (isGroundOrShip) score += 15f;
            }
            else // AutoDrfm: balanced all-domain self-protect prioritizing active locks first
            {
                score += isLocked ? 50f : 15f;
            }

            return score;
        }

        internal static RadarJammer.TransmitModes SelectTransmitMode(ViperShieldMode mode, bool isLocked)
        {
            if (mode == ViperShieldMode.AutoDrfm)
                return RadarJammer.TransmitModes.DRFM;
            if (isLocked)
                return RadarJammer.TransmitModes.DRFM;
            return RadarJammer.TransmitModes.NOISE;
        }

        internal static string TransmissionTag(bool hasPod, bool internalActive, bool podActive)
        {
            if (podActive) return internalActive ? "BOTH" : "POD";
            return internalActive ? (hasPod ? "INT" : "XMIT") : "RDY";
        }

        internal static string FormatHudIndicator(string source, string primaryTargetSymbol, int activeTxCount)
        {
            if (activeTxCount == 0) return null;
            string label = "EW " + source;

            string sym = string.IsNullOrEmpty(primaryTargetSymbol) ? string.Empty : primaryTargetSymbol.Trim().ToUpperInvariant();
            if (sym.Length > 6)
                sym = sym.Substring(0, 6);

            if (sym.Length == 0) return label;
            return label + " " + sym + (activeTxCount > 1 ? "+" : "");
        }
    }

    /// <summary>
    /// Internal AN/ALQ-254(V)1 Viper Shield All-Digital EW Suite for F-16C/D Block 70/72:
    /// - Installs internal 360 deg Low/Mid/High-band DRFM RadarJammer into ElectronicWarfareController.onboardJammers
    ///   (freeing centerline HP 6 for fuel/weapons while remaining compatible with external ALQ-184 if equipped).
    /// - Clears disableRadarOnJam / disableLockOnJam so APG-83 AESA operates simultaneously without blanking.
    /// - Upgrades native ModuleRWR to Digital RWR precision (0.12 deg, 1450 sens; 0.08 deg with HTS).
    /// - Provides dedicated MFD "EW" page (MFDHome -> T3) for live mode, TX1/TX2, DRWR threat table,
    ///   and TSD-directed jamming.
    /// </summary>
    internal static class ViperShieldEwPatch
    {
        internal static void ApplyToSpawnedF16(PlayerVehicleSetup pvs)
        {
            if (pvs == null || pvs.gameObject == null || !F16VehicleUtil.IsF16GameObject(pvs.gameObject))
                return;

            var ctrl = pvs.gameObject.GetComponent<ViperShieldController>();
            if (ctrl == null)
                ctrl = pvs.gameObject.AddComponent<ViperShieldController>();
            ctrl.InitializeForVehicle(pvs.gameObject);
        }

        public static void Cleanup()
        {
            foreach (var c in Resources.FindObjectsOfTypeAll<ViperShieldController>())
            {
                if (c != null)
                {
                    c.Shutdown();
                    UnityEngine.Object.Destroy(c);
                }
            }
            ViperPodPanel.Cleanup();
        }
    }

    internal sealed partial class ViperShieldController : MonoBehaviour
    {
        private static readonly System.Reflection.MethodInfo ReIndexJammersMethod =
            AccessTools.Method(typeof(ElectronicWarfareController), "ReIndexJammers");
        private static readonly System.Reflection.MethodInfo AddListenersMethod =
            AccessTools.Method(typeof(ElectronicWarfareController), "AddListeners", new[] { typeof(RadarJammer.JTransmitter) });
        private static readonly System.Reflection.MethodInfo EnsureTransmitterSelectedMethod =
            AccessTools.Method(typeof(ElectronicWarfareController), "EnsureTransmitterSelected");

        private bool initStarted;
        private bool initialized;
        private bool shutdown;

        private Actor myActor;
        private Battery battery;
        private ElectronicWarfareController ewCon;
        private ModuleRWR rwr;
        private TacticalSituationController tsc;
        private WeaponManager wm;
        private JammerActor jammerActor;

        // Baseline backups
        private Radar origDisableRadarOnJam;
        private LockingRadar origDisableLockOnJam;
        private float origRwrSens;
        private float origRwrPrec;
        private bool savedEw;
        private bool savedRwr;

        // Internal Viper Shield jammer
        private GameObject jammerGo;
        private RadarJammer internalJammer;

        // State
        private ViperShieldMode shieldMode = ViperShieldMode.AutoDrfm;
        private bool masterXmitEnabled = true;
        private RadarJammer.TransmitModes tx0PreferredMode = RadarJammer.TransmitModes.DRFM;
        private RadarJammer.TransmitModes tx1PreferredMode = RadarJammer.TransmitModes.NOISE;
        private readonly List<ViperThreat> sortedThreats = new List<ViperThreat>();
        private readonly HashSet<Actor> seenEmitters = new HashSet<Actor>();
        private readonly ViperChannelPlan channelPlan = new ViperChannelPlan();
        private readonly RadarJammer.JTransmitter[] autoChannels = new RadarJammer.JTransmitter[ViperChannelPlan.ChannelCount];
        private readonly float[] txAssignedTime = new float[ViperChannelPlan.ChannelCount];
        private readonly Actor[] pilotTargets = new Actor[ViperChannelPlan.PairSize];
        private float nextEvalTime;
        private float nextUiRefreshTime;

        // Dedicated EW MFD page
        private F16RegisteredMfdPage registeredEwPage;
        private Text ewHeaderText;
        private Text ewStatusText;
        private Text ewTx0Text;
        private Text ewTx1Text;
        private Text ewThreatsText;
        private F16PageButton modeBtn, xmitBtn, tx0Btn, tx1Btn, jamSelBtn, stopAllBtn;

        // Cockpit forward-dash ECM XMIT lamp & collimated HUD annunciator
        private EmissiveTextureLight ecmXmitLight;
        private MeshRenderer ecmXmitRenderer;
        private MaterialPropertyBlock ecmMpb;
        private bool lampDrivenByViper;
        private GameObject hudEwRoot;
        private Text hudEwText;
        private string lastHudSource, lastHudSymbol;
        private int lastHudCount;

        internal ViperShieldMode Mode => shieldMode;
        internal bool MasterXmitEnabled => masterXmitEnabled;
        internal string TransmissionTag { get; private set; } = "RDY";

        public void InitializeForVehicle(GameObject f16Root)
        {
            if (initStarted || shutdown) return;
            initStarted = true;
            StartCoroutine(SetupAfterFrame(f16Root));
        }

        private IEnumerator SetupAfterFrame(GameObject f16Root)
        {
            yield return null;
            if (shutdown || initialized || f16Root == null) yield break;

            Transform localTf = F16VehicleUtil.FindActiveLocalTransform(f16Root);
            if (localTf == null)
            {
                Destroy(this);
                yield break;
            }

            try
            {
                SetupViperShield(f16Root, localTf);
            }
            catch (Exception ex)
            {
                Main.LogError("Error initializing AN/ALQ-254(V)1 Viper Shield EW: " + ex);
                Shutdown();
                Destroy(this);
            }
        }

        private void SetupViperShield(GameObject f16Root, Transform localTf)
        {
            myActor = f16Root.GetComponent<Actor>();
            battery = f16Root.GetComponentInChildren<Battery>(true);
            ewCon = f16Root.GetComponentInChildren<ElectronicWarfareController>(true);
            rwr = f16Root.GetComponentInChildren<ModuleRWR>(true);
            tsc = localTf.GetComponentInChildren<TacticalSituationController>(true);
            wm = f16Root.GetComponent<WeaponManager>();
            jammerActor = f16Root.GetComponentInChildren<JammerActor>(true);
            if (jammerActor == null && ewCon != null)
                jammerActor = ewCon.jActor;
            if (jammerActor == null)
                jammerActor = f16Root.AddComponent<JammerActor>();

            // 1. Enable simultaneous APG-83 radar + EW jamming (no radar blanking)
            if (ewCon != null)
            {
                origDisableRadarOnJam = ewCon.disableRadarOnJam;
                origDisableLockOnJam = ewCon.disableLockOnJam;
                ewCon.disableRadarOnJam = null;
                ewCon.disableLockOnJam = null;
                savedEw = true;
            }

            // 2. Upgrade native ModuleRWR to Digital RWR (DRWR) sensitivity & geolocation precision
            if (rwr != null)
            {
                origRwrSens = rwr.receiverSensitivity;
                origRwrPrec = rwr.rwrPrecision;
                savedRwr = true;
                ApplyDrwrSpecs();
            }

            // 3. Create internal AN/ALQ-254(V)1 360 deg Low/Mid/High-band DRFM RadarJammer
            if (ewCon != null && jammerActor != null)
            {
                jammerGo = new GameObject("F16_ViperShield_InternalJammer");
                jammerGo.SetActive(false);
                jammerGo.transform.SetParent(f16Root.transform, false);
                jammerGo.transform.localPosition = Vector3.zero;
                jammerGo.transform.localRotation = Quaternion.identity;

                internalJammer = jammerGo.AddComponent<RadarJammer>();
                internalJammer.battery = battery;
                internalJammer.jActor = jammerActor;
                internalJammer.rwr = rwr;
                internalJammer.tsc = tsc;
                internalJammer.fovRef = f16Root.transform;
                internalJammer.fov = 360f;
                internalJammer.lowBandCapable = true;
                internalJammer.midBandCapable = true;
                internalJammer.highBandCapable = true;
                internalJammer.transmitterCount = ViperChannelPlan.PairSize;
                internalJammer.maxDrfmDecoys = 2;
                internalJammer.maxPowerOutput = 900f;
                internalJammer.directionalPower = 11000f;
                internalJammer.signalLeakFactor = 0.015f;
                internalJammer.jammingBatteryDrainFactor = 0.14f;
                internalJammer.hpIdx = -1;

                jammerGo.SetActive(true);
                internalJammer.Initialize();
                if (rwr != null) internalJammer.SetRWR(rwr);

                if (ewCon.onboardJammers == null)
                    ewCon.onboardJammers = new List<RadarJammer>();
                if (!ewCon.onboardJammers.Contains(internalJammer))
                    ewCon.onboardJammers.Add(internalJammer);

                // ElectronicWarfareController.Start() may already have run on frame 0 before SetupAfterFrame;
                // register into allJammers and wire transmitter listeners so EW telemetry/events stay live.
                if (ewCon.allJammers != null && !ewCon.allJammers.Contains(internalJammer))
                {
                    ewCon.allJammers.Add(internalJammer);
                    if (internalJammer.transmitters != null)
                    {
                        for (int i = 0; i < internalJammer.transmitters.Length; i++)
                        {
                            if (internalJammer.transmitters[i] != null)
                                try { AddListenersMethod?.Invoke(ewCon, new object[] { internalJammer.transmitters[i] }); } catch { }
                        }
                    }
                }
                try { ReIndexJammersMethod?.Invoke(ewCon, null); } catch { }
                try { EnsureTransmitterSelectedMethod?.Invoke(ewCon, null); } catch { }
            }

            // 4. Build dedicated "EW" MFD page on MFDHome -> T3
            BuildEwMfdPage(localTf);
            BindPodPanel(localTf);

            // 5. Wire physical left-dash ECM XMIT lamp & collimated HUD annunciator
            BindCockpitEcmLamp(localTf);
            BuildHudEwIndicator(localTf);

            initialized = true;
            nextEvalTime = Time.time + 0.5f;
            Main.Log("AN/ALQ-254(V)1 Viper Shield internal EW initialized (all-band 360 deg DRFM, simultaneous APG-83, DRWR precision=" +
                     ViperShieldLogic.DrwrPrecisionDeg.ToString("0.00") + " deg).");
        }

        private void ApplyDrwrSpecs()
        {
            if (rwr == null) return;
            bool hasHts = HasHtsEquipped();
            rwr.receiverSensitivity = Mathf.Max(rwr.receiverSensitivity, ViperShieldLogic.DrwrSensitivity);
            float targetPrec = hasHts ? ViperShieldLogic.HtsBoostPrecisionDeg : ViperShieldLogic.DrwrPrecisionDeg;
            if (rwr.rwrPrecision > targetPrec)
                rwr.rwrPrecision = targetPrec;
        }

        private bool HasHtsEquipped()
        {
            if (wm == null) return false;
            HPEquippable eq = wm.GetEquip(5);
            return eq != null && F16VehicleUtil.StripClone(eq.gameObject.name).Equals("ViperHTS", StringComparison.OrdinalIgnoreCase);
        }

        private Actor AssignedActor(RadarJammer.JTransmitter tx)
        {
            if (tx == null || !tx.isTransmitting) return null;
            if (tx.aradTarget != null) return tx.aradTarget;
            if (tx.tsdTarget != null) return tx.tsdTarget.actor;
            return tx.targetMode == RadarJammer.JTransmitter.TargetModes.TGP && wm != null && wm.opticalTargeter != null
                ? wm.opticalTargeter.lockedActor : null;
        }

        // Reuse an existing assignment first. A new pilot command takes a free
        // channel or an automatic one before replacing a previous pilot command.
        private int PilotChannel(Actor actor)
        {
            int idle = -1, automatic = -1, occupied = -1;
            int count = Math.Min(pilotTargets.Length, internalJammer.transmitters.Length);
            for (int i = 0; i < count; i++)
            {
                var tx = internalJammer.transmitters[i];
                if (tx == null) continue;
                var target = AssignedActor(tx);
                if (target == actor) return i;
                if (!tx.isTransmitting && idle < 0) idle = i;
                if (pilotTargets[i] == null || pilotTargets[i] != target) automatic = i;
                occupied = i;
            }
            return idle >= 0 ? idle : automatic >= 0 ? automatic : occupied;
        }

        internal bool JamTscTarget(TacticalSituationController.TSActorTargetInfo info)
        {
            if (!initialized || shutdown || internalJammer == null || internalJammer.transmitters == null || info == null || info.actor == null)
                return false;

            if (podControl.Mode == ViperPodMode.Manual && pod != null && pod.transmitters != null)
                foreach (var external in pod.transmitters)
                    if (AssignedActor(external) == info.actor) return true;

            int txIdx = PilotChannel(info.actor);
            if (txIdx < 0) return false;

            // A deliberate single-track JAM must not silently rearm the automatic pod.
            if (!masterXmitEnabled || shieldMode == ViperShieldMode.Standby)
            {
                masterXmitEnabled = true;
                shieldMode = ViperShieldMode.Manual;
                RefreshEwButtons();
            }

            var tx = internalJammer.transmitters[txIdx];
            if (tx.isTransmitting) internalJammer.StopJam(txIdx);
            pilotTargets[txIdx] = null;

            Actor.Roles role = info.actor.finalCombatRole != Actor.Roles.None ? info.actor.finalCombatRole : info.actor.role;
            EMBands band = ViperShieldLogic.ClassifyBand(info.radarFrequency, role == Actor.Roles.Air, role == Actor.Roles.Ship);
            RadarJammer.TransmitModes desiredMode = txIdx == 0 ? tx0PreferredMode : tx1PreferredMode;

            // Prefer ARAD target mode when the emitter is active on RWR (supports both DRFM & NOISE even
            // without own-ship radar track); fall back to TSD target mode otherwise (NOISE if !info.radar).
            var contact = FindActiveContact(info.actor);
            if (podControl.Mode == ViperPodMode.Auto && pod != null && pod.transmitters != null)
                foreach (var external in pod.transmitters)
                    if (external != null && external.isTransmitting && external.aradTarget == info.actor)
                        pod.StopJam(external.index);
            tx.SetEMBand(band);
            tx.power = 1.0f;
            if (contact != null)
            {
                tx.mode = desiredMode;
                tx.SetARADTarget(info.actor, ContactSymbol(contact), false);
            }
            else
            {
                tx.mode = (desiredMode == RadarJammer.TransmitModes.DRFM && !info.radar)
                    ? RadarJammer.TransmitModes.NOISE
                    : desiredMode;
                tx.SetTSDTarget(info, false);
            }

            tx.UpdateTargetData(info.estimatedPosition, info.estimatedVelocity);
            bool started = internalJammer.BeginJam(txIdx);
            if (started) pilotTargets[txIdx] = info.actor;
            nextEvalTime = Time.time;
            RefreshEwPageDisplay();
            return started;
        }

        private static string ContactSymbol(ModuleRWR.RWRContact c) =>
            !string.IsNullOrEmpty(c.radarSymbol) ? c.radarSymbol : c.radarActor != null ? c.radarActor.actorName : "UNK";

        private ModuleRWR.RWRContact FindActiveContact(Actor target)
        {
            if (rwr == null || rwr.contacts == null || target == null) return null;
            for (int i = 0; i < rwr.contacts.Length; i++)
            {
                ModuleRWR.RWRContact c = rwr.contacts[i];
                if (c != null && c.active && c.radarActor == target)
                    return c;
            }
            return null;
        }

        private void StopManagedJamming()
        {
            Array.Clear(pilotTargets, 0, pilotTargets.Length);
            if (podControl.Mode == ViperPodMode.Auto) StopPod(false);
            if (internalJammer == null || internalJammer.transmitters == null) return;
            foreach (var tx in internalJammer.transmitters)
                if (tx != null && tx.isTransmitting) internalJammer.StopJam(tx.index);
        }

        private void StopAllJamming()
        {
            masterXmitEnabled = false;
            StopManagedJamming();
            InhibitPod();
            RefreshEwButtons();
            RefreshEwPageDisplay();
        }

        public void CycleMode()
        {
            shieldMode = (ViperShieldMode)(((int)shieldMode + 1) % 5);
            if (shieldMode == ViperShieldMode.Standby)
                StopManagedJamming();
            else if (shieldMode == ViperShieldMode.Manual && podControl.Mode == ViperPodMode.Auto)
                StopPod(false);
            nextEvalTime = Time.time;
            RefreshEwButtons();
            RefreshEwPageDisplay();
        }

        public void ToggleMasterXmit()
        {
            masterXmitEnabled = !masterXmitEnabled;
            if (!masterXmitEnabled)
                StopManagedJamming();
            nextEvalTime = Time.time;
            RefreshEwButtons();
            RefreshEwPageDisplay();
        }

        public void ToggleTx0Mode()
        {
            tx0PreferredMode = tx0PreferredMode == RadarJammer.TransmitModes.DRFM
                ? RadarJammer.TransmitModes.NOISE
                : RadarJammer.TransmitModes.DRFM;
            if (internalJammer != null && internalJammer.transmitters != null && internalJammer.transmitters.Length > 0 &&
                internalJammer.transmitters[0] != null)
            {
                internalJammer.transmitters[0].mode = tx0PreferredMode;
            }
            RefreshEwButtons();
            RefreshEwPageDisplay();
        }

        public void ToggleTx1Mode()
        {
            tx1PreferredMode = tx1PreferredMode == RadarJammer.TransmitModes.DRFM
                ? RadarJammer.TransmitModes.NOISE
                : RadarJammer.TransmitModes.DRFM;
            if (internalJammer != null && internalJammer.transmitters != null && internalJammer.transmitters.Length > 1 &&
                internalJammer.transmitters[1] != null)
            {
                internalJammer.transmitters[1].mode = tx1PreferredMode;
            }
            RefreshEwButtons();
            RefreshEwPageDisplay();
        }

        public void JamSelectedTsdThreat()
        {
            if (tsc == null) return;
            var info = tsc.GetCurrentSelectionActorInfo();
            if (info != null) JamTscTarget(info);
        }

        private void Update()
        {
            if (!initialized || shutdown || myActor == null || !myActor.alive)
                return;

            // Keep DRWR specs enforced if HTS equip changes
            if (Time.time >= nextEvalTime)
            {
                nextEvalTime = Time.time + 0.35f;
                ApplyDrwrSpecs();
                SyncPodEquipment();
                EvaluateAutoSelfProtect();
            }

            if (Time.time >= nextUiRefreshTime)
            {
                nextUiRefreshTime = Time.time + 0.20f;
                if (registeredEwPage != null && registeredEwPage.Page.isOpen) RefreshEwPageDisplay();
                RefreshPodPage();
            }
        }

        private void LateUpdate()
        {
            if (!initialized || shutdown || myActor == null || !myActor.alive)
                return;

            UpdateCockpitLampAndHud();
        }

        private void BindCockpitEcmLamp(Transform localTf)
        {
            if (localTf == null) return;
            Transform lampTf = localTf.Find("DashCanvas/LeftFwdDash/ECMLight/ecmXMITLight");
            if (lampTf == null)
            {
                foreach (Transform t in localTf.GetComponentsInChildren<Transform>(true))
                {
                    if (t != null && string.Equals(t.name, "ecmXMITLight", StringComparison.OrdinalIgnoreCase))
                    {
                        lampTf = t;
                        break;
                    }
                }
            }
            if (lampTf == null) return;

            ecmXmitLight = lampTf.GetComponent<EmissiveTextureLight>() ?? lampTf.GetComponentInChildren<EmissiveTextureLight>(true);
            ecmXmitRenderer = lampTf.GetComponent<MeshRenderer>();
            if (ecmXmitLight == null && ecmXmitRenderer != null)
                ecmMpb = new MaterialPropertyBlock();
        }

        private void BuildHudEwIndicator(Transform localTf)
        {
            if (localTf == null) return;
            try
            {
                Transform collHud = localTf.Find("HUDCanvas/GlassMask/GlassMask (1)/HudParent/CollimatedHud");
                if (collHud == null)
                {
                    HUDVelVector hvv = localTf.GetComponentInChildren<HUDVelVector>(true);
                    if (hvv != null) collHud = hvv.transform.parent;
                }
                if (collHud == null) return;

                Material hudMat = null;
                Color hudColor = new Color(0.15f, 1f, 0.25f, 0.95f);
                Transform velVec = collHud.Find("VelocityVector");
                if (velVec != null)
                {
                    Image vvImg = velVec.GetComponent<Image>();
                    if (vvImg != null)
                    {
                        hudMat = vvImg.material;
                        hudColor = vvImg.color;
                    }
                }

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

                hudEwRoot = new GameObject("ViperShieldHudIndicator");
                hudEwRoot.layer = collHud.gameObject.layer;
                RectTransform rt = hudEwRoot.AddComponent<RectTransform>();
                rt.SetParent(collHud, false);
                // Upper-left HUD data column right-aligned directly below WeaponInfo/AmmoCount (-331, +181)
                // and cleanly above F16_HudTargetDataBlock (-331, +119) and AirSpeed/Box top (+98).
                rt.anchoredPosition = new Vector2(-331f, 148f);
                rt.localPosition = new Vector3(-331f, 148f, 0f);
                rt.localRotation = Quaternion.identity;
                rt.localScale = Vector3.one;
                rt.sizeDelta = new Vector2(144f, 30f);

                hudEwText = hudEwRoot.AddComponent<Text>();
                hudEwText.font = hudFont;
                hudEwText.material = hudMat;
                hudEwText.color = hudColor;
                hudEwText.fontSize = 24;
                hudEwText.alignment = TextAnchor.MiddleRight;
                hudEwText.horizontalOverflow = HorizontalWrapMode.Overflow;
                hudEwText.verticalOverflow = VerticalWrapMode.Overflow;
                hudEwText.raycastTarget = false;
                hudEwText.text = string.Empty;
                hudEwRoot.SetActive(false);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error building Viper Shield HUD indicator: " + ex.Message);
            }
        }

        private static int ActiveTransmitters(RadarJammer jammer, ref string primarySym)
        {
            if (jammer == null || jammer.transmitters == null) return 0;
            int count = 0;
            foreach (var tx in jammer.transmitters)
            {
                if (tx == null || !tx.isTransmitting) continue;
                count++;
                if (primarySym != null) continue;
                if (!string.IsNullOrEmpty(tx.aradTargetSymbol)) primarySym = tx.aradTargetSymbol;
                else if (tx.aradTarget != null) primarySym = tx.aradTarget.actorName;
                else if (tx.tsdTarget != null && tx.tsdTarget.actor != null) primarySym = tx.tsdTarget.actor.actorName;
            }
            return count;
        }

        private void UpdateCockpitLampAndHud()
        {
            string primarySym = null;
            int onboard = ActiveTransmitters(internalJammer, ref primarySym);
            int external = ActiveTransmitters(pod, ref primarySym);
            int activeCount = onboard + external;
            TransmissionTag = ViperShieldLogic.TransmissionTag(pod != null, onboard > 0, external > 0);

            // The dash lamp is shared with the native pod; the HUD identifies the source.
            if (activeCount > 0)
            {
                if (ecmXmitLight != null)
                {
                    ecmXmitLight.TurnOn();
                }
                else if (ecmXmitRenderer != null && ecmMpb != null)
                {
                    Color glow = new Color(0.20f, 1.0f, 0.35f, 1f) * 2.2f;
                    ecmMpb.SetColor("_EmissionColor", glow);
                    ecmMpb.SetColor("_Color", new Color(0.25f, 1.0f, 0.40f, 1f));
                    ecmXmitRenderer.SetPropertyBlock(ecmMpb);
                }
                lampDrivenByViper = true;
            }
            else if (lampDrivenByViper)
            {
                if (ecmXmitLight != null) ecmXmitLight.TurnOff();
                else if (ecmXmitRenderer != null) ecmXmitRenderer.SetPropertyBlock(null);
                lampDrivenByViper = false;
            }

            // 2. Collimated HUD EW XMIT cue
            if (hudEwRoot != null && hudEwText != null &&
                (lastHudSource != TransmissionTag || lastHudSymbol != primarySym || lastHudCount != activeCount))
            {
                lastHudSource = TransmissionTag;
                lastHudSymbol = primarySym;
                lastHudCount = activeCount;
                if (activeCount > 0)
                    hudEwText.text = ViperShieldLogic.FormatHudIndicator(TransmissionTag, primarySym, activeCount);
                hudEwRoot.SetActive(activeCount > 0);
            }
        }

        private void EvaluateAutoSelfProtect()
        {
            sortedThreats.Clear();
            seenEmitters.Clear();
            if (!masterXmitEnabled || shieldMode == ViperShieldMode.Standby || rwr == null)
            {
                StopManagedJamming();
                return;
            }
            if (shieldMode == ViperShieldMode.Manual) return;

            bool coordinated = PodCoordinated;
            if (podControl.Mode == ViperPodMode.Auto && !coordinated) StopPod(false);
            Array.Clear(autoChannels, 0, autoChannels.Length);
            int available = CollectChannels(internalJammer, 0);
            if (coordinated)
                available |= CollectChannels(pod, ViperChannelPlan.PairSize);
            else if (podControl.Mode == ViperPodMode.Manual && pod != null && pod.transmitters != null)
            {
                // The pod's own program and pilot-directed channels are read-only.
                foreach (var tx in pod.transmitters)
                {
                    var actor = AssignedActor(tx);
                    if (actor != null) seenEmitters.Add(actor);
                }
            }

            float now = Time.time;
            ModuleRWR.RWRContact[] contacts = rwr.contacts;
            Vector3 myPos = myActor.position;

            if (contacts != null)
            {
                for (int i = 0; i < contacts.Length; i++)
                {
                    ModuleRWR.RWRContact c = contacts[i];
                    if (c == null || !c.active || c.radarActor == null || !c.radarActor.alive)
                        continue;

                    Actor a = c.radarActor;
                    if (a.team == myActor.team) continue;

                    Actor.Roles role = a.finalCombatRole != Actor.Roles.None ? a.finalCombatRole : a.role;
                    bool isAir = role == Actor.Roles.Air;
                    bool isShip = role == Actor.Roles.Ship;
                    bool isSurface = role == Actor.Roles.Ground || role == Actor.Roles.GroundArmor || isShip;
                    float dist = Vector3.Distance(myPos, a.position);
                    float score = ViperShieldLogic.ScoreThreat(shieldMode, c.locked, isAir, isSurface, c.signalStrength, dist);
                    if (score < 0f) continue;

                    // In AutoDrfm, engage locking emitters or close high-signal threats (<45 km) so we don't spam distant search radars
                    if (shieldMode == ViperShieldMode.AutoDrfm && !c.locked && dist > 45000f)
                        continue;

                    if (!seenEmitters.Add(a)) continue;
                    var band = ViperShieldLogic.ClassifyBand(c.frequency, isAir, isShip);
                    int eligible = 0;
                    if ((available & ViperChannelPlan.Onboard) != 0 && CanCover(internalJammer, band, c))
                        eligible |= ViperChannelPlan.Onboard;
                    if ((available & ViperChannelPlan.External) != 0 && CanCover(pod, band, c))
                        eligible |= ViperChannelPlan.External;

                    int active = -1;
                    for (int slot = 0; slot < autoChannels.Length; slot++)
                    {
                        var tx = autoChannels[slot];
                        if (tx != null && tx.isTransmitting && tx.aradTarget == a)
                        {
                            active = slot;
                            break;
                        }
                    }
                    sortedThreats.Add(new ViperThreat
                    {
                        Contact = c,
                        Band = band,
                        IsLocked = c.locked,
                        DistanceMeters = dist,
                        Score = score,
                        EligibleSlots = eligible,
                        ActiveSlot = active,
                        HeldSeconds = active < 0 ? 0f : now - txAssignedTime[active]
                    });
                }
            }

            sortedThreats.Sort((a, b) => b.Score.CompareTo(a.Score));

            ApplyAutoPlan(channelPlan.Schedule(sortedThreats, available), now);
        }

        private static bool CanCover(RadarJammer jammer, EMBands band, ModuleRWR.RWRContact contact)
        {
            return jammer.CanJamBand(band) && (jammer.fov >= 360f || jammer.IsTargetInFOV(contact.estimatedPosition));
        }

        private int CollectChannels(RadarJammer jammer, int offset)
        {
            if (jammer == null || !jammer.jammerReady || jammer.isRemote || jammer.transmitters == null) return 0;
            int available = 0;
            int count = Math.Min(ViperChannelPlan.PairSize, jammer.transmitters.Length);
            for (int i = 0; i < count; i++)
            {
                var tx = jammer.transmitters[i];
                if (tx == null) continue;
                if (offset == 0 && pilotTargets[i] != null)
                {
                    if (AssignedActor(tx) == pilotTargets[i] && tx.hasTarget)
                    {
                        seenEmitters.Add(pilotTargets[i]);
                        continue;
                    }
                    pilotTargets[i] = null;
                }
                autoChannels[offset + i] = tx;
                available |= 1 << (offset + i);
            }
            return available;
        }

        private void ApplyAutoPlan(int[] targets, float now)
        {
            // Stop displaced assignments across BOTH banks before starting any
            // replacements. Never briefly double-transmit during a handoff.
            for (int slot = 0; slot < autoChannels.Length; slot++)
            {
                var tx = autoChannels[slot];
                if (tx == null || !tx.isTransmitting) continue;
                if (targets[slot] >= 0)
                {
                    var threat = sortedThreats[targets[slot]];
                    var mode = ViperShieldLogic.SelectTransmitMode(shieldMode, threat.IsLocked);
                    if (!ViperShieldLogic.NeedsTransmitterRestart(true, tx.aradTarget == threat.Contact.radarActor,
                        tx.mode, mode, tx.emBand, threat.Band, now - txAssignedTime[slot])) continue;
                }
                tx.rj.StopJam(tx.index);
            }

            for (int slot = 0; slot < autoChannels.Length; slot++)
            {
                if (targets[slot] < 0) continue;
                var tx = autoChannels[slot];
                if (tx.isTransmitting) continue;
                var threat = sortedThreats[targets[slot]];
                var contact = threat.Contact;
                tx.SetEMBand(threat.Band);
                tx.mode = ViperShieldLogic.SelectTransmitMode(shieldMode, threat.IsLocked);
                if (slot < ViperChannelPlan.PairSize) tx.power = 1f;
                tx.SetARADTarget(contact.radarActor, ContactSymbol(contact), false);
                tx.UpdateTargetData(contact.estimatedPosition, contact.detectedVelocity);
                if (tx.rj.BeginJam(tx.index)) txAssignedTime[slot] = now;
            }
        }

        private static MFDPage CreateEwPage(MFDManager mgr, string objectName, string pageName)
        {
            GameObject pageGo = new GameObject(objectName, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            pageGo.layer = mgr.gameObject.layer;
            pageGo.transform.SetParent(mgr.transform, false);
            pageGo.SetActive(false);

            RectTransform pageRt = pageGo.GetComponent<RectTransform>();
            pageRt.anchorMin = new Vector2(0.5f, 0.5f);
            pageRt.anchorMax = new Vector2(0.5f, 0.5f);
            pageRt.pivot = new Vector2(0.5f, 0.5f);
            pageRt.anchoredPosition = Vector2.zero;
            pageRt.localPosition = Vector3.zero;
            pageRt.localRotation = Quaternion.identity;
            pageRt.localScale = Vector3.one;
            pageRt.sizeDelta = new Vector2(100f, 100f);

            Image bg = pageGo.GetComponent<Image>();
            bg.color = Color.black;
            bg.raycastTarget = false;

            return F16VehicleUtil.CreateRuntimeMfdPage(pageGo, pageName, false);
        }

        private void BuildEwMfdPage(Transform localTf)
        {
            MFDManager mgr = F16VehicleUtil.FindPrimaryMfdManager(localTf);
            if (mgr == null) return;

            Font font = F16VehicleUtil.FindCockpitFont(localTf);
            MFDPage ewPage = CreateEwPage(mgr, "F16_ViperShield_EWPage", "ewShield");
            var pageRt = ewPage.GetComponent<RectTransform>();

            ewHeaderText = CreateEwLabel(pageRt, "Header", new Vector2(0f, 40f), new Vector2(64f, 7f), font, 3.4f, TextAnchor.MiddleCenter, new Color(0.25f, 1.0f, 0.45f, 1f));
            ewHeaderText.text = "AN/ALQ-254 VIPER SHIELD";

            ewStatusText = CreateEwLabel(pageRt, "Status", new Vector2(0f, 30f), new Vector2(64f, 7f), font, 3.1f, TextAnchor.MiddleCenter, new Color(0.85f, 0.98f, 0.85f, 1f));
            ewTx0Text = CreateEwLabel(pageRt, "Tx0", new Vector2(0f, 18f), new Vector2(64f, 9f), font, 3.0f, TextAnchor.MiddleLeft, new Color(0.30f, 0.95f, 1.0f, 1f));
            ewTx1Text = CreateEwLabel(pageRt, "Tx1", new Vector2(0f, 6f), new Vector2(64f, 9f), font, 3.0f, TextAnchor.MiddleLeft, new Color(0.30f, 0.95f, 1.0f, 1f));
            ewThreatsText = CreateEwLabel(pageRt, "Threats", new Vector2(0f, -18f), new Vector2(64f, 32f), font, 2.9f, TextAnchor.UpperLeft, new Color(1.0f, 0.78f, 0.25f, 1f));

            modeBtn = MakeEwBtn(ewPage, MFD.MFDButtons.L1, GetModeShortLabel(), "Cycle Viper Shield Mode", CycleMode);
            xmitBtn = MakeEwBtn(ewPage, MFD.MFDButtons.L2, masterXmitEnabled ? "XMIT*" : "XMIT-", "Master Jammer Consent ON/OFF", ToggleMasterXmit);
            tx0Btn = MakeEwBtn(ewPage, MFD.MFDButtons.L3, "T1:" + tx0PreferredMode, "Toggle TX1 DRFM/NOISE", ToggleTx0Mode);
            tx1Btn = MakeEwBtn(ewPage, MFD.MFDButtons.L4, "T2:" + tx1PreferredMode, "Toggle TX2 DRFM/NOISE", ToggleTx1Mode);
            jamSelBtn = MakeEwBtn(ewPage, MFD.MFDButtons.R1, "JAM TSD", "Jam Selected TSD Track", JamSelectedTsdThreat);
            stopAllBtn = MakeEwBtn(ewPage, MFD.MFDButtons.R2, "STOP", "Stop All Jamming", StopAllJamming);

            ewPage.OnActivatePage.AddListener(RefreshEwPageDisplay);
            registeredEwPage = new F16RegisteredMfdPage(mgr, ewPage, MFD.MFDButtons.T3, "EW", "AN/ALQ-254(V)1 Viper Shield EW", "JAMMER");
            BuildPodPage(mgr, font);
            RefreshEwPageDisplay();
        }

        private static F16PageButton MakeEwBtn(MFDPage page, MFD.MFDButtons slot, string label, string tip, UnityAction action)
        {
            var info = new MFDPage.MFDButtonInfo
            {
                button = slot,
                label = label,
                toolTip = tip,
                OnPress = new UnityEvent(),
                OnHold = new UnityEvent(),
                OnRelease = new UnityEvent()
            };
            info.OnPress.AddListener(action);
            return new F16PageButton(page, info);
        }

        private static Text CreateEwLabel(RectTransform parent, string name, Vector2 pos, Vector2 size, Font font, float heightUnits, TextAnchor align, Color color)
        {
            const int rasterFontSize = 28;
            float scale = Mathf.Clamp(heightUnits / rasterFontSize, 0.08f, 0.5f);

            GameObject go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            go.layer = parent.gameObject.layer;
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.localPosition = new Vector3(pos.x, pos.y, 0f);
            rt.localRotation = Quaternion.identity;
            rt.localScale = new Vector3(scale, scale, 1f);
            rt.sizeDelta = new Vector2(size.x / scale, size.y / scale);

            Text t = go.GetComponent<Text>();
            t.font = font;
            t.fontSize = rasterFontSize;
            t.alignment = align;
            t.color = color;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            t.raycastTarget = false;
            return t;
        }

        private string GetModeShortLabel()
        {
            switch (shieldMode)
            {
                case ViperShieldMode.AutoDrfm: return "DRFM";
                case ViperShieldMode.AutoSam: return "A-SAM";
                case ViperShieldMode.AutoAir: return "A-AIR";
                case ViperShieldMode.Manual: return "MAN";
                default: return "STBY";
            }
        }

        private void RefreshEwButtons()
        {
            if (modeBtn != null) { modeBtn.Button.label = GetModeShortLabel(); modeBtn.Refresh(); }
            if (xmitBtn != null) { xmitBtn.Button.label = masterXmitEnabled ? "XMIT*" : "XMIT-"; xmitBtn.Refresh(); }
            if (tx0Btn != null) { tx0Btn.Button.label = tx0PreferredMode == RadarJammer.TransmitModes.DRFM ? "T1:DF" : "T1:NS"; tx0Btn.Refresh(); }
            if (tx1Btn != null) { tx1Btn.Button.label = tx1PreferredMode == RadarJammer.TransmitModes.DRFM ? "T2:DF" : "T2:NS"; tx1Btn.Refresh(); }
        }

        private void RefreshEwPageDisplay()
        {
            if (ewStatusText == null) return;
            string htsNote = HasHtsEquipped() ? " HTS+" : string.Empty;
            ewStatusText.text = GetModeShortLabel() + "  XMIT:" + (masterXmitEnabled ? "ARM" : "INH") +
                                (pod != null ? "  EW:" + TransmissionTag : "  APG83:SYNC") + htsNote;

            ewTx0Text.text = FormatTransmitterLine(internalJammer, 0);
            ewTx1Text.text = FormatTransmitterLine(internalJammer, 1);

            if (ewThreatsText != null)
            {
                var sb = new System.Text.StringBuilder();
                if (pod != null)
                {
                    sb.Append("POD ").Append(podControl.Label).Append("  ").Append(PodStatusLabel()).Append('\n');
                    sb.Append(FormatTransmitterLine(pod, 0)).Append('\n');
                    sb.Append(FormatTransmitterLine(pod, 1)).Append('\n');
                }
                sb.Append("DRWR THREATS:").Append(sortedThreats.Count == 0 ? " CLEAR" : "");
                int max = Mathf.Min(sortedThreats.Count, 4);
                for (int i = 0; i < max; i++)
                {
                    var th = sortedThreats[i];
                    sb.Append('\n').Append(i + 1).Append(". ").Append(ContactSymbol(th.Contact))
                      .Append(" [").Append(th.Band.ToString().ToUpperInvariant()).Append("] ")
                      .Append(Mathf.RoundToInt(th.DistanceMeters / 1000f)).Append("km")
                      .Append(th.IsLocked ? " *LOCK*" : " TRK");
                }
                ewThreatsText.text = sb.ToString();
            }
        }

        private static string FormatTransmitterLine(RadarJammer jammer, int idx)
        {
            if (jammer == null || jammer.transmitters == null || idx >= jammer.transmitters.Length)
                return "TX" + (idx + 1) + ": OFFLINE";

            RadarJammer.JTransmitter tx = jammer.transmitters[idx];
            if (tx == null) return "TX" + (idx + 1) + ": OFFLINE";

            string state = tx.isTransmitting ? "XMIT" : "RDY ";
            string tgt = tx.aradTarget != null
                ? (string.IsNullOrEmpty(tx.aradTargetSymbol) ? tx.aradTarget.actorName : tx.aradTargetSymbol)
                : (tx.tsdTarget != null && tx.tsdTarget.actor != null ? tx.tsdTarget.actor.actorName : "---");
            if (tx.targetMode == RadarJammer.JTransmitter.TargetModes.GPS || tx.targetMode == RadarJammer.JTransmitter.TargetModes.TGP)
                tgt = tx.targetMode.ToString();
            if (string.IsNullOrEmpty(tgt)) tgt = "---";
            if (tgt.Length > 8) tgt = tgt.Substring(0, 8);
            string band = jammer.CanJamBand(tx.emBand) ? tx.emBand.ToString().ToUpperInvariant() : "-";
            return "TX" + (idx + 1) + " [" + state + "] " + tx.mode + " " + band + " > " + tgt;
        }

        internal void Shutdown()
        {
            if (shutdown) return;
            shutdown = true;
            initialized = false;
            enabled = false;
            StopAllCoroutines();

            StopManagedJamming();
            string symbol = null;
            bool externalActive = podControl.NativeProgram && ActiveTransmitters(pod, ref symbol) > 0;
            ReleasePod();

            if (ewCon != null)
            {
                if (internalJammer != null)
                {
                    if (ewCon.onboardJammers != null) ewCon.onboardJammers.Remove(internalJammer);
                    if (ewCon.allJammers != null) ewCon.allJammers.Remove(internalJammer);
                    try { ReIndexJammersMethod?.Invoke(ewCon, null); } catch { }
                }
                if (savedEw)
                {
                    ewCon.disableRadarOnJam = origDisableRadarOnJam;
                    ewCon.disableLockOnJam = origDisableLockOnJam;
                }
            }

            if (savedRwr && rwr != null)
            {
                rwr.receiverSensitivity = origRwrSens;
                rwr.rwrPrecision = origRwrPrec;
            }

            modeBtn?.Restore();
            xmitBtn?.Restore();
            tx0Btn?.Restore();
            tx1Btn?.Restore();
            jamSelBtn?.Restore();
            stopAllBtn?.Restore();
            registeredEwPage?.Restore();
            registeredEwPage = null;

            if (lampDrivenByViper && !externalActive)
            {
                if (ecmXmitLight != null) ecmXmitLight.TurnOff();
                else if (ecmXmitRenderer != null) ecmXmitRenderer.SetPropertyBlock(null);
            }
            lampDrivenByViper = false;

            if (hudEwRoot != null) Destroy(hudEwRoot);
            hudEwRoot = null;
            hudEwText = null;

            if (jammerGo != null) Destroy(jammerGo);
            jammerGo = null;
            internalJammer = null;
        }

        private void OnDestroy()
        {
            Shutdown();
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlight")]
    internal static class PlayerVehicleSetup_SetupForFlight_ViperShield_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { ViperShieldEwPatch.ApplyToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing Viper Shield EW: " + ex); }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlightMP")]
    internal static class PlayerVehicleSetup_SetupForFlightMP_ViperShield_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { ViperShieldEwPatch.ApplyToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing MP Viper Shield EW: " + ex); }
        }
    }
}
