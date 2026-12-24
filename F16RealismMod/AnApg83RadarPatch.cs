using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TacticalDisplay;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace F16RealismMod
{
    /// <summary>
    /// Re-entrancy-safe bypass state for temporarily clearing MFDRadarUI.canToggleAG during
    /// AIR-mode ToggleHeadBoresight() / ToggleBoresightMode() without HarmonyX out/ref __state.
    /// </summary>
    internal struct AirBoresightBypassState
    {
        private object activeTarget;
        private int depth;

        internal bool IsActiveFor(object target)
        {
            return depth > 0 && ReferenceEquals(target, activeTarget);
        }

        internal void Begin(object target, bool canEnter, ref bool canToggleAG)
        {
            if (ReferenceEquals(target, null)) return;
            if (depth > 0 && ReferenceEquals(target, activeTarget))
            {
                depth++;
                return;
            }
            if (!canEnter || !canToggleAG) return;
            activeTarget = target;
            depth = 1;
            canToggleAG = false;
        }

        internal void End(object target, ref bool canToggleAG)
        {
            if (depth <= 0 || !ReferenceEquals(target, activeTarget)) return;
            depth--;
            if (depth == 0)
            {
                canToggleAG = true;
                activeTarget = null;
            }
        }

        internal void RecoverStale(object target, bool isRegistered, ref bool canToggleAG)
        {
            if (ReferenceEquals(target, null)) return;
            if (depth > 0 && ReferenceEquals(target, activeTarget))
            {
                depth = 0;
                activeTarget = null;
                canToggleAG = true;
            }
            else if (!canToggleAG && isRegistered)
            {
                canToggleAG = true;
            }
        }

        internal void Reset()
        {
            activeTarget = null;
            depth = 0;
        }
    }

    /// <summary>
    /// Pure-managed AN/APG-83 SABR AESA sweep, LPI power/sensitivity scheduling, and boresight math.
    /// </summary>
    internal static class F16Apg83Logic
    {
        internal const float NormalTxPower = 175000f;
        internal const float NormalRxSensitivity = 780f;
        internal const float LpiTxPower = 22000f;
        internal const float LpiRxSensitivity = 3200f;
        internal const float DetectionRangeMeters = 105000f;
        internal const float LockMaxRangeMeters = 85000f;
        internal const float AesaScanSpeedDegSec = 260f;
        internal const float AesaChaffThreshold = 32f;

        internal const float NormalSarGroundRangeMeters = 75000f;
        internal const float NormalSarShipRangeMeters = 110000f;
        internal const float LpiSarGroundRangeMeters = 48000f;
        internal const float LpiSarShipRangeMeters = 70000f;

        internal static void GetAesaPowerProfile(bool lpiEnabled, out float txPower, out float rxSensitivity)
        {
            if (lpiEnabled)
            {
                txPower = LpiTxPower;
                rxSensitivity = LpiRxSensitivity;
            }
            else
            {
                txPower = NormalTxPower;
                rxSensitivity = NormalRxSensitivity;
            }
        }

        internal static float GetSarSurfaceRangeMeters(bool lpiEnabled, bool isShip)
        {
            if (lpiEnabled)
                return isShip ? LpiSarShipRangeMeters : LpiSarGroundRangeMeters;
            return isShip ? NormalSarShipRangeMeters : NormalSarGroundRangeMeters;
        }

        /// <summary>
        /// Validates whether a radar lock / TWS target is eligible for Air-to-Air radar missiles
        /// (AIM-120D / AIM-120C / AIM-7). Rejects all GND (SAR/GMTI) mode locks and all surface
        /// roles (Ground, GroundArmor, Ship), while preserving AIR-mode airborne targets and DRFM decoys.
        /// </summary>
        internal static bool IsAirToAirRadarTargetValid(
            bool isRadarAgMode,
            Actor.Roles targetRole,
            bool hasTargetActor,
            bool isFalseTarget)
        {
            if (isRadarAgMode)
                return false;
            if (isFalseTarget)
                return true;
            if (!hasTargetActor)
                return false;
            return targetRole == Actor.Roles.Air || targetRole == Actor.Roles.Missile;
        }

        /// <summary>
        /// Converts a PPI radar cursor position (in RadarRefTf local space, +Y forward / +X right)
        /// into ground range (meters) and azimuth bearing (degrees, +right / -left).
        /// </summary>
        internal static bool ProjectPpiCursorToBearingRange(
            Vector2 cursorLocal,
            float uiHeight,
            float viewRangeMeters,
            float uiAngleDeg,
            float trueFovDeg,
            out float rangeMeters,
            out float azimuthDeg)
        {
            rangeMeters = 0f;
            azimuthDeg = 0f;
            if (uiHeight <= 1e-3f || viewRangeMeters <= 0f)
                return false;

            float radius = cursorLocal.magnitude;
            if (radius < 1e-3f || cursorLocal.y < 0f)
                return false;

            float normR = Mathf.Clamp01(radius / uiHeight);
            rangeMeters = normR * viewRangeMeters;

            float rawAz = Mathf.Atan2(cursorLocal.x, cursorLocal.y) * Mathf.Rad2Deg;
            float angleScale = (uiAngleDeg > 1e-3f && trueFovDeg > 1e-3f) ? (trueFovDeg / uiAngleDeg) : 1f;
            azimuthDeg = rawAz * angleScale;
            return rangeMeters >= 100f;
        }

        internal static void ComputeAirRadarSweep(
            bool isLocked,
            bool boresightMode,
            float boresightFov,
            float[] fovs,
            int fovIdx,
            float origSweepFov,
            float aesaScanSpeed,
            ref float rotationRange,
            ref float sweepFov,
            ref float rotationSpeed)
        {
            if (!isLocked && boresightMode)
            {
                rotationRange = boresightFov;
                sweepFov = boresightFov;
                rotationSpeed = 2f * boresightFov;
            }
            else
            {
                if (fovs != null && fovIdx >= 0 && fovIdx < fovs.Length)
                    rotationRange = fovs[fovIdx];
                if (origSweepFov > 0f)
                    sweepFov = origSweepFov;
                if (aesaScanSpeed > 0f)
                    rotationSpeed = aesaScanSpeed;
            }
        }
    }

    /// <summary>
    /// AN/APG-83 SABR AESA radar upgrade for F-16C/D Block 70/72:
    /// - Upgrades donor mech-scan radar to AESA range/sensitivity/scan agility, freqHop ECCM, and LPI mode (RADAR T3).
    /// - Installs native AIR/GND GPU SAR mode (RADAR L1 AIR/GND, B3 GPS-S, Spotlight SAR zoom, 120 deg PPI alignment,
    ///   preserved AIR BORE/HEAD modes).
    /// - Interleaves simultaneous A/A radar + background SAR/GMTI/Sea-Search surface sweeps into TacticalSituationController.
    /// </summary>
    internal static class AnApg83RadarPatch
    {
        private static readonly FieldInfo AgModeField =
            AccessTools.Field(typeof(MFDRadarUI), "agMode");
        private static readonly AccessTools.FieldRef<MFDRadarUI, float> OrigSweepFovRef =
            AccessTools.FieldRefAccess<MFDRadarUI, float>("origSweepFov");
        private static readonly AccessTools.FieldRef<MFDRadarUI, float> OrigScanRateRef =
            AccessTools.FieldRefAccess<MFDRadarUI, float>("origScanRate");
        private static readonly FieldInfo RadarRangeSqrField =
            AccessTools.Field(typeof(Radar), "rangeSqr");
        private static readonly FieldInfo LockingRadarRangeSqrField =
            AccessTools.Field(typeof(LockingRadar), "rangeSqr");
        private static readonly AccessTools.FieldRef<RadarScopeSwitcher, MFDRadarUI> SwitcherRadarUiRef =
            AccessTools.FieldRefAccess<RadarScopeSwitcher, MFDRadarUI>("radarUI");
        private static readonly AccessTools.FieldRef<HPEquipRadarML, HPEquipRadarML.TargetModes> CurrentTargetModeRef =
            AccessTools.FieldRefAccess<HPEquipRadarML, HPEquipRadarML.TargetModes>("<currentTargetMode>k__BackingField");

        private static readonly Dictionary<MFDRadarUI, RadarHojIntent> RegisteredRadarUIs =
            new Dictionary<MFDRadarUI, RadarHojIntent>();
        private static readonly Dictionary<LockingRadar, MFDRadarUI> RegisteredLockingRadars =
            new Dictionary<LockingRadar, MFDRadarUI>();
        private static AirBoresightBypassState boresightBypass;

        internal static void ApplyToSpawnedF16(PlayerVehicleSetup pvs)
        {
            if (pvs == null || pvs.gameObject == null || !F16VehicleUtil.IsF16GameObject(pvs.gameObject))
                return;

            var ctrl = pvs.gameObject.GetComponent<F16Apg83Controller>();
            if (ctrl == null)
                ctrl = pvs.gameObject.AddComponent<F16Apg83Controller>();
            ctrl.InitializeForVehicle(pvs.gameObject);
        }

        internal static void RegisterRadarUI(MFDRadarUI ui)
        {
            if (ui == null) return;
            if (!RegisteredRadarUIs.ContainsKey(ui))
                RegisteredRadarUIs.Add(ui, new RadarHojIntent(ui));
            if (ui.lockingRadar != null)
                RegisteredLockingRadars[ui.lockingRadar] = ui;
        }

        internal static void UnregisterRadarUI(MFDRadarUI ui)
        {
            if (ReferenceEquals(ui, null)) return;
            if (RegisteredRadarUIs.TryGetValue(ui, out var intent)) intent.Detach();
            RegisteredRadarUIs.Remove(ui);
            if (RegisteredLockingRadars.Count > 0)
            {
                LockingRadar toRemove = null;
                foreach (var kv in RegisteredLockingRadars)
                {
                    if (ReferenceEquals(kv.Value, ui))
                    {
                        toRemove = kv.Key;
                        break;
                    }
                }
                if (!ReferenceEquals(toRemove, null))
                    RegisteredLockingRadars.Remove(toRemove);
            }
        }

        internal static bool IsRegisteredRadarUI(MFDRadarUI ui)
        {
            return GetHojIntent(ui) != null;
        }

        internal static RadarHojIntent GetHojIntent(MFDRadarUI ui)
        {
            return ui != null && RegisteredRadarUIs.TryGetValue(ui, out var intent) ? intent : null;
        }

        internal static bool IsRegisteredLockingRadar(LockingRadar lr)
        {
            return lr != null && RegisteredLockingRadars.ContainsKey(lr);
        }

        internal static float GetOrigScanRate(MFDRadarUI ui)
        {
            return ui != null ? OrigScanRateRef(ui) : 0f;
        }

        internal static void SetOrigScanRate(MFDRadarUI ui, float rate)
        {
            if (ui != null && rate > 0f) OrigScanRateRef(ui) = rate;
        }

        internal static void SyncRadarRangeSqr(Radar r, float range)
        {
            if (r != null && RadarRangeSqrField != null)
                RadarRangeSqrField.SetValue(r, range * range);
        }

        internal static void SyncLockingRadarRangeSqr(LockingRadar lr, float maxRange)
        {
            if (lr != null && LockingRadarRangeSqrField != null)
                LockingRadarRangeSqrField.SetValue(lr, maxRange * maxRange);
        }

        private static Actor.Roles GetCombatRole(Actor a)
        {
            if (a == null) return Actor.Roles.None;
            return a.finalCombatRole != Actor.Roles.None ? a.finalCombatRole : a.role;
        }

        private static bool IsHardLockValidForAirToAir(LockingRadar lr)
        {
            if (lr == null) return false;
            MFDRadarUI ui;
            if (!RegisteredLockingRadars.TryGetValue(lr, out ui)) return true;
            if (!lr.IsLocked() || lr.currentLock == null) return false;
            Actor a = lr.currentLock.actor;
            return F16Apg83Logic.IsAirToAirRadarTargetValid(
                IsAgMode(ui), GetCombatRole(a), a != null, lr.currentLock.falseId > 0);
        }

        private static bool IsTwsLockValidForAirToAir(LockingRadar lr)
        {
            if (lr == null) return false;
            MFDRadarUI ui;
            if (!RegisteredLockingRadars.TryGetValue(lr, out ui)) return true;
            if (lr.radar == null) return false;
            Radar.DetectedUnit du;
            if (!lr.radar.GetDesignatedTWSInfo(out du)) return false;
            return F16Apg83Logic.IsAirToAirRadarTargetValid(
                IsAgMode(ui), GetCombatRole(du.actor), du.actor != null, du.falseId > 0);
        }

        internal static void SanitizeAirToAirRadarTarget(HPEquipRadarML equip, bool firing = false)
        {
            if (equip == null) return;
            WeaponManager wm = equip.weaponManager;
            if (wm == null || wm.lockingRadar == null ||
                !RegisteredLockingRadars.TryGetValue(wm.lockingRadar, out var ui)) return;
            if (firing && GetHojIntent(ui)?.RefreshForLaunch(equip) == true) return;

            HPEquipRadarML.TargetModes mode = equip.currentTargetMode;
            bool invalidRadarLock =
                (mode == HPEquipRadarML.TargetModes.RadarLock && !IsHardLockValidForAirToAir(wm.lockingRadar)) ||
                (mode == HPEquipRadarML.TargetModes.RadarPDT && !IsTwsLockValidForAirToAir(wm.lockingRadar));
            if (!invalidRadarLock) return;

            // Fall back cleanly to a valid airborne TSD datalink target if one is selected (e.g. AIM-120D L16/IRST).
            Missile next = (equip.ml != null && equip.ml.missileCount > 0) ? equip.ml.GetNextMissile() : null;
            if (next != null && next.aamSearchRadar != null && next.canCommandGuidance && wm.tsc != null)
            {
                Actor tscActor = wm.tsc.GetCurrentSelectionActor();
                if (tscActor != null && (tscActor.role == Actor.Roles.Air || tscActor.role == Actor.Roles.Missile))
                {
                    TacticalSituationController.TSActorTargetInfo info = wm.tsc.GetCurrentSelectionActorInfo();
                    if (info != null)
                    {
                        CurrentTargetModeRef(equip) = HPEquipRadarML.TargetModes.TSD;
                        if (equip.dlz != null && wm.vesselRB != null)
                        {
                            equip.dlz.UpdateLaunchParams(
                                wm.vesselRB.position,
                                wm.vesselRB.velocity,
                                info.point,
                                info.velocity,
                                343f);
                        }
                        return;
                    }
                }
            }

            CurrentTargetModeRef(equip) = HPEquipRadarML.TargetModes.None;
            if (equip.dlz != null)
                equip.dlz.SetNoTarget();
        }

        internal static bool CanFireAirToAirRadarMissile(LockingRadar lr, Actor explicitTargetActor)
        {
            if (lr == null) return true;
            MFDRadarUI ui;
            if (!RegisteredLockingRadars.TryGetValue(lr, out ui)) return true;

            // Explicit datalink / TSD actor: allow airborne targets even if radar is currently in GND mode.
            if (explicitTargetActor != null)
            {
                return F16Apg83Logic.IsAirToAirRadarTargetValid(
                    false, GetCombatRole(explicitTargetActor), true, false);
            }

            // Ownship radar lock / TWS / HOJ path: never fire on GND mode or surface locks.
            if (IsAgMode(ui))
                return false;

            if (lr.IsLocked() && lr.currentLock != null)
            {
                Actor a = lr.currentLock.actor;
                return F16Apg83Logic.IsAirToAirRadarTargetValid(
                    false, GetCombatRole(a), a != null, lr.currentLock.falseId > 0);
            }

            Radar.DetectedUnit du;
            if (lr.radar != null && lr.radar.GetDesignatedTWSInfo(out du))
            {
                return F16Apg83Logic.IsAirToAirRadarTargetValid(
                    false, GetCombatRole(du.actor), du.actor != null, du.falseId > 0);
            }

            return true;
        }

        internal static bool IsAgMode(MFDRadarUI ui)
        {
            if (ui == null || AgModeField == null) return false;
            return (bool)AgModeField.GetValue(ui);
        }

        internal static void BeginAirBoresightBypass(MFDRadarUI ui)
        {
            if (ui == null) return;
            bool canEnter = IsRegisteredRadarUI(ui) && !IsAgMode(ui);
            boresightBypass.Begin(ui, canEnter, ref ui.canToggleAG);
        }

        internal static void EndAirBoresightBypass(MFDRadarUI ui)
        {
            if (ui == null)
            {
                if (boresightBypass.IsActiveFor(ui)) boresightBypass.Reset();
                return;
            }
            boresightBypass.End(ui, ref ui.canToggleAG);
        }

        internal static void RecoverStaleBoresightBypass(MFDRadarUI ui)
        {
            if (ui == null) return;
            boresightBypass.RecoverStale(ui, IsRegisteredRadarUI(ui), ref ui.canToggleAG);
        }

        internal static void UpdateAirBoresight(MFDRadarUI ui)
        {
            if (ui == null || !IsRegisteredRadarUI(ui) || IsAgMode(ui))
                return;
            if (ui.grDispatcher == null || ui.playerRadar == null || ui.lockingRadar == null)
                return;

            bool locked = ui.lockingRadar.IsLocked();
            // Pass 0 for aesaScanSpeed when not in boresight so vanilla MFDRadarUI.Update()'s
            // origScanRate / (softCount + 1) TWS scan-rate divider is preserved cleanly.
            F16Apg83Logic.ComputeAirRadarSweep(
                locked,
                ui.boresightMode,
                ui.boresightFOV,
                ui.fovs,
                ui.fovIdx,
                OrigSweepFovRef(ui),
                0f,
                ref ui.playerRadar.rotationRange,
                ref ui.playerRadar.sweepFov,
                ref ui.playerRadar.rotationSpeed);

            if (!locked && ui.boresightMode)
            {
                AdvancedRadarController ctrlr = ui.radarCtrlr;
                if (ctrlr != null && ctrlr.headTransform != null &&
                    ctrlr.elevationTransform != null && ui.hudBoresightObj != null)
                {
                    Vector3 parentUp = ctrlr.elevationTransform.parent != null
                        ? ctrlr.elevationTransform.parent.up
                        : ctrlr.elevationTransform.up;
                    Vector3 aimFwd = ctrlr.elevationTransform.forward;
                    Vector3 up = ctrlr.boresightHead ? ctrlr.headTransform.up : parentUp;
                    Transform hudTf = ui.hudBoresightObj.transform;
                    hudTf.position = ctrlr.headTransform.position + aimFwd * 1000f;
                    hudTf.rotation = Quaternion.LookRotation(aimFwd, up);
                }
            }
        }

        internal static bool ShouldBlockBScopeSwitch(RadarScopeSwitcher switcher)
        {
            if (switcher == null) return false;
            MFDRadarUI ui = SwitcherRadarUiRef(switcher);
            return IsRegisteredRadarUI(ui) && IsAgMode(ui);
        }

        internal static bool ShouldDisplayOnRadarMfd(MFDRadarUI ui, Radar.DetectedUnit d)
        {
            if (QuicksaveManager.isQuickload) return true;
            if (!IsRegisteredRadarUI(ui) || !IsAgMode(ui)) return true;

            Actor.Roles role = Actor.Roles.None;
            if (d.detIdentity != null && d.detIdentity.targetRole != Actor.Roles.None)
                role = d.detIdentity.targetRole;
            else if (d.actor != null)
                role = d.actor.finalCombatRole != Actor.Roles.None ? d.actor.finalCombatRole : d.actor.role;

            if (d.actor != null && d.actor.role == Actor.Roles.Missile)
                return false;

            return role == Actor.Roles.Ground ||
                   role == Actor.Roles.GroundArmor ||
                   role == Actor.Roles.Ship;
        }

        public static void Cleanup()
        {
            foreach (var c in Resources.FindObjectsOfTypeAll<F16Apg83Controller>())
            {
                if (c != null)
                {
                    c.CleanupResources();
                    UnityEngine.Object.Destroy(c);
                }
            }
            foreach (var intent in RegisteredRadarUIs.Values) intent.Detach();
            RegisteredRadarUIs.Clear();
            RegisteredLockingRadars.Clear();
            boresightBypass.Reset();
        }
    }

    internal sealed class F16Apg83Controller : MonoBehaviour
    {
        private static readonly FieldInfo EnemyGroundPoolField = AccessTools.Field(typeof(MFDRadarUI), "enemyGroundPool");
        private static readonly FieldInfo FriendlyGroundPoolField = AccessTools.Field(typeof(MFDRadarUI), "friendlyGroundPool");
        private static readonly FieldInfo AgModeField = AccessTools.Field(typeof(MFDRadarUI), "agMode");
        private static readonly FieldInfo CursorLockField = AccessTools.Field(typeof(MFDRadarUI), "cursorLock");
        private static readonly FieldInfo GrDoUpdatesField = AccessTools.Field(typeof(GroundRadarDispatcher), "doUpdates");
        private static readonly MethodInfo GrInitializeMethod = AccessTools.Method(typeof(GroundRadarDispatcher), "Initialize");
        private static readonly MethodInfo SetupDisplayMethod = AccessTools.Method(typeof(MFDRadarUI), "SetupDisplay");
        private static readonly MethodInfo ClearAllMethod = AccessTools.Method(typeof(MFDRadarUI), "ClearAll");
        private static readonly MethodInfo UpdateAGToggleRadarMethod = AccessTools.Method(typeof(MFDRadarUI), "UpdateAGToggleRadar");
        private static readonly MethodInfo SetToPlanViewMethod = AccessTools.Method(typeof(RadarScopeSwitcher), "SetToPlanView");
        private static readonly MethodInfo SetToBScopeMethod = AccessTools.Method(typeof(RadarScopeSwitcher), "SetToBScope");

        private static FieldInfo cachedContactActiveField;
        private static FieldInfo cachedContactActorField;

        private const float SpotlightLockedViewSize = 7.0f;
        private const float SpotlightLockedCamFovFactor = 125f * SpotlightLockedViewSize;
        private const float BackgroundSarIntervalSec = 1.1f;

        private bool setupStarted;
        private bool initialized;
        private bool shutdown;
        private bool capturedBaseline;
        private bool modeInstalled;
        private bool groundLayout;

        private Actor myActor;
        private Radar radar;
        private LockingRadar lockingRadar;
        private MFDRadarUI radarUI;
        private MFDPage radarPage;
        private TargetingMFDPage tgpPage;
        private RadarScopeSwitcher scopeSwitcher;
        private TacticalSituationController tsc;

        // Baseline restoration values
        private float origRadarTx, origRadarRx, origDetRange, origRotSpeed, origRotRange, origUiScanRate;
        private bool origFreqHop, origDetectAir, origDetectMsl, origDetectGnd, origDetectShips;
        private float origLockTx, origLockRx, origLockMaxRange, origChaffThresh;
        private bool origCanToggleAg, origAgMode;
        private bool origDoMultiTrack, origAllowShootOnTws;
        private float origAirUiAngle, origLockedCamFovFactor;
        private LockingRadar[] origHaltScanOnLocked;
        private RawImage origImage;
        private bool origImageActive;
        private GroundRadarDispatcher origDispatcher;
        private bool origDispatcherEnabled;
        private GameObject origEnemyTemplate, origFriendlyTemplate;
        private ObjectPool origEnemyPool, origFriendlyPool;

        // Runtime state
        private bool lpiEnabled = true;
        private ViperRadarVolume volume;
        private bool backgroundSarEnabled = true;
        private float nextBackgroundSarTime;
        private bool wasBScopeBeforeAG;
        private float savedMaskFillAmount = 100f / 360f;
        private Quaternion savedMaskLocalRot = Quaternion.identity;
        private Quaternion savedRefLocalRot = Quaternion.identity;
        private Vector3 savedRefLocalPos = Vector3.zero;
        private float lastViewRange = -1f;
        private bool lastAgState;
        private float gpsFlashUntil = -1f;
        private float tgpFlashUntil = -1f;

        // UI & SAR resources
        private Transform radialMaskTf;
        private Image radialMaskImage;
        private Transform radarRefTf;
        private F16PageButton agModeBtn;
        private F16PageButton lpiBtn;
        private F16PageButton radarB3;
        private F16PageButton radarB4;
        private UnityEvent pageActivated;

        private RawImage groundRadarImage;
        private GroundRadarDispatcher grDispatcher;
        private Camera groundRadarCam;
        private RenderTexture radarRT;
        private RenderTexture radarLockedRT;
        private RenderTexture outputRT;
        private GameObject grDispatcherHost, camGo, imgGo;

        private GameObject enemyGnd, friendlyGnd;
        private ObjectPool enemyPool, friendlyPool;
        private Texture2D enemyGroundTex, friendlyGroundTex;
        private Sprite enemyGroundSprite, friendlyGroundSprite;

        internal bool LpiEnabled => lpiEnabled;
        internal bool BackgroundSarEnabled => backgroundSarEnabled;
        internal bool RadarActive => radar != null && radar.radarEnabled && !radar.destroyed;

        internal void ToggleBackgroundSar()
        {
            backgroundSarEnabled = !backgroundSarEnabled;
            if (backgroundSarEnabled) nextBackgroundSarTime = Time.time;
        }

        internal void ToggleLpi()
        {
            lpiEnabled = !lpiEnabled;
            ApplyAesaPowerProfile();
            RefreshButtonLabels();
            Main.Log("AN/APG-83 SABR LPI mode " + (lpiEnabled ? "ON" : "OFF") + ".");
        }

        private bool IsAgMode()
        {
            return radarUI != null && AgModeField != null && (bool)AgModeField.GetValue(radarUI);
        }

        public void InitializeForVehicle(GameObject f16Root)
        {
            if (setupStarted || shutdown) return;
            setupStarted = true;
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
                SetupApg83(f16Root, localTf);
            }
            catch (Exception ex)
            {
                Main.LogError("Error initializing F-16 AN/APG-83 SABR radar: " + ex);
            }

            if (!initialized)
            {
                CleanupResources();
                Destroy(this);
            }
        }

        private void SetupApg83(GameObject f16Root, Transform localTf)
        {
            myActor = f16Root.GetComponent<Actor>();
            radarUI = localTf.GetComponentInChildren<MFDRadarUI>(true);
            tsc = localTf.GetComponentInChildren<TacticalSituationController>(true);
            if (radarUI == null || radarUI.mfdPage == null || radarUI.playerRadar == null)
                return;

            radar = radarUI.playerRadar;
            lockingRadar = radarUI.lockingRadar;
            radarPage = radarUI.mfdPage;
            tgpPage = radarUI.tgpPage != null ? radarUI.tgpPage : localTf.GetComponentInChildren<TargetingMFDPage>(true);
            scopeSwitcher = radarPage.GetComponent<RadarScopeSwitcher>();

            // Capture complete original baseline for clean unload restoration
            origRadarTx = radar.transmissionStrength;
            origRadarRx = radar.receiverSensitivity;
            origDetRange = radar.detectionRange;
            origRotSpeed = radar.rotationSpeed;
            origRotRange = radar.rotationRange;
            origFreqHop = radar.freqHop;
            origDetectAir = radar.detectAircraft;
            origDetectMsl = radar.detectMissiles;
            origDetectGnd = radar.detectGround;
            origDetectShips = radar.detectShips;
            origHaltScanOnLocked = radar.haltScanOnLocked;

            if (lockingRadar != null)
            {
                origLockTx = lockingRadar.transmissionStrength;
                origLockRx = lockingRadar.receiverSensitivity;
                origLockMaxRange = lockingRadar.maxRange;
                origChaffThresh = lockingRadar.chaffThreshold;
            }

            origUiScanRate = AnApg83RadarPatch.GetOrigScanRate(radarUI);
            origCanToggleAg = radarUI.canToggleAG;
            origAgMode = IsAgMode();
            origDoMultiTrack = radarUI.doMultiTrack;
            origAllowShootOnTws = radarUI.allowShootOnTWS;
            origAirUiAngle = radarUI.uiAngle;
            origLockedCamFovFactor = radarUI.gRadarLockedCamFovFactor;
            origImage = radarUI.groundRadarImage;
            origImageActive = origImage != null && origImage.gameObject.activeSelf;
            origDispatcher = radarUI.grDispatcher;
            origDispatcherEnabled = origDispatcher != null && origDispatcher.enabled;
            origEnemyTemplate = radarUI.enemyGroundTemplate;
            origFriendlyTemplate = radarUI.friendlyGroundTemplate;
            origEnemyPool = EnemyGroundPoolField?.GetValue(radarUI) as ObjectPool;
            origFriendlyPool = FriendlyGroundPoolField?.GetValue(radarUI) as ObjectPool;
            lastViewRange = radarUI.viewRange;

            Transform pageTf = radarPage.transform;
            radialMaskTf = pageTf.Find("radialMask");
            if (radialMaskTf != null)
            {
                radialMaskImage = radialMaskTf.GetComponent<Image>();
                savedMaskLocalRot = radialMaskTf.localRotation;
                if (radialMaskImage != null) savedMaskFillAmount = radialMaskImage.fillAmount;
                radarRefTf = radialMaskTf.Find("RadarRefTf");
                if (radarRefTf != null)
                {
                    savedRefLocalRot = radarRefTf.localRotation;
                    savedRefLocalPos = radarRefTf.localPosition;
                }
            }

            capturedBaseline = true;

            // 1. Apply AN/APG-83 SABR AESA RF, ECCM, scan speed, and range upgrades
            //    (sync private rangeSqr fields & MFDRadarUI.origScanRate so upgraded range and TWS scaling take effect)
            radar.detectionRange = F16Apg83Logic.DetectionRangeMeters;
            AnApg83RadarPatch.SyncRadarRangeSqr(radar, radar.detectionRange);
            radar.rotationSpeed = F16Apg83Logic.AesaScanSpeedDegSec;
            AnApg83RadarPatch.SetOrigScanRate(radarUI, F16Apg83Logic.AesaScanSpeedDegSec);
            radar.freqHop = true;
            if (lockingRadar != null)
            {
                lockingRadar.maxRange = F16Apg83Logic.LockMaxRangeMeters;
                AnApg83RadarPatch.SyncLockingRadarRangeSqr(lockingRadar, lockingRadar.maxRange);
                lockingRadar.chaffThreshold = F16Apg83Logic.AesaChaffThreshold;
            }
            // MFDRadarOptions persists updateAdvElevation as the pilot's SLEW
            // preference. Let the native switcher own both it and the azimuth UI.
            if (scopeSwitcher != null && radarUI.radarCtrlr != null)
                volume = new ViperRadarVolume(radarUI.radarCtrlr, scopeSwitcher, myActor ? myActor.flightInfo : null);
            ApplyAesaPowerProfile();

            // 2. Build surface contact icon pools and wire native GPU GroundRadarDispatcher SAR
            SetupGroundIconPools();
            bool gpuSarOk = TrySetupGroundRadarRenderer();

            // 3. Register for AESA interleaving and boot cleanly in AIR mode
            AnApg83RadarPatch.RegisterRadarUI(radarUI);
            modeInstalled = true;
            radarUI.canToggleAG = true;
            if (AgModeField != null) AgModeField.SetValue(radarUI, false);
            UpdateAGToggleRadarMethod?.Invoke(radarUI, null);
            if (groundRadarImage != null) groundRadarImage.gameObject.SetActive(false);
            if (grDispatcher != null) grDispatcher.enabled = false;
            radarUI.OnToggledAGMode += HandleToggledAGMode;

            // T2 remains available for TGP auto-slew. B3/B4 follow AIR vs GND.
            InstallRadarButtons();
            pageActivated = radarPage.OnActivatePage;
            pageActivated?.AddListener(RefreshButtonLabels);

            lastAgState = IsAgMode();
            nextBackgroundSarTime = Time.time + 1.0f;
            initialized = true;

            Main.Log("AN/APG-83 SABR AESA initialized (det=" + Mathf.RoundToInt(radar.detectionRange / 1000f) +
                     "km, lock=" + (lockingRadar != null ? Mathf.RoundToInt(lockingRadar.maxRange / 1000f) : 0) +
                     "km, freqHop=true, gpuSAR=" + gpuSarOk + ").");
        }

        private void ApplyAesaPowerProfile()
        {
            float tx, rx;
            F16Apg83Logic.GetAesaPowerProfile(lpiEnabled, out tx, out rx);
            if (radar != null)
            {
                radar.transmissionStrength = tx;
                radar.receiverSensitivity = rx;
            }
            if (lockingRadar != null)
            {
                lockingRadar.transmissionStrength = tx;
                lockingRadar.receiverSensitivity = rx;
            }
        }

        private void InstallRadarButtons()
        {
            if (radarPage == null) return;
            bool agNow = IsAgMode();

            var agInfo = new MFDPage.MFDButtonInfo
            {
                button = MFD.MFDButtons.L1,
                label = agNow ? "GND" : "AIR",
                toolTip = "Toggle AN/APG-83 AIR / GND SAR Mode",
                OnPress = new UnityEvent(),
                OnHold = new UnityEvent(),
                OnRelease = new UnityEvent()
            };
            agInfo.OnPress.AddListener(OnAgModePressed);
            agModeBtn = new F16PageButton(radarPage, agInfo);

            // T3 is guaranteed free on F-16 MFDRadarDisplay (T2 is TGP AUTO-SLEW)
            var lpiInfo = new MFDPage.MFDButtonInfo
            {
                button = MFD.MFDButtons.T3,
                label = lpiEnabled ? "LPI+" : "LPI-",
                toolTip = "Toggle AN/APG-83 LPI Low-Probability-of-Intercept Mode",
                OnPress = new UnityEvent(),
                OnHold = new UnityEvent(),
                OnRelease = new UnityEvent()
            };
            lpiInfo.OnPress.AddListener(ToggleLpi);
            lpiBtn = new F16PageButton(radarPage, lpiInfo);

            radarB3 = MakeRadarKey(MFD.MFDButtons.B3, OnRadarB3);
            radarB4 = MakeRadarKey(MFD.MFDButtons.B4, OnRadarB4);

            RefreshButtonLabels();
        }

        private F16PageButton MakeRadarKey(MFD.MFDButtons slot, UnityAction action)
        {
            var key = new MFDPage.MFDButtonInfo
            {
                button = slot, label = string.Empty, toolTip = string.Empty,
                OnPress = new UnityEvent(), OnHold = new UnityEvent(), OnRelease = new UnityEvent()
            };
            key.OnPress.AddListener(action);
            return new F16PageButton(radarPage, key);
        }

        private bool CanAdjustSearch => volume != null && !radarUI.boresightMode &&
            (lockingRadar == null || !lockingRadar.IsLocked());

        private void OnRadarB3()
        {
            if (IsAgMode()) OnGpsSendPressed();
            else if (CanAdjustSearch)
            {
                scopeSwitcher.ToggleManualElevation();
                RefreshRadarFooter(false);
            }
        }

        private void OnRadarB4()
        {
            if (IsAgMode()) OnTgpSlewPressed();
            else if (CanAdjustSearch && volume.Recenter())
            {
                // Refresh the game's own elevation indicator and listeners at zero.
                radarUI.radarCtrlr.OnElevationInput(0f);
                RefreshRadarFooter(false);
            }
        }

        private void OnAgModePressed()
        {
            if (radarUI != null) radarUI.ToggleAGMode();
        }

        private Actor GetCursorSnappedActor()
        {
            if (radarUI == null || CursorLockField == null) return null;
            object cursorObj = CursorLockField.GetValue(radarUI);
            if (cursorObj == null) return null;
            Type ct = cursorObj.GetType();
            if (cachedContactActiveField == null)
            {
                cachedContactActiveField = ct.GetField("active", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                cachedContactActorField = ct.GetField("actor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            if (cachedContactActiveField != null && !(bool)cachedContactActiveField.GetValue(cursorObj))
                return null;
            return cachedContactActorField != null ? (cachedContactActorField.GetValue(cursorObj) as Actor) : null;
        }

        private bool TryGetCursorSarWorldPoint(out Vector3 worldPoint)
        {
            worldPoint = Vector3.zero;
            if (radarUI == null || radarUI.cursorTransform == null || radar == null)
                return false;

            float trueFov = (radarUI.fovs != null && radarUI.fovs.Length > 0) ? radarUI.fovs[0] : 120f;
            Vector3 cLoc = radarUI.cursorTransform.localPosition;
            float rangeMeters, azimuthDeg;
            if (!F16Apg83Logic.ProjectPpiCursorToBearingRange(
                    new Vector2(cLoc.x, cLoc.y),
                    radarUI.uiHeight,
                    radarUI.viewRange,
                    radarUI.uiAngle,
                    trueFov,
                    out rangeMeters,
                    out azimuthDeg))
            {
                return false;
            }

            Vector3 ownPos = radar.transform.position;
            Vector3 fwd = new Vector3(radar.transform.forward.x, 0f, radar.transform.forward.z);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            fwd.Normalize();

            Vector3 dir = Quaternion.AngleAxis(azimuthDeg, Vector3.up) * fwd;
            Vector3 flatPos = ownPos + dir * rangeMeters;

            // Snap to terrain elevation directly beneath the SAR cursor point
            float castTop = Mathf.Max(ownPos.y + 5000f, 15000f);
            RaycastHit hit;
            if (Physics.Raycast(new Vector3(flatPos.x, castTop, flatPos.z), Vector3.down, out hit, castTop + 5000f, 1, QueryTriggerInteraction.Ignore))
                worldPoint = hit.point;
            else
                worldPoint = new Vector3(flatPos.x, WaterPhysics.waterHeight, flatPos.z);

            return true;
        }

        private void OnGpsSendPressed()
        {
            if (radarUI == null || !IsAgMode() || radarUI.wm == null || radarUI.wm.gpsSystem == null)
                return;

            if (radarUI.currentLockedActor != null)
            {
                radarUI.GPSSendLockButton();
            }
            else
            {
                Actor hovered = GetCursorSnappedActor();
                Vector3 targetPos;
                if (hovered != null)
                    targetPos = hovered.position;
                else if (!TryGetCursorSarWorldPoint(out targetPos))
                    return;

                GPSTargetSystem gps = radarUI.wm.gpsSystem;
                if (gps.noGroups) gps.CreateCustomGroup(true);
                gps.AddTarget(targetPos, "SAR");
            }

            gpsFlashUntil = Time.time + 0.65f;
            if (radarUI.lockUnlockSource != null && radarUI.twsDesignateSound != null)
                radarUI.lockUnlockSource.PlayOneShot(radarUI.twsDesignateSound, 0.7f);
            RefreshButtonLabels();
        }

        private void OnTgpSlewPressed()
        {
            if (radarUI == null || !IsAgMode())
                return;

            TargetingMFDPage page = tgpPage != null ? tgpPage : radarUI.tgpPage;
            if (page == null) return;

            // Ensure Sniper XR / Litening pod is equipped before commanding a slew
            OpticalTargeter opt = page.opticalTargeter;
            if (opt == null && radarUI.wm != null)
                opt = radarUI.wm.opticalTargeter;
            if (opt == null && radarUI.wm != null)
            {
                int count = radarUI.wm.equipCount;
                for (int i = 0; i < count; i++)
                {
                    HPEquipOpticalTargeter eq = radarUI.wm.GetEquip(i) as HPEquipOpticalTargeter;
                    if (eq != null && eq.targeter != null)
                    {
                        opt = eq.targeter;
                        break;
                    }
                }
            }
            if (opt == null) return;

            Actor locked = radarUI.currentLockedActor;
            if (locked != null && locked.alive)
            {
                page.SlewAndLockActor(locked, 100f);
            }
            else
            {
                Actor hovered = GetCursorSnappedActor();
                if (hovered != null && hovered.alive)
                {
                    page.SlewAndLockActor(hovered, 100f);
                }
                else
                {
                    Vector3 groundPt;
                    if (!TryGetCursorSarWorldPoint(out groundPt))
                        return;
                    page.SlewAndLockPosition(groundPt, 100f);
                }
            }

            tgpFlashUntil = Time.time + 0.65f;
            if (radarUI.lockUnlockSource != null && radarUI.twsDesignateSound != null)
                radarUI.lockUnlockSource.PlayOneShot(radarUI.twsDesignateSound, 0.7f);
            RefreshButtonLabels();
        }

        private void HandleToggledAGMode(bool isAG)
        {
            if (radarUI == null) return;
            lastAgState = isAG;
            volume?.SetGround(isAG);
            gpsFlashUntil = -1f;
            tgpFlashUntil = -1f;

            if (radarUI.lockingRadar != null && radarUI.lockingRadar.IsLocked())
                radarUI.Unlock();
            ClearAllMethod?.Invoke(radarUI, null);

            if (isAG)
            {
                groundLayout = true;
                radarUI.doMultiTrack = false;
                radarUI.allowShootOnTWS = false;

                wasBScopeBeforeAG = radarUI.bScope;
                if (scopeSwitcher != null && radarUI.bScope)
                    SetToPlanViewMethod?.Invoke(scopeSwitcher, null);

                float trueFov = (radarUI.fovs != null && radarUI.fovs.Length > 0) ? radarUI.fovs[0] : 120f;
                radarUI.uiAngle = trueFov;

                if (radialMaskImage != null && radialMaskTf != null && radarRefTf != null)
                {
                    Vector3 refWorldPos = radarRefTf.position;
                    radialMaskImage.fillAmount = Mathf.Clamp01(trueFov / 360f);
                    float maskRotZ = -180f + trueFov * 0.5f;
                    radialMaskTf.localRotation = Quaternion.Euler(0f, 0f, maskRotZ);
                    radarRefTf.localRotation = Quaternion.Euler(0f, 0f, -maskRotZ);
                    radarRefTf.position = refWorldPos;
                    Vector3 rlp = radarRefTf.localPosition;
                    radarRefTf.localPosition = new Vector3(rlp.x, rlp.y, savedRefLocalPos.z);
                }

                if (radar != null)
                    radar.haltScanOnLocked = new LockingRadar[0];

                if (grDispatcher != null)
                {
                    grDispatcher.defaultCameraRanges = new MinMax(12f, ComputeCameraFarClip(radarUI.viewRange));
                    grDispatcher.ClearImage();
                }
            }
            else
            {
                RestoreAirLayout();
            }

            SetupDisplayMethod?.Invoke(radarUI, null);
            radarUI.RepositionAllIcons();
            radarUI.RefreshCursorPosition();
            RefreshButtonLabels();
        }

        private void RestoreAirLayout()
        {
            if (radarUI != null)
            {
                radarUI.doMultiTrack = origDoMultiTrack;
                radarUI.allowShootOnTWS = origAllowShootOnTws;
                radarUI.uiAngle = origAirUiAngle;
            }
            if (radialMaskImage != null) radialMaskImage.fillAmount = savedMaskFillAmount;
            if (radialMaskTf != null) radialMaskTf.localRotation = savedMaskLocalRot;
            if (radarRefTf != null)
            {
                radarRefTf.localRotation = savedRefLocalRot;
                radarRefTf.localPosition = savedRefLocalPos;
            }
            if (radar != null) radar.haltScanOnLocked = origHaltScanOnLocked;
            groundLayout = false;
            if (scopeSwitcher != null && wasBScopeBeforeAG)
                SetToBScopeMethod?.Invoke(scopeSwitcher, null);
        }

        private void RefreshButtonLabels()
        {
            if (shutdown || radarPage == null || radarUI == null) return;
            bool agNow = IsAgMode();

            if (agModeBtn != null)
            {
                agModeBtn.Button.label = agNow ? "GND" : "AIR";
                agModeBtn.Refresh();
            }
            if (lpiBtn != null)
            {
                lpiBtn.Button.label = lpiEnabled ? "LPI+" : "LPI-";
                lpiBtn.Refresh();
            }
            RefreshRadarFooter(agNow);
        }

        private static void SetRadarKey(F16PageButton key, string label, string tip)
        {
            if (key.Button.label == label && key.Button.toolTip == tip) return;
            key.Button.label = label;
            key.Button.toolTip = tip;
            key.Refresh();
        }

        private void RefreshRadarFooter(bool ground)
        {
            if (ground)
            {
                SetRadarKey(radarB3, Time.time < gpsFlashUntil ? "GPS*" : "GPS-S", "Send Locked or Cursor SAR Surface Target to GPS");
                SetRadarKey(radarB4, Time.time < tgpFlashUntil ? "TGP*" : "TGP", "Slew Targeting Pod to Locked or Cursor SAR Target");
                return;
            }
            bool search = CanAdjustSearch;
            bool slew = search && volume.Manual;
            SetRadarKey(radarB3, search ? volume.SearchLabel : "", search ? "Search Bars / Elevation - Toggle FORWARD / SLEW" : "");
            SetRadarKey(radarB4, slew ? "CTR" : "", slew ? "Recenter Radar Elevation on the Horizon" : "");
        }

        private void Update()
        {
            if (!initialized || shutdown || radarUI == null) return;

            if (modeInstalled)
                AnApg83RadarPatch.RecoverStaleBoresightBypass(radarUI);

            bool agNow = IsAgMode();
            if (agNow != lastAgState)
            {
                lastAgState = agNow;
                volume?.SetGround(agNow);
                RefreshButtonLabels();
            }
            else if (radarPage.isOpen) RefreshRadarFooter(agNow);

            if (agNow && grDispatcher != null)
            {
                float currentRange = radarUI.viewRange;
                if (!Mathf.Approximately(currentRange, lastViewRange))
                {
                    lastViewRange = currentRange;
                    grDispatcher.defaultCameraRanges = new MinMax(12f, ComputeCameraFarClip(currentRange));
                    grDispatcher.ClearImage();
                }

                if (groundRadarImage != null && grDispatcher.outputRT != null &&
                    groundRadarImage.texture != grDispatcher.outputRT)
                {
                    groundRadarImage.texture = grDispatcher.outputRT;
                }

                if (grDispatcher.isLocked && radarUI.radarCtrlr != null && radarUI.radarCtrlr.azimuthTransform != null)
                {
                    radarUI.radarCtrlr.azimuthTransform.localRotation = Quaternion.identity;
                }
            }

            // Interleaved AESA SAR/GMTI/Sea-Search sweep feeding TacticalSituationController (Block 70 HSD/TSD)
            if (backgroundSarEnabled && RadarActive && tsc != null && myActor != null && myActor.alive &&
                Time.time >= nextBackgroundSarTime)
            {
                nextBackgroundSarTime = Time.time + BackgroundSarIntervalSec;
                PerformInterleavedSarSweep();
            }
        }

        private void LateUpdate()
        {
            if (!initialized || shutdown || radarUI == null || grDispatcher == null ||
                !grDispatcher.isLocked || !IsAgMode())
                return;

            if (groundRadarCam != null && groundRadarCam.fieldOfView > 90f)
                groundRadarCam.fieldOfView = 90f;
            if (radar != null && radar.rotationRange > 120f)
            {
                radar.rotationRange = 120f;
                radar.rotationSpeed = 120f * radarUI.gRadarLockedScanSpeed;
            }
        }

        private void PerformInterleavedSarSweep()
        {
            TargetManager tm = TargetManager.instance;
            if (tm == null) return;

            List<Actor> candidates = myActor.team == Teams.Allied ? tm.enemyUnits : tm.alliedUnits;
            if (candidates == null || candidates.Count == 0) return;

            float gndMax = F16Apg83Logic.GetSarSurfaceRangeMeters(lpiEnabled, false);
            float shipMax = F16Apg83Logic.GetSarSurfaceRangeMeters(lpiEnabled, true);
            float gndMaxSqr = gndMax * gndMax;
            float shipMaxSqr = shipMax * shipMax;

            Transform refTf = myActor.transform;
            Vector3 origin = radar.radarTransform != null ? radar.radarTransform.position : refTf.position;
            float now = TacticalSituationController.currentTime;

            for (int i = 0; i < candidates.Count; i++)
            {
                Actor tgt = candidates[i];
                if (tgt == null || !tgt.alive || !tgt.gameObject.activeInHierarchy) continue;

                Actor.Roles role = tgt.role != Actor.Roles.None ? tgt.role : tgt.finalCombatRole;
                bool isShip = role == Actor.Roles.Ship;
                bool isGround = role == Actor.Roles.Ground || role == Actor.Roles.GroundArmor;
                if (!isGround && !isShip) continue;

                Vector3 tgtPos = tgt.position;
                Vector3 toTgt = tgtPos - origin;
                float distSqr = toTgt.sqrMagnitude;
                if (distSqr < 100f || distSqr > (isShip ? shipMaxSqr : gndMaxSqr)) continue;

                Vector3 dir = toTgt / Mathf.Sqrt(distSqr);
                Vector3 localDir = refTf.InverseTransformDirection(dir);
                if (localDir.z <= 0.05f) continue;

                float azDeg = Mathf.Abs(Mathf.Atan2(localDir.x, localDir.z) * Mathf.Rad2Deg);
                if (azDeg > 60f) continue;

                float elDeg = Mathf.Asin(Mathf.Clamp(localDir.y, -1f, 1f)) * Mathf.Rad2Deg;
                if (elDeg < -65f || elDeg > 25f) continue;

                Vector3 losTarget = tgtPos + Vector3.up * (isShip ? 6f : 2.5f);
                if (!F16WeaponGuidancePatch.HasClearLineOfSight(origin, losTarget, tgt))
                    continue;

                // falseId=0 for real tracks (non-zero falseId is reserved for DRFM false-target ghosts)
                tsc.RegisterActor(
                    tgt,
                    tgtPos,
                    tgt.velocity,
                    now,
                    TacticalSituationController.DataSources.Radar,
                    tgt.trueIdentity,
                    tgt.hasRadar,
                    0f,
                    0.05f,
                    0,
                    true);
            }
        }

        private void SetupGroundIconPools()
        {
            if (radarUI == null || radarUI.enemyIconTemplate == null || radarUI.friendlyIconTemplate == null)
                return;

            Transform parentTf = radarUI.enemyIconTemplate.transform.parent;

            CreateGroundIconTexture(false, out enemyGroundTex);
            enemyGroundSprite = Sprite.Create(
                enemyGroundTex,
                new Rect(0, 0, enemyGroundTex.width, enemyGroundTex.height),
                new Vector2(0.5f, 0.5f), 100f);
            enemyGnd = Instantiate(radarUI.enemyIconTemplate, parentTf);
            enemyGnd.name = "f16EnemyGroundIcon";
            ConfigureGroundTemplate(enemyGnd, enemyGroundSprite, new Color(1.0f, 0.45f, 0.10f, 1.0f));
            radarUI.enemyGroundTemplate = enemyGnd;

            CreateGroundIconTexture(true, out friendlyGroundTex);
            friendlyGroundSprite = Sprite.Create(
                friendlyGroundTex,
                new Rect(0, 0, friendlyGroundTex.width, friendlyGroundTex.height),
                new Vector2(0.5f, 0.5f), 100f);
            friendlyGnd = Instantiate(radarUI.friendlyIconTemplate, parentTf);
            friendlyGnd.name = "f16FriendlyGroundIcon";
            ConfigureGroundTemplate(friendlyGnd, friendlyGroundSprite, new Color(0.15f, 0.78f, 1.0f, 1.0f));
            radarUI.friendlyGroundTemplate = friendlyGnd;

            enemyPool = CreateGroundPool(enemyGnd);
            friendlyPool = CreateGroundPool(friendlyGnd);
            EnemyGroundPoolField?.SetValue(radarUI, enemyPool);
            FriendlyGroundPoolField?.SetValue(radarUI, friendlyPool);

            enemyGnd.SetActive(false);
            friendlyGnd.SetActive(false);
        }

        private static ObjectPool CreateGroundPool(GameObject template)
        {
            try
            {
                return ObjectPool.CreateObjectPool(template, 16, true, true);
            }
            catch
            {
                foreach (var pool in Resources.FindObjectsOfTypeAll<ObjectPool>())
                    if (pool != null && pool.poolObject == template)
                        pool.DestroyPool();
                throw;
            }
        }

        private static void ConfigureGroundTemplate(GameObject obj, Sprite sprite, Color tint)
        {
            Text[] texts = obj.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                if (texts[i] != null && texts[i].gameObject != obj)
                    DestroyImmediate(texts[i].gameObject);
            }
            RectTransform rt = obj.GetComponent<RectTransform>();
            if (rt != null)
            {
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(5.2f, 5.2f);
                Vector3 lp = rt.localPosition;
                rt.localPosition = new Vector3(lp.x, lp.y, 0f);
                rt.localScale = Vector3.one;
            }
            Image img = obj.GetComponent<Image>();
            if (img != null)
            {
                img.sprite = sprite;
                img.color = tint;
                img.raycastTarget = false;
            }
        }

        private static void CreateGroundIconTexture(bool isFriendly, out Texture2D tex)
        {
            const int size = 32;
            tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            Color clear = new Color(0f, 0f, 0f, 0f);
            Color white = Color.white;
            float half = (size - 1) * 0.5f;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool draw;
                    if (!isFriendly)
                    {
                        bool inOuter = x >= 4 && x < size - 4 && y >= 4 && y < size - 4;
                        bool inInner = x >= 7 && x < size - 7 && y >= 7 && y < size - 7;
                        bool centerDot = Mathf.Abs(x - half) <= 1.8f && Mathf.Abs(y - half) <= 1.8f;
                        draw = (inOuter && !inInner) || centerDot;
                    }
                    else
                    {
                        float dx = x - half;
                        float dy = y - half;
                        float r = Mathf.Sqrt(dx * dx + dy * dy);
                        draw = (r >= 9.0f && r <= 12.2f) || r <= 2.2f;
                    }
                    tex.SetPixel(x, y, draw ? white : clear);
                }
            }
            tex.Apply(false, false);
        }

        private bool TrySetupGroundRadarRenderer()
        {
            bool ok = false;
            try
            {
                ok = SetupGroundRadarRenderer();
                return ok;
            }
            catch (Exception ex)
            {
                Main.LogWarn("F-16 SAR terrain overlay unavailable; using surface contact blips only: " + ex.Message);
                return false;
            }
            finally
            {
                if (!ok) CleanupRenderer();
            }
        }

        private bool SetupGroundRadarRenderer()
        {
            if (radialMaskTf == null || radar == null || radar.radarTransform == null)
                return false;

            GameObject ah94Prefab = Resources.Load<GameObject>("hpequips/ah-94/ah94_agradar");
            if (ah94Prefab == null) return false;

            GroundRadarDispatcher srcGrd = ah94Prefab.GetComponentInChildren<GroundRadarDispatcher>(true);
            CameraReplacementShader srcRep = ah94Prefab.GetComponentInChildren<CameraReplacementShader>(true);
            if (srcGrd == null || srcGrd.radarComputeShader == null || srcGrd.radarCamera == null ||
                srcRep == null || srcRep.shader == null)
                return false;

            radarRT = srcGrd.radarRT != null
                ? new RenderTexture(srcGrd.radarRT.descriptor)
                : new RenderTexture(32, 512, 16, RenderTextureFormat.ARGBFloat);
            radarRT.name = "F16_Apg83_RadarCamRT";
            if (srcGrd.radarRT != null) radarRT.filterMode = srcGrd.radarRT.filterMode;
            if (!radarRT.Create()) return false;

            radarLockedRT = srcGrd.radarLockedRT != null
                ? new RenderTexture(srcGrd.radarLockedRT.descriptor)
                : new RenderTexture(radarRT.descriptor);
            radarLockedRT.name = "F16_Apg83_RadarLockedRT";
            if (srcGrd.radarLockedRT != null) radarLockedRT.filterMode = srcGrd.radarLockedRT.filterMode;
            if (!radarLockedRT.Create()) return false;

            camGo = new GameObject("F16Apg83GroundCam");
            camGo.transform.SetParent(radar.radarTransform, false);
            camGo.transform.localPosition = Vector3.zero;
            camGo.transform.localRotation = Quaternion.identity;
            camGo.transform.localScale = Vector3.one;

            groundRadarCam = camGo.AddComponent<Camera>();
            groundRadarCam.stereoTargetEye = StereoTargetEyeMask.None;
            groundRadarCam.targetTexture = radarRT;

            Camera srcCam = srcGrd.radarCamera;
            groundRadarCam.clearFlags = srcCam.clearFlags;
            groundRadarCam.backgroundColor = srcCam.backgroundColor;
            groundRadarCam.cullingMask = srcCam.cullingMask;
            groundRadarCam.orthographic = false;
            groundRadarCam.nearClipPlane = 12f;
            groundRadarCam.farClipPlane = ComputeCameraFarClip(radarUI.viewRange);
            groundRadarCam.fieldOfView = radar.sweepFov;
            groundRadarCam.allowHDR = srcCam.allowHDR;
            groundRadarCam.allowMSAA = srcCam.allowMSAA;
            groundRadarCam.depth = -10f;
            groundRadarCam.SetReplacementShader(srcRep.shader, srcRep.replacementTag);
            groundRadarCam.enabled = false;

            Transform imageParent = radarRefTf != null ? radarRefTf : radialMaskTf;
            imgGo = new GameObject("F16Apg83GroundImage", typeof(RectTransform), typeof(CanvasRenderer), typeof(RawImage));
            imgGo.layer = imageParent.gameObject.layer;
            imgGo.transform.SetParent(imageParent, false);
            imgGo.transform.SetAsFirstSibling();

            RectTransform imgRt = imgGo.GetComponent<RectTransform>();
            imgRt.anchorMin = new Vector2(0.5f, 0.5f);
            imgRt.anchorMax = new Vector2(0.5f, 0.5f);
            imgRt.pivot = new Vector2(0.5f, 0.0f);
            imgRt.anchoredPosition = Vector2.zero;
            imgRt.localPosition = Vector3.zero;
            imgRt.localRotation = Quaternion.identity;
            imgRt.localScale = Vector3.one;
            imgRt.sizeDelta = new Vector2(radarUI.uiHeight, radarUI.uiHeight);

            groundRadarImage = imgGo.GetComponent<RawImage>();
            groundRadarImage.color = Color.white;
            groundRadarImage.raycastTarget = false;
            imgGo.SetActive(false);

            grDispatcherHost = new GameObject("F16Apg83GroundDispatcher");
            grDispatcherHost.SetActive(false);
            grDispatcherHost.transform.SetParent(radar.transform, false);

            grDispatcher = grDispatcherHost.AddComponent<GroundRadarDispatcher>();
            grDispatcher.radarUI = radarUI;
            grDispatcher.radarTransform = radar.radarTransform;
            grDispatcher.referenceTransform = radar.transform;
            grDispatcher.radarCamera = groundRadarCam;
            grDispatcher.radarComputeShader = srcGrd.radarComputeShader;
            grDispatcher.rtSize = 512;
            grDispatcher.mapScale = radarUI.viewRange;
            grDispatcher.maxAltitude = 3500f;
            grDispatcher.dissipationRate = 2.5f;
            grDispatcher.lockedDissipationRate = 0.2f;
            grDispatcher.lockedViewSize = SpotlightLockedViewSize;
            grDispatcher.radarRT = radarRT;
            grDispatcher.radarLockedRT = radarLockedRT;
            grDispatcher.defaultCameraRanges = new MinMax(12f, ComputeCameraFarClip(radarUI.viewRange));
            grDispatcher.lockedTargetRangeOffsets = new MinMax(-1500f, 1500f);

            grDispatcherHost.SetActive(true);
            GrDoUpdatesField?.SetValue(grDispatcher, true);
            if (grDispatcher.outputRT == null && GrInitializeMethod != null)
                GrInitializeMethod.Invoke(grDispatcher, null);

            outputRT = grDispatcher.outputRT;
            if (outputRT == null || !outputRT.IsCreated())
                return false;

            grDispatcher.enabled = false;
            groundRadarCam.enabled = false;
            groundRadarImage.texture = grDispatcher.outputRT;
            grDispatcher.ClearImage();

            radarUI.groundRadarImage = groundRadarImage;
            radarUI.grDispatcher = grDispatcher;
            radarUI.gRadarLockedCamFovFactor = SpotlightLockedCamFovFactor;
            return true;
        }

        private static float ComputeCameraFarClip(float viewRange)
        {
            return Mathf.Clamp(viewRange * 1.15f, 30000f, 125000f);
        }

        internal void CleanupResources()
        {
            if (shutdown) return;
            shutdown = true;
            initialized = false;
            enabled = false;
            StopAllCoroutines();
            AnApg83RadarPatch.UnregisterRadarUI(radarUI);

            pageActivated?.RemoveListener(RefreshButtonLabels);
            pageActivated = null;
            if (agModeBtn != null) agModeBtn.Button.OnPress.RemoveListener(OnAgModePressed);
            if (lpiBtn != null) lpiBtn.Button.OnPress.RemoveListener(ToggleLpi);
            if (radarB3 != null) radarB3.Button.OnPress.RemoveListener(OnRadarB3);
            if (radarB4 != null) radarB4.Button.OnPress.RemoveListener(OnRadarB4);
            volume?.Restore();
            volume = null;

            try
            {
                if (modeInstalled && radarUI != null && IsAgMode())
                    radarUI.ToggleAGMode();
            }
            catch (Exception ex)
            {
                Main.LogWarn("Could not cleanly exit GND SAR mode: " + ex.Message);
            }
            finally
            {
                if (radarUI != null) radarUI.OnToggledAGMode -= HandleToggledAGMode;
                RestoreBaseline();
                CleanupRenderer();
                if (enemyPool != null) enemyPool.DestroyPool();
                if (friendlyPool != null) friendlyPool.DestroyPool();
                if (enemyGnd != null) Destroy(enemyGnd);
                if (friendlyGnd != null) Destroy(friendlyGnd);
                if (enemyGroundSprite != null) Destroy(enemyGroundSprite);
                if (friendlyGroundSprite != null) Destroy(friendlyGroundSprite);
                if (enemyGroundTex != null) Destroy(enemyGroundTex);
                if (friendlyGroundTex != null) Destroy(friendlyGroundTex);
                radarB4?.Restore();
                radarB3?.Restore();
                lpiBtn?.Restore();
                agModeBtn?.Restore();
                radarB4 = radarB3 = lpiBtn = agModeBtn = null;
                tgpPage = null;
                radarUI = null;
                radarPage = null;
                radar = null;
                lockingRadar = null;
            }
        }

        private void RestoreBaseline()
        {
            if (!capturedBaseline) return;
            if (radar != null)
            {
                radar.transmissionStrength = origRadarTx;
                radar.receiverSensitivity = origRadarRx;
                radar.detectionRange = origDetRange;
                AnApg83RadarPatch.SyncRadarRangeSqr(radar, origDetRange);
                radar.rotationSpeed = origRotSpeed;
                radar.rotationRange = origRotRange;
                radar.freqHop = origFreqHop;
                radar.detectAircraft = origDetectAir;
                radar.detectMissiles = origDetectMsl;
                radar.detectGround = origDetectGnd;
                radar.detectShips = origDetectShips;
                radar.haltScanOnLocked = origHaltScanOnLocked;
            }
            if (lockingRadar != null)
            {
                lockingRadar.transmissionStrength = origLockTx;
                lockingRadar.receiverSensitivity = origLockRx;
                lockingRadar.maxRange = origLockMaxRange;
                AnApg83RadarPatch.SyncLockingRadarRangeSqr(lockingRadar, origLockMaxRange);
                lockingRadar.chaffThreshold = origChaffThresh;
            }
            if (radarUI == null) return;
            if (origUiScanRate > 0f) AnApg83RadarPatch.SetOrigScanRate(radarUI, origUiScanRate);

            if (ReferenceEquals(radarUI.enemyGroundTemplate, enemyGnd))
                radarUI.enemyGroundTemplate = origEnemyTemplate;
            if (ReferenceEquals(radarUI.friendlyGroundTemplate, friendlyGnd))
                radarUI.friendlyGroundTemplate = origFriendlyTemplate;
            if (enemyPool != null && ReferenceEquals(EnemyGroundPoolField?.GetValue(radarUI), enemyPool))
                EnemyGroundPoolField.SetValue(radarUI, origEnemyPool);
            if (friendlyPool != null && ReferenceEquals(FriendlyGroundPoolField?.GetValue(radarUI), friendlyPool))
                FriendlyGroundPoolField.SetValue(radarUI, origFriendlyPool);

            if (!modeInstalled) return;
            radarUI.canToggleAG = origCanToggleAg;
            AgModeField?.SetValue(radarUI, origAgMode);
            if (origDispatcher != null && radarUI.grDispatcher == origDispatcher)
                origDispatcher.enabled = origDispatcherEnabled;
            if (origImage != null && radarUI.groundRadarImage == origImage)
                origImage.gameObject.SetActive(origImageActive);
            if (groundLayout)
            {
                try { RestoreAirLayout(); } catch { }
            }
        }

        private void CleanupRenderer()
        {
            if (radarUI != null)
            {
                if (!ReferenceEquals(grDispatcher, null) && ReferenceEquals(radarUI.grDispatcher, grDispatcher))
                {
                    radarUI.grDispatcher = origDispatcher;
                    radarUI.gRadarLockedCamFovFactor = origLockedCamFovFactor;
                }
                if (!ReferenceEquals(groundRadarImage, null) && ReferenceEquals(radarUI.groundRadarImage, groundRadarImage))
                    radarUI.groundRadarImage = origImage;
            }
            if (grDispatcher != null)
            {
                grDispatcher.enabled = false;
                if (ReferenceEquals(outputRT, null)) outputRT = grDispatcher.outputRT;
                grDispatcher.outputRT = null;
                grDispatcher.radarRT = null;
                grDispatcher.radarLockedRT = null;
            }
            if (groundRadarImage != null) groundRadarImage.texture = null;
            if (groundRadarCam != null)
            {
                groundRadarCam.enabled = false;
                groundRadarCam.targetTexture = null;
            }
            if (imgGo != null) Destroy(imgGo);
            if (grDispatcherHost != null) Destroy(grDispatcherHost);
            if (camGo != null) Destroy(camGo);
            imgGo = grDispatcherHost = camGo = null;
            groundRadarImage = null;
            groundRadarCam = null;
            grDispatcher = null;
            ReleaseTexture(ref outputRT);
            ReleaseTexture(ref radarRT);
            ReleaseTexture(ref radarLockedRT);
        }

        private static void ReleaseTexture(ref RenderTexture rt)
        {
            if (rt != null)
            {
                if (rt.IsCreated()) rt.Release();
                Destroy(rt);
            }
            rt = null;
        }

        private void OnDestroy()
        {
            CleanupResources();
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlight")]
    internal static class PlayerVehicleSetup_SetupForFlight_F16Apg83_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { AnApg83RadarPatch.ApplyToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing F-16 APG-83: " + ex); }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlightMP")]
    internal static class PlayerVehicleSetup_SetupForFlightMP_F16Apg83_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { AnApg83RadarPatch.ApplyToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing F-16 MP APG-83: " + ex); }
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "UpdateAGToggleRadar")]
    internal static class MFDRadarUI_UpdateAGToggleRadar_F16Aesa_Patch
    {
        private static void Postfix(MFDRadarUI __instance)
        {
            if (!AnApg83RadarPatch.IsRegisteredRadarUI(__instance) || __instance.playerRadar == null)
                return;
            // AN/APG-83 AESA keeps A/A search & missile tracking interleaved during GND SAR mode
            __instance.playerRadar.detectAircraft = true;
            __instance.playerRadar.detectMissiles = true;
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "OnDetectedActor")]
    internal static class MFDRadarUI_OnDetectedActor_F16Aesa_Patch
    {
        private static bool Prefix(MFDRadarUI __instance, Radar.DetectedUnit d)
        {
            return AnApg83RadarPatch.ShouldDisplayOnRadarMfd(__instance, d);
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "PlayerRadar_OnDetectedFalseContact")]
    internal static class MFDRadarUI_FalseContact_F16Aesa_Patch
    {
        private static bool Prefix(MFDRadarUI __instance, Radar.DetectedUnit du)
        {
            return AnApg83RadarPatch.ShouldDisplayOnRadarMfd(__instance, du);
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "OnQuickload")]
    internal static class MFDRadarUI_OnQuickload_F16Aesa_Patch
    {
        private static void Prefix(MFDRadarUI __instance)
        {
            AnApg83RadarPatch.GetHojIntent(__instance)?.Stop();
            if (AnApg83RadarPatch.IsRegisteredRadarUI(__instance) && AnApg83RadarPatch.IsAgMode(__instance))
                __instance.ToggleAGMode();
        }
    }

    [HarmonyPatch(typeof(RadarScopeSwitcher), "SetToBScope")]
    internal static class RadarScopeSwitcher_SetToBScope_F16Aesa_Patch
    {
        private static bool Prefix(RadarScopeSwitcher __instance)
        {
            return !AnApg83RadarPatch.ShouldBlockBScopeSwitch(__instance);
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "ToggleBoresightMode")]
    internal static class MFDRadarUI_ToggleBoresight_F16Aesa_Patch
    {
        private static void Prefix(MFDRadarUI __instance) { AnApg83RadarPatch.BeginAirBoresightBypass(__instance); }
        private static void Postfix(MFDRadarUI __instance) { AnApg83RadarPatch.EndAirBoresightBypass(__instance); }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "ToggleHeadBoresight")]
    internal static class MFDRadarUI_ToggleHeadBoresight_F16Aesa_Patch
    {
        private static void Prefix(MFDRadarUI __instance) { AnApg83RadarPatch.BeginAirBoresightBypass(__instance); }
        private static void Postfix(MFDRadarUI __instance) { AnApg83RadarPatch.EndAirBoresightBypass(__instance); }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "ToggleAGMode")]
    internal static class MFDRadarUI_ToggleAGMode_F16Aesa_Patch
    {
        private static void Prefix(MFDRadarUI __instance)
        {
            if (AnApg83RadarPatch.IsRegisteredRadarUI(__instance) &&
                !AnApg83RadarPatch.IsAgMode(__instance) &&
                __instance.boresightMode)
            {
                __instance.SetBoresightMode(false);
            }
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "Update")]
    internal static class MFDRadarUI_Update_F16Aesa_Patch
    {
        private static void Postfix(MFDRadarUI __instance)
        {
            AnApg83RadarPatch.UpdateAirBoresight(__instance);
        }
    }

    [HarmonyPatch(typeof(HPEquipRadarML), "BPU_Update")]
    internal static class HPEquipRadarML_BPUUpdate_F16Aesa_Patch
    {
        private static void Postfix(HPEquipRadarML __instance)
        {
            AnApg83RadarPatch.SanitizeAirToAirRadarTarget(__instance);
        }
    }

    [HarmonyPatch(typeof(HPEquipRadarML), "OnStartFire")]
    internal static class HPEquipRadarML_OnStartFire_F16Aesa_Patch
    {
        private static void Prefix(HPEquipRadarML __instance)
        {
            AnApg83RadarPatch.SanitizeAirToAirRadarTarget(__instance, firing: true);
        }
    }

    [HarmonyPatch(typeof(RadarMissileLauncher), "TryFireMissile")]
    internal static class RadarMissileLauncher_TryFireMissile_F16Aesa_Patch
    {
        private static bool Prefix(RadarMissileLauncher __instance, Actor datalinkTargetActor, ref bool __result)
        {
            if (__instance == null || !AnApg83RadarPatch.IsRegisteredLockingRadar(__instance.lockingRadar))
                return true;

            if (!AnApg83RadarPatch.CanFireAirToAirRadarMissile(__instance.lockingRadar, datalinkTargetActor))
            {
                __result = false;
                return false;
            }
            return true;
        }
    }
}
