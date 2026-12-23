using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace F16RealismMod
{
    internal enum HsdFilterMode
    {
        All = 0,
        AirOnly = 1,
        GroundAndSam = 2
    }

    internal enum AradTsdSyncAction
    {
        None = 0,
        SelectTarget = 1,
        ClearTarget = 2
    }

    /// <summary>
    /// Pure-managed projection, range scaling, and track-filtering math for the Block 70/72
    /// Horizontal Situation / Tactical Situation Display (HSD/TSD) across square MFDs and the
    /// 6x8-inch portrait Center Pedestal Display (Tall_MFD).
    /// </summary>
    internal static class ViperHsdLogic
    {
        internal static readonly float[] RangeScalesMeters = new float[] { 10000f, 20000f, 40000f, 80000f, 120000f };

        internal static bool ProjectWorldToHsd(
            Vector3 ownPos,
            Vector3 ownForwardHoriz,
            Vector3 targetPos,
            float rangeMeters,
            float halfWidth,
            float halfHeight,
            float ownshipYOffset,
            out Vector2 uiPos)
        {
            return ProjectWorldToHsd(ownPos, ownForwardHoriz, targetPos, rangeMeters, halfWidth, halfWidth, halfHeight, ownshipYOffset, out uiPos);
        }

        internal static bool ProjectWorldToHsd(
            Vector3 ownPos,
            Vector3 ownForwardHoriz,
            Vector3 targetPos,
            float rangeMeters,
            float outerRingRadius,
            float halfWidth,
            float halfHeight,
            float ownshipYOffset,
            out Vector2 uiPos)
        {
            Vector3 fwd = new Vector3(ownForwardHoriz.x, 0f, ownForwardHoriz.z);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            fwd.Normalize();
            Vector3 right = new Vector3(fwd.z, 0f, -fwd.x);

            Vector3 delta = targetPos - ownPos;
            float dx = Vector3.Dot(delta, right);
            float dz = Vector3.Dot(delta, fwd);

            float radius = Mathf.Max(1f, outerRingRadius);
            float scale = radius / Mathf.Max(rangeMeters, 1000f);
            float ux = dx * scale;
            float uy = ownshipYOffset + dz * scale;

            uiPos = new Vector2(ux, uy);
            return Mathf.Abs(ux) <= halfWidth + 1.0f && Mathf.Abs(uy) <= halfHeight + 1.0f;
        }

        internal static bool PassesFilter(HsdFilterMode filter, bool isAirOrMissile, bool isSurface)
        {
            if (filter == HsdFilterMode.AirOnly) return isAirOrMissile;
            if (filter == HsdFilterMode.GroundAndSam) return isSurface;
            return true;
        }

        /// <summary>
        /// Resolves display sensor source tag using Block 70/72 fidelity precedence:
        /// active own-ship APG-83 AESA &gt; Sniper XR TGP optical lock &gt; passive Legion Pod IRST21
        /// &gt; Link-16 offboard &gt; Viper Shield DRWR &gt; RWR &gt; GPS.
        /// </summary>
        internal static string FormatSourceTag(
            TacticalSituationController.DataSources src,
            bool hasActiveOwnRadar,
            bool hasTgpOpticalLock,
            bool isIrstPassive,
            bool isLocal)
        {
            if (hasActiveOwnRadar) return "AESA";
            if (hasTgpOpticalLock) return "TGP";
            if (isLocal && src == TacticalSituationController.DataSources.Radar) return "AESA";
            if (isIrstPassive) return "IRST";
            if (!isLocal) return "L16";
            switch (src)
            {
                case TacticalSituationController.DataSources.Radar: return "AESA";
                case TacticalSituationController.DataSources.Optical: return "TGP";
                case TacticalSituationController.DataSources.RWRTriangulated: return "DRWR";
                case TacticalSituationController.DataSources.RWR: return "RWR";
                case TacticalSituationController.DataSources.GPS: return "GPS";
                default: return "FUS";
            }
        }

        /// <summary>
        /// Projects a 3D world target onto VTOL VR's optical-infinity collimated HUD / JHMCS sphere
        /// centered on VRHead.position (matching HUDRadarLock.LateUpdate).
        /// When isMasked is true (HMCS off), directions outside maxMaskedAngleDeg clamp to the HUD
        /// glass edge and blink at blinkRateHz; when unmasked (HMCS on), cues track full 360 deg.
        /// </summary>
        internal static bool ComputeCollimatedCuePose(
            Vector3 headPos,
            Vector3 targetPos,
            Vector3 hudForward,
            float depth,
            bool isMasked,
            float maxMaskedAngleDeg,
            float timeSeconds,
            float blinkRateHz,
            out Vector3 cuePos,
            out Vector3 cueDir,
            out bool isClamped,
            out bool isVisible)
        {
            cuePos = Vector3.zero;
            cueDir = Vector3.forward;
            isClamped = false;
            isVisible = false;

            Vector3 toTgt = targetPos - headPos;
            float distSqr = toTgt.sqrMagnitude;
            if (distSqr < 2500f || depth <= 1f)
                return false;

            Vector3 dir = toTgt / Mathf.Sqrt(distSqr);
            Vector3 fwd = hudForward.sqrMagnitude > 1e-6f ? hudForward.normalized : Vector3.forward;

            isVisible = true;
            if (isMasked && maxMaskedAngleDeg > 0.1f)
            {
                float dot = Mathf.Clamp(Vector3.Dot(fwd, dir), -1f, 1f);
                float offAngleDeg = Mathf.Acos(dot) * Mathf.Rad2Deg;
                if (offAngleDeg > maxMaskedAngleDeg)
                {
                    isClamped = true;
                    Vector3 tangent = dir - fwd * dot;
                    float tMag = tangent.magnitude;
                    if (tMag > 1e-5f)
                    {
                        tangent /= tMag;
                        float clampRad = maxMaskedAngleDeg * Mathf.Deg2Rad;
                        dir = (fwd * Mathf.Cos(clampRad) + tangent * Mathf.Sin(clampRad)).normalized;
                    }
                    else
                    {
                        dir = fwd;
                    }
                    if (blinkRateHz > 0f)
                        isVisible = (Mathf.RoundToInt(timeSeconds * blinkRateHz) % 2) == 0;
                }
            }

            cueDir = dir;
            cuePos = headPos + dir * depth;
            return true;
        }

        /// <summary>
        /// Pure decision logic for ARAD -> TSD selection synchronization:
        /// - Selecting an emitter on ARAD promotes it to the unified TSD selection whenever TSC tracks it
        ///   (direct or parent actor), or clears a stale conflicting TSD emitter so HPEquipARML never
        ///   silently overrides the pilot's ARAD pick.
        /// - Deselecting on ARAD clears TSD only when TSD still points at that same emitter.
        /// </summary>
        internal static AradTsdSyncAction ComputeAradToTsdAction(
            bool isAradSelect,
            bool aradActorExistsInTsc,
            bool tsdMatchesAradActor,
            bool tsdHasAnySelection)
        {
            if (isAradSelect)
            {
                if (tsdMatchesAradActor) return AradTsdSyncAction.None;
                if (aradActorExistsInTsc) return AradTsdSyncAction.SelectTarget;
                return tsdHasAnySelection ? AradTsdSyncAction.ClearTarget : AradTsdSyncAction.None;
            }
            return tsdMatchesAradActor ? AradTsdSyncAction.ClearTarget : AradTsdSyncAction.None;
        }

        /// <summary>
        /// Pure decision logic for TSD -> ARAD selection synchronization:
        /// - Selecting an emitting radar on TSD mirrors the selection onto ARAD.
        /// - Selecting a non-emitting target on TSD leaves an unrelated ARAD target untouched.
        /// - Clearing TSD clears ARAD only if ARAD still points at that same previously-synced emitter.
        /// </summary>
        internal static AradTsdSyncAction ComputeTsdToAradAction(
            bool isTsdSelect,
            bool tsdActorIsActiveRwrEmitter,
            bool aradMatchesTsdActor)
        {
            if (isTsdSelect)
            {
                if (!tsdActorIsActiveRwrEmitter || aradMatchesTsdActor) return AradTsdSyncAction.None;
                return AradTsdSyncAction.SelectTarget;
            }
            return aradMatchesTsdActor ? AradTsdSyncAction.ClearTarget : AradTsdSyncAction.None;
        }

        internal static bool AreActorsRelated(Actor a, Actor b)
        {
            if (a == null || b == null) return false;
            if (a == b) return true;
            if (a.parentActor != null && a.parentActor == b) return true;
            if (b.parentActor != null && b.parentActor == a) return true;
            if (a.parentActor != null && b.parentActor != null && a.parentActor == b.parentActor) return true;
            return false;
        }

        internal static string FormatCompactRange(float distMeters, MeasurementManager.DistanceModes mode, out string unitSuffix)
        {
            float d = Mathf.Max(0f, distMeters);
            float val;
            if (mode == MeasurementManager.DistanceModes.Meters)
            {
                val = d / 1000f;
                unitSuffix = "KM";
            }
            else if (mode == MeasurementManager.DistanceModes.Miles)
            {
                val = d / 1609.344f;
                unitSuffix = "MI";
            }
            else
            {
                val = d / 1852f;
                unitSuffix = "NM";
            }

            if (val < 9.95f)
                return Mathf.Max(0.1f, val).ToString("0.0");
            return Mathf.RoundToInt(val).ToString();
        }

        internal static string FormatCompactSourceCode(string srcTag)
        {
            if (string.IsNullOrEmpty(srcTag)) return "T";
            switch (srcTag.ToUpperInvariant())
            {
                case "AESA": return "A";
                case "IRST": return "I";
                case "TGP": return "T";
                case "L16": return "L";
                case "DRWR":
                case "RWR": return "R";
                case "FRND": return "F";
                case "GPS": return "G";
                default: return srcTag.Substring(0, 1).ToUpperInvariant();
            }
        }

        /// <summary>
        /// Right-margin fixed HUD data block readout (real F-16C/D Block 70 layout below altitude box),
        /// e.g. "AESA 21NM" or "IRST 4.2NM".
        /// </summary>
        internal static string FormatHudRightBlockText(string srcTag, float distMeters, MeasurementManager.DistanceModes mode)
        {
            string unit;
            string rng = FormatCompactRange(distMeters, mode, out unit);
            string src = string.IsNullOrEmpty(srcTag) ? "TSD" : srcTag.ToUpperInvariant();
            return src + " " + rng + unit;
        }

        /// <summary>
        /// Compact Option-2 micro-tag shown tucked beneath the diamond ONLY when viewing off-boresight
        /// outside the HUD combiner glass in JHMCS, e.g. "A 21" or "I 4.2".
        /// </summary>
        internal static string FormatOffBoresightMicroTag(string srcTag, float distMeters, MeasurementManager.DistanceModes mode)
        {
            string unit;
            string rng = FormatCompactRange(distMeters, mode, out unit);
            return FormatCompactSourceCode(srcTag) + " " + rng;
        }

        /// <summary>
        /// Returns true only when JHMCS visor is active (unmasked) and the cue direction lies outside
        /// the HUD combiner glass half-angle. Inside the HUD glass the diamond stays completely clean
        /// because the fixed right-margin HUD block displays full source + range.
        /// </summary>
        internal static bool IsTargetOffHudBoresight(Vector3 cueDir, Vector3 hudForward, bool isMasked, float hudHalfAngleDeg)
        {
            if (isMasked) return false;
            if (cueDir.sqrMagnitude < 1e-6f || hudForward.sqrMagnitude < 1e-6f) return false;
            float limit = hudHalfAngleDeg > 1f ? hudHalfAngleDeg : 11.5f;
            return Vector3.Angle(hudForward.normalized, cueDir.normalized) > limit;
        }
    }

    /// <summary>
    /// Fused Block 70/72 Horizontal Situation / Tactical Situation Display (TSD) + Sensor Fusion:
    /// - Dynamically binds Sniper XR / Litening OpticalTargeter to TacticalSituationController so TGP
    ///   targets fuse into the common tactical picture.
    /// - Installs a native MFDPage ("tsd") accessible on MFDHome -> T2 across all 3 MFDs (MFD1, MFD2,
    ///   and Tall_MFD CPD), expanding vertically on Tall_MFD to utilize the 6x8" portrait screen.
    /// - Correlates APG-83 A/A, APG-83 interleaved SAR/GMTI, Viper Shield DRWR, Legion Pod IRST21,
    ///   Sniper XR TGP SPI, GPS targets, and Link-16 datalink tracks.
    /// - Supports full SOI thumbstick cursor + snap selection, rapid hostile cycling (DESIG),
    ///   STT radar lock (LOCK), Viper Shield target jam (JAM), Sniper XR auto-slew (TGP),
    ///   and GPS target handoff (GPS-S).
    /// - Projects a collimated JHMCS II HUD target diamond for the selected TSD/IRST track.
    /// </summary>
    internal static class ViperHsdTsdPatch
    {
        internal static void ApplyToSpawnedF16(PlayerVehicleSetup pvs)
        {
            if (pvs == null || pvs.gameObject == null || !F16VehicleUtil.IsF16GameObject(pvs.gameObject))
                return;

            var ctrl = pvs.gameObject.GetComponent<ViperHsdTsdController>();
            if (ctrl == null)
                ctrl = pvs.gameObject.AddComponent<ViperHsdTsdController>();
            ctrl.InitializeForVehicle(pvs.gameObject);
        }

        public static void Cleanup()
        {
            foreach (var c in Resources.FindObjectsOfTypeAll<ViperHsdTsdController>())
            {
                if (c != null)
                {
                    c.Shutdown();
                    UnityEngine.Object.Destroy(c);
                }
            }
        }
    }

    internal sealed class ViperHsdTsdController : MonoBehaviour
    {
        private const int InitialTrackIcons = 48;
        private const int MaxPooledGpsIcons = 16;
        private const float CompactOsbFontScale = 0.67f;
        private const float CompactOsbBgHeightScale = 0.72f;

        private static readonly FieldInfo FiMfdButtonComps =
            typeof(MFD).GetField("buttonComps", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly Type MfdButtonCompType =
            typeof(MFD).GetNestedType("MFDButtonComp", BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo FiCompText =
            MfdButtonCompType != null ? MfdButtonCompType.GetField("text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) : null;
        private static readonly FieldInfo FiCompSizeFitter =
            MfdButtonCompType != null ? MfdButtonCompType.GetField("sizeFitter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) : null;
        private static readonly FieldInfo FiCompBgImage =
            MfdButtonCompType != null ? MfdButtonCompType.GetField("bgImage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) : null;

        private struct SavedOsbVisual
        {
            internal Text Label;
            internal ContentSizeFitter SizeFitter;
            internal Image BgImage;
            internal int OrigFontSize;
            internal float OrigBgHeight;
            internal bool Repositioned;
            internal TextAnchor OrigAlignment;
            internal Vector3 OrigLabelLocalPos;
            internal Vector3 OrigBgLocalPos;
            internal GameObject StemObj;
            internal bool OrigStemActive;
        }

        private sealed class TrackIconSlot
        {
            internal GameObject Root;
            internal RectTransform Rt;
            internal Image Icon;
            internal Text Label;
            internal RectTransform VelLine;
            internal int TscIdx;
            internal Vector2 UiPos;
        }

        // SAR can fill the initial pool before the first airborne track arrives.
        // Reuse the high-water mark, but only draw and hit-test this refresh's slots.
        private sealed class TrackIconPool
        {
            private readonly List<TrackIconSlot> slots = new List<TrackIconSlot>(InitialTrackIcons);
            internal int Count { get; private set; }
            internal TrackIconSlot this[int index] => slots[index];

            internal void BeginFrame() => Count = 0;

            internal TrackIconSlot AddSlot()
            {
                var slot = new TrackIconSlot();
                slots.Add(slot);
                return slot;
            }

            internal TrackIconSlot Assign(int tscIdx, Vector2 uiPos)
            {
                TrackIconSlot slot = Count == slots.Count ? AddSlot() : slots[Count];
                Count++;
                slot.TscIdx = tscIdx;
                slot.UiPos = uiPos;
                return slot;
            }

            internal int Pick(Vector2 cursor)
            {
                int bestIdx = -1;
                float bestDistSqr = 9f * 9f;
                for (int i = 0; i < Count; i++)
                {
                    TrackIconSlot slot = slots[i];
                    if (slot.TscIdx < 0) continue;
                    float dSqr = (slot.UiPos - cursor).sqrMagnitude;
                    if (dSqr < bestDistSqr)
                    {
                        bestDistSqr = dSqr;
                        bestIdx = slot.TscIdx;
                    }
                }
                return bestIdx;
            }

            internal void Clear()
            {
                slots.Clear();
                Count = 0;
            }
        }

        private bool initStarted;
        private bool initialized;
        private bool shutdown;

        private Actor myActor;
        private WeaponManager wm;
        private TacticalSituationController tsc;
        private MFDRadarUI radarUI;
        private MFDAntiRadarAttackDisplay arad;
        private Actor lastTscSelectedActor;
        internal static bool IsSyncingAradTsd;
        private static readonly FieldInfo aradContactObjectsField = typeof(MFDAntiRadarAttackDisplay).GetField("contactObjects", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo aradSelectTargetMethod = typeof(MFDAntiRadarAttackDisplay).GetMethod("SelectTarget", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(ModuleRWR.RWRContact), typeof(bool) }, null);
        private static readonly MethodInfo aradDeselectTargetMethod = typeof(MFDAntiRadarAttackDisplay).GetMethod("DeselectTarget", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null);
        private TargetingMFDPage tgpPage;
        private MeasurementManager measurements;
        private F16Apg83Controller apg83;
        private ViperShieldController viperShield;
        private F16IrstController irst;

        private F16RegisteredMfdPage registeredTsdPage;
        private MFDPage tsdPage;
        private RectTransform pageRt;
        private RectTransform scopeClipRt;
        private RectTransform ownshipRt;
        private RectTransform ringInnerRt, ringOuterRt;
        private Image ringOuterImg;
        private Text ringInnerLbl, ringOuterLbl;
        private RectTransform radarConeLeftRt, radarConeRightRt;
        private RectTransform cursorRt;
        private RectTransform selectedRingRt;
        private RectTransform tgpSpiRt;
        private Text topStatusText;
        private Text bottomInfoText;

        private F16PageButton centerBtn, sarBtn, irstBtn, lockBtn, jamBtn;
        private F16PageButton rPlusBtn, rMinusBtn, desigBtn, clrBtn, soiBtn;
        private F16PageButton tgpBtn, gpsBtn, filtBtn, declBtn;

        // State
        private int rangeIdx = 2; // default 40 km
        private bool depressedCenter = true;
        private HsdFilterMode filterMode = HsdFilterMode.All;
        private bool declutter;
        private Vector2 cursorPos = Vector2.zero;
        private Vector3 pendingAxis = Vector3.zero;
        private bool hasAxisInput;
        private float gpsFlashUntil = -1f;
        private float nextRefreshTime;
        private MFD lastHostMfd;
        private MFD compactOsbHostMfd;
        private readonly List<SavedOsbVisual> savedOsbVisuals = new List<SavedOsbVisual>(20);
        private float activeHalfW = 38.5f;
        private float activeHalfH = 38.0f;
        private float activeOwnY = -12.0f;
        private float activeOuterR = 43.0f;

        // Pooled UI slots & textures
        private readonly TrackIconPool trackPool = new TrackIconPool();
        private readonly List<RectTransform> gpsPool = new List<RectTransform>(MaxPooledGpsIcons);
        private readonly List<Text> gpsLabels = new List<Text>(MaxPooledGpsIcons);
        private readonly List<int> hostileCycleOrder = new List<int>();
        private Texture2D ringTex, outerArcTex, ownshipTex, chevronTex, squareTex, diamondTex, circleTex;
        private Sprite ringSprite, outerArcSprite, ownshipSprite, chevronSprite, squareSprite, diamondSprite, circleSprite;

        // Collimated HUD / JHMCS II 3D optical-infinity reticle for selected TSD track
        private static readonly FieldInfo FiHudRadarLockDepth =
            AccessTools.Field(typeof(HUDRadarLock), "depth");
        private static readonly FieldInfo FiHudRadarLockMask =
            AccessTools.Field(typeof(HUDRadarLock), "hudMask");
        private static readonly FieldInfo FiRadarUiContacts =
            AccessTools.Field(typeof(MFDRadarUI), "contacts");

        private HUDRadarLock hudRadarLock;
        private CollimatedHUDUI collHudUi;
        private HUDMaskToggler hudMaskToggler;
        private GameObject hudCueRoot;
        private GameObject hudCueHostileObj;
        private GameObject hudCueFriendlyObj;
        private Text hudCueText;
        private GameObject hudTargetDataRoot;
        private Text hudTargetDataText;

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
                SetupHsd(f16Root, localTf);
            }
            catch (Exception ex)
            {
                Main.LogError("Error initializing Block 70 Fused HSD/TSD: " + ex);
                Shutdown();
                Destroy(this);
            }
        }

        private void SetupHsd(GameObject f16Root, Transform localTf)
        {
            myActor = f16Root.GetComponent<Actor>();
            wm = f16Root.GetComponent<WeaponManager>();
            tsc = localTf.GetComponentInChildren<TacticalSituationController>(true);
            radarUI = localTf.GetComponentInChildren<MFDRadarUI>(true);
            tgpPage = localTf.GetComponentInChildren<TargetingMFDPage>(true);
            measurements = f16Root.GetComponentInChildren<MeasurementManager>(true);
            apg83 = f16Root.GetComponent<F16Apg83Controller>();
            viperShield = f16Root.GetComponent<ViperShieldController>();
            irst = f16Root.GetComponent<F16IrstController>();

            if (tsc == null)
                return;

            // Wire Sniper XR / TGP into TacticalSituationController dynamically for optical sensor fusion
            SyncOpticalTargeterToTsc();
            arad = (wm != null && wm.arad != null)
                ? wm.arad
                : localTf.GetComponentInChildren<MFDAntiRadarAttackDisplay>(true);
            tsc.OnUnitSelected += OnTscUnitSelected;
            tsc.OnUnitDeselected += OnTscUnitDeselected;
            if (wm != null)
            {
                wm.OnWeaponEquipped += OnWeaponInventoryChanged;
                wm.OnWeaponUnequipped += OnWeaponInventoryChanged;
            }

            BuildSprites();
            BuildTsdMfdPage(localTf);
            BuildJhmcsCue(localTf);

            initialized = true;
            Main.Log("Block 70/72 Fused HSD/TSD initialized on MFDHome -> T2 (Tall_MFD 6x8 CPD aware + JHMCS cueing + Sniper/SAR/IRST/DRWR/L16 fusion).");
        }

        private void OnWeaponInventoryChanged(HPEquippable _)
        {
            SyncOpticalTargeterToTsc();
            RefreshButtonLabels();
        }

        private void OnTscUnitSelected(TacticalSituationController.TSTargetInfo info)
        {
            TacticalSituationController.TSActorTargetInfo actorInfo = info as TacticalSituationController.TSActorTargetInfo;
            Actor selected = actorInfo != null ? actorInfo.actor : null;
            lastTscSelectedActor = selected;
            if (IsSyncingAradTsd || selected == null)
                return;
            SyncTsdSelectionToArad(arad, selected);
        }

        private void OnTscUnitDeselected()
        {
            Actor prev = lastTscSelectedActor;
            lastTscSelectedActor = null;
            if (IsSyncingAradTsd || prev == null || arad == null)
                return;
            bool aradMatches = ViperHsdLogic.AreActorsRelated(arad.selectedActor, prev);
            if (ViperHsdLogic.ComputeTsdToAradAction(false, false, aradMatches) == AradTsdSyncAction.ClearTarget && aradDeselectTargetMethod != null)
            {
                IsSyncingAradTsd = true;
                try { aradDeselectTargetMethod.Invoke(arad, new object[] { false }); }
                finally { IsSyncingAradTsd = false; }
            }
        }

        internal static void SyncTsdSelectionToArad(MFDAntiRadarAttackDisplay aradDisplay, Actor tsdActor)
        {
            if (IsSyncingAradTsd || aradDisplay == null || tsdActor == null)
                return;
            ModuleRWR rwr = aradDisplay.rwr;
            if (rwr == null || rwr.contacts == null)
                return;

            ModuleRWR.RWRContact matched = null;
            for (int i = 0; i < rwr.contacts.Length; i++)
            {
                ModuleRWR.RWRContact c = rwr.contacts[i];
                if (c != null && c.active && c.radarActor != null && ViperHsdLogic.AreActorsRelated(c.radarActor, tsdActor))
                {
                    matched = c;
                    break;
                }
            }

            bool aradMatches = matched != null && ViperHsdLogic.AreActorsRelated(aradDisplay.selectedActor, matched.radarActor);
            if (ViperHsdLogic.ComputeTsdToAradAction(true, matched != null, aradMatches) != AradTsdSyncAction.SelectTarget)
                return;

            Text[] contacts = aradContactObjectsField != null ? aradContactObjectsField.GetValue(aradDisplay) as Text[] : null;
            if (aradSelectTargetMethod == null || contacts == null || matched.contactIndex < 0 || matched.contactIndex >= contacts.Length)
                return;

            IsSyncingAradTsd = true;
            try
            {
                aradSelectTargetMethod.Invoke(aradDisplay, new object[] { matched, false });
            }
            finally
            {
                IsSyncingAradTsd = false;
            }
        }

        internal static void SyncAradSelectionToTsd(MFDAntiRadarAttackDisplay aradDisplay, bool isSelect, Actor actor)
        {
            if (IsSyncingAradTsd || aradDisplay == null || aradDisplay.wm == null)
                return;
            if (!F16VehicleUtil.IsF16GameObject(aradDisplay.wm.gameObject))
                return;
            TacticalSituationController t = aradDisplay.wm.tsc;
            if (t == null || actor == null)
                return;

            Actor curTsd = t.GetCurrentSelectionActor();
            bool tsdMatches = ViperHsdLogic.AreActorsRelated(curTsd, actor);

            Actor tscActorToSelect = null;
            if (isSelect)
            {
                if (t.GetActorInfo(actor) != null)
                    tscActorToSelect = actor;
                else if (actor.parentActor != null && t.GetActorInfo(actor.parentActor) != null)
                    tscActorToSelect = actor.parentActor;
            }

            AradTsdSyncAction action = ViperHsdLogic.ComputeAradToTsdAction(
                isSelect,
                tscActorToSelect != null,
                tsdMatches,
                curTsd != null);

            if (action == AradTsdSyncAction.None)
                return;

            IsSyncingAradTsd = true;
            try
            {
                if (action == AradTsdSyncAction.SelectTarget && tscActorToSelect != null)
                    t.SelectUnit(tscActorToSelect);
                else if (action == AradTsdSyncAction.ClearTarget)
                    t.Deselect();
            }
            finally
            {
                IsSyncingAradTsd = false;
            }
        }

        private void SyncOpticalTargeterToTsc()
        {
            if (tsc == null || wm == null) return;
            if (wm.opticalTargeter != null)
            {
                tsc.opticalTargeter = wm.opticalTargeter;
                return;
            }
            int count = wm.equipCount;
            for (int i = 0; i < count; i++)
            {
                HPEquipOpticalTargeter eq = wm.GetEquip(i) as HPEquipOpticalTargeter;
                if (eq != null && eq.targeter != null)
                {
                    tsc.opticalTargeter = eq.targeter;
                    return;
                }
            }
        }

        private void BuildSprites()
        {
            ringTex = MakeCompassRingTexture(256, 121.5f, 124.0f, 180f);
            ringSprite = Sprite.Create(ringTex, new Rect(0, 0, 256, 256), new Vector2(0.5f, 0.5f), 100f);

            outerArcTex = MakeCompassRingTexture(256, 121.5f, 124.0f, 60.5f);
            outerArcSprite = Sprite.Create(outerArcTex, new Rect(0, 0, 256, 256), new Vector2(0.5f, 0.5f), 100f);

            ownshipTex = MakeOwnshipTexture(64);
            ownshipSprite = Sprite.Create(ownshipTex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 100f);

            chevronTex = MakeChevronTexture(64);
            chevronSprite = Sprite.Create(chevronTex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 100f);

            squareTex = MakeSquareTexture(64);
            squareSprite = Sprite.Create(squareTex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 100f);

            diamondTex = MakeDiamondTexture(64);
            diamondSprite = Sprite.Create(diamondTex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 100f);

            circleTex = MakeRingTexture(64, 21f, 26f);
            circleSprite = Sprite.Create(circleTex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 100f);
        }

        private void BuildTsdMfdPage(Transform localTf)
        {
            MFDManager mgr = F16VehicleUtil.FindPrimaryMfdManager(localTf);
            if (mgr == null) return;

            Font font = F16VehicleUtil.FindCockpitFont(localTf);
            int uiLayer = mgr.gameObject.layer;

            GameObject pageGo = new GameObject("F16_Block70_TSDPage", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            pageGo.layer = uiLayer;
            pageGo.transform.SetParent(mgr.transform, false);
            pageGo.SetActive(false);

            pageRt = pageGo.GetComponent<RectTransform>();
            pageRt.anchorMin = new Vector2(0.5f, 0.5f);
            pageRt.anchorMax = new Vector2(0.5f, 0.5f);
            pageRt.pivot = new Vector2(0.5f, 0.5f);
            pageRt.localPosition = Vector3.zero;
            pageRt.localRotation = Quaternion.identity;
            pageRt.localScale = Vector3.one;
            pageRt.sizeDelta = new Vector2(100f, 100f);

            Image bg = pageGo.GetComponent<Image>();
            bg.color = Color.black;
            bg.raycastTarget = false;

            // Clipped tactical scope viewport expanded into margins freed by compact TSD OSB labels
            // and flush bottom-row B2/B4 labels (77x76 centered at y=+2.5 -> x=[-38.5..+38.5], y=[-35.5..+40.5]).
            GameObject clipGo = new GameObject("HsdViewport", typeof(RectTransform), typeof(RectMask2D));
            clipGo.layer = uiLayer;
            scopeClipRt = clipGo.GetComponent<RectTransform>();
            scopeClipRt.SetParent(pageRt, false);
            scopeClipRt.sizeDelta = new Vector2(77f, 76f);
            scopeClipRt.anchoredPosition = new Vector2(0f, 2.5f);
            scopeClipRt.localPosition = new Vector3(0f, 2.5f, 0f);

            // Range rings & APG-83 scan cone lines (crisp hairline 256px ring texture)
            ringOuterRt = CreateIconObj(scopeClipRt, "OuterRing", outerArcSprite, new Color(0.22f, 0.72f, 0.42f, 0.55f), new Vector2(78f, 78f));
            ringOuterImg = ringOuterRt.GetComponent<Image>();
            ringInnerRt = CreateIconObj(scopeClipRt, "InnerRing", ringSprite, new Color(0.22f, 0.72f, 0.42f, 0.40f), new Vector2(39f, 39f));

            ringInnerLbl = CreateSmallText(scopeClipRt, "InnerRngLbl", new Vector2(0f, 8f), new Vector2(18f, 4f), font, 2.3f, new Color(0.28f, 0.85f, 0.48f, 0.75f));
            ringOuterLbl = CreateSmallText(scopeClipRt, "OuterRngLbl", new Vector2(0f, 26f), new Vector2(18f, 4f), font, 2.3f, new Color(0.28f, 0.85f, 0.48f, 0.75f));

            radarConeLeftRt = CreateBarObj(scopeClipRt, "ScanConeL", new Color(0.20f, 0.88f, 0.48f, 0.24f), new Vector2(0.38f, 48f));
            radarConeLeftRt.pivot = new Vector2(0.5f, 0f);
            radarConeLeftRt.localEulerAngles = new Vector3(0f, 0f, 60f);

            radarConeRightRt = CreateBarObj(scopeClipRt, "ScanConeR", new Color(0.20f, 0.88f, 0.48f, 0.24f), new Vector2(0.38f, 48f));
            radarConeRightRt.pivot = new Vector2(0.5f, 0f);
            radarConeRightRt.localEulerAngles = new Vector3(0f, 0f, -60f);

            // Dedicated F-16 ownship silhouette (distinct from hostile chevrons)
            ownshipRt = CreateIconObj(scopeClipRt, "Ownship", ownshipSprite, new Color(0.75f, 1.0f, 0.88f, 0.98f), new Vector2(5.2f, 5.2f));

            // TGP SPI indicator
            tgpSpiRt = CreateIconObj(scopeClipRt, "TgpSpi", squareSprite, new Color(0.20f, 1.0f, 0.95f, 0.95f), new Vector2(4.6f, 4.6f));
            tgpSpiRt.gameObject.SetActive(false);

            // Pre-allocate GPS target markers
            for (int i = 0; i < MaxPooledGpsIcons; i++)
            {
                RectTransform grt = CreateIconObj(scopeClipRt, "Gps_" + i, diamondSprite, new Color(0.30f, 1.0f, 0.45f, 0.85f), new Vector2(4.0f, 4.0f));
                Text glbl = CreateSmallText(grt, "Lbl", new Vector2(0f, -3.4f), new Vector2(20f, 5f), font, 2.6f, new Color(0.35f, 1.0f, 0.50f, 0.9f));
                grt.gameObject.SetActive(false);
                gpsPool.Add(grt);
                gpsLabels.Add(glbl);
            }

            for (int i = 0; i < InitialTrackIcons; i++)
                BuildTrackIcon(trackPool.AddSlot(), i, font);

            // Selection highlight & SOI cursor
            selectedRingRt = CreateIconObj(scopeClipRt, "SelectedBox", squareSprite, new Color(1.0f, 1.0f, 0.25f, 1f), new Vector2(7.0f, 7.0f));
            selectedRingRt.gameObject.SetActive(false);

            cursorRt = CreateIconObj(scopeClipRt, "Cursor", diamondSprite, new Color(0.95f, 1.0f, 0.95f, 0.95f), new Vector2(3.8f, 3.8f));
            cursorRt.anchoredPosition = Vector2.zero;

            // Top status bar sits cleanly between compact T1 (HOME) and T5 (SOI);
            // Bottom info bar sits at y = -38.8 — cleanly ABOVE flush bottom row B1..B4 (y = -44.3).
            topStatusText = CreateSmallText(pageRt, "TopBar", new Vector2(0f, 44.2f), new Vector2(68f, 5.0f), font, 2.55f, new Color(0.35f, 1.0f, 0.55f, 1f));
            bottomInfoText = CreateSmallText(pageRt, "BottomBar", new Vector2(0f, -38.8f), new Vector2(72f, 5.0f), font, 2.55f, new Color(1.0f, 0.95f, 0.45f, 1f));

            // Configure MFDPage + SOI input hooks
            tsdPage = F16VehicleUtil.CreateRuntimeMfdPage(pageGo, "tsd", true);
            tsdPage.OnInputAxis.AddListener(OnTsdInputAxis);
            tsdPage.OnInputAxisReleased.AddListener(OnTsdInputAxisReleased);
            tsdPage.OnInputButtonDown.AddListener(OnTsdCursorClick);
            tsdPage.OnActivatePage.AddListener(OnTsdActivated);
            tsdPage.OnDeactivatePage.AddListener(OnTsdDeactivated);

            centerBtn = MakeBtn(tsdPage, MFD.MFDButtons.L1, depressedCenter ? "DEP" : "CNTR", "Toggle Depressed / Centered HSD", ToggleCenterMode);
            sarBtn = MakeBtn(tsdPage, MFD.MFDButtons.L2, "SAR*", "Toggle Interleaved APG-83 SAR/GMTI", ToggleSar);
            irstBtn = MakeBtn(tsdPage, MFD.MFDButtons.L3, "IRST", "Toggle Legion Pod IRST21 Passive Scan", ToggleIrst);
            lockBtn = MakeBtn(tsdPage, MFD.MFDButtons.L4, "LOCK", "Command APG-83 STT Lock on Selected Track", LockSelectedTrack);
            jamBtn = MakeBtn(tsdPage, MFD.MFDButtons.L5, "JAM", "Assign Selected Track to Viper Shield EW", JamSelectedTrack);

            rPlusBtn = MakeBtn(tsdPage, MFD.MFDButtons.R2, "R+", "Increase HSD Range Scale", RangeUp);
            rMinusBtn = MakeBtn(tsdPage, MFD.MFDButtons.R3, "R-", "Decrease HSD Range Scale", RangeDown);
            desigBtn = MakeBtn(tsdPage, MFD.MFDButtons.R4, "DESIG", "Cycle Next Hostile Track", CycleNextHostile);
            clrBtn = MakeBtn(tsdPage, MFD.MFDButtons.R5, "CLR", "Deselect Current Track", ClearSelection);
            soiBtn = MakeBtn(tsdPage, MFD.MFDButtons.T5, "SOI", "Toggle Sensor of Interest", ToggleSoi);

            tgpBtn = MakeBtn(tsdPage, MFD.MFDButtons.B1, "TGP", "Slew Sniper XR TGP to Selected Track", SlewTgpToSelected);
            gpsBtn = MakeBtn(tsdPage, MFD.MFDButtons.B2, "GPS-S", "Send Selected Track to GPS Targets", SendSelectedToGps);
            filtBtn = MakeBtn(tsdPage, MFD.MFDButtons.B3, "ALL", "Filter Tracks (ALL / AIR / GND)", CycleFilter);
            declBtn = MakeBtn(tsdPage, MFD.MFDButtons.B4, "DECL", "Toggle HSD Declutter", ToggleDeclutter);

            registeredTsdPage = new F16RegisteredMfdPage(mgr, tsdPage, MFD.MFDButtons.T2, "TSD", "Block 70 Fused HSD / Tactical Situation Display");
            RefreshButtonLabels();
        }

        private void BuildTrackIcon(TrackIconSlot slot, int index, Font font)
        {
            slot.Root = new GameObject("Track_" + index, typeof(RectTransform));
            slot.Root.SetActive(false);
            slot.Root.layer = scopeClipRt.gameObject.layer;
            slot.Rt = slot.Root.GetComponent<RectTransform>();
            slot.Rt.SetParent(scopeClipRt, false);
            slot.Rt.sizeDelta = new Vector2(6f, 6f);
            // Slots created after page setup must still sit below the selection box and cursor.
            if (selectedRingRt != null)
                slot.Rt.SetSiblingIndex(selectedRingRt.GetSiblingIndex());

            slot.VelLine = CreateBarObj(slot.Rt, "Vel", Color.white, new Vector2(0.55f, 5f));
            slot.VelLine.pivot = new Vector2(0.5f, 0f);
            slot.VelLine.anchoredPosition = Vector2.zero;
            slot.Icon = CreateIconObj(slot.Rt, "Icon", chevronSprite, Color.white, new Vector2(5f, 5f)).GetComponent<Image>();
            slot.Label = CreateSmallText(slot.Rt, "Tag", new Vector2(0f, -4.2f), new Vector2(28f, 5f), font, 2.7f, Color.white);
        }

        private void BuildJhmcsCue(Transform localTf)
        {
            try
            {
                hudRadarLock = localTf.GetComponentInChildren<HUDRadarLock>(true);
                if (hudRadarLock == null) return;

                collHudUi = hudRadarLock.GetComponentInParent<CollimatedHUDUI>();
                hudMaskToggler = FiHudRadarLockMask != null
                    ? FiHudRadarLockMask.GetValue(hudRadarLock) as HUDMaskToggler
                    : null;
                if (hudMaskToggler == null)
                    hudMaskToggler = hudRadarLock.GetComponentInParent<HUDMaskToggler>();

                Transform cueParent = hudRadarLock.transform.parent != null
                    ? hudRadarLock.transform.parent
                    : hudRadarLock.transform;

                // Clone native HUDRadarTrackTemplate so material, stencil mask, optical infinity scale (4.18),
                // and HUD/JHMCS mask integration match HUDRadarLock pixel-for-pixel.
                if (hudRadarLock.trackTemplate != null)
                {
                    hudCueRoot = Instantiate(hudRadarLock.trackTemplate, cueParent, false);
                    hudCueRoot.name = "F16_JhmcsTsdCue";

                    HUDRadarTrackIcon trackComp = hudCueRoot.GetComponent<HUDRadarTrackIcon>();
                    if (trackComp != null)
                    {
                        hudCueText = trackComp.trackText;
                        Destroy(trackComp);
                    }

                    Transform diamTf = hudCueRoot.transform.Find("trackDiamond");
                    Transform circTf = hudCueRoot.transform.Find("trackCircle");
                    hudCueHostileObj = diamTf != null ? diamTf.gameObject : null;
                    hudCueFriendlyObj = circTf != null ? circTf.gameObject : null;
                    if (hudCueText == null)
                        hudCueText = hudCueRoot.GetComponentInChildren<Text>(true);

                    if (hudCueText != null)
                    {
                        RectTransform trt = hudCueText.rectTransform;
                        trt.anchoredPosition = new Vector2(0f, -9.2f);
                        trt.sizeDelta = new Vector2(96f, 24f);
                        trt.localScale = new Vector3(0.155f, 0.155f, 0.155f);
                        hudCueText.horizontalOverflow = HorizontalWrapMode.Overflow;
                        hudCueText.verticalOverflow = VerticalWrapMode.Overflow;
                        hudCueText.alignment = TextAnchor.UpperCenter;
                        hudCueText.gameObject.SetActive(false);
                    }
                    hudCueRoot.SetActive(false);
                    BuildHudTargetDataBlock(localTf);
                    return;
                }

                // Fallback if trackTemplate is absent: clone iconObj geometry/material on same collimated parent
                Image refImg = hudRadarLock.iconObj != null
                    ? hudRadarLock.iconObj.GetComponentInChildren<Image>(true)
                    : cueParent.GetComponentInChildren<Image>(true);
                Text refTxt = cueParent.GetComponentInChildren<Text>(true);
                Material mat = refImg != null ? refImg.material : null;
                Color hudCol = refImg != null ? refImg.color : new Color(0.18f, 1.0f, 0.30f, 0.92f);
                Font font = refTxt != null ? refTxt.font : F16VehicleUtil.FindCockpitFont(localTf);

                hudCueRoot = new GameObject("F16_JhmcsTsdCue", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                hudCueRoot.layer = cueParent.gameObject.layer;
                RectTransform cueRt = hudCueRoot.GetComponent<RectTransform>();
                cueRt.SetParent(cueParent, false);
                cueRt.sizeDelta = new Vector2(13f, 13f);
                cueRt.localScale = new Vector3(4.18f, 4.18f, 4.18f);

                Image dImg = hudCueRoot.GetComponent<Image>();
                dImg.sprite = diamondSprite;
                dImg.material = mat;
                dImg.color = hudCol;
                dImg.raycastTarget = false;

                GameObject tGo = new GameObject("CueLabel", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
                tGo.layer = cueParent.gameObject.layer;
                RectTransform trt2 = tGo.GetComponent<RectTransform>();
                trt2.SetParent(cueRt, false);
                trt2.anchoredPosition = new Vector2(0f, -9.2f);
                trt2.sizeDelta = new Vector2(96f, 24f);
                trt2.localScale = new Vector3(0.155f, 0.155f, 0.155f);
                hudCueText = tGo.GetComponent<Text>();
                hudCueText.font = font;
                hudCueText.material = mat;
                hudCueText.color = hudCol;
                hudCueText.fontSize = 24;
                hudCueText.alignment = TextAnchor.UpperCenter;
                hudCueText.horizontalOverflow = HorizontalWrapMode.Overflow;
                hudCueText.verticalOverflow = VerticalWrapMode.Overflow;
                hudCueText.raycastTarget = false;
                tGo.SetActive(false);

                hudCueRoot.SetActive(false);
                BuildHudTargetDataBlock(localTf);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Could not build JHMCS TSD cue: " + ex.Message);
            }
        }

        private void BuildHudTargetDataBlock(Transform localTf)
        {
            if (localTf == null || hudTargetDataRoot != null) return;
            try
            {
                Transform collHud = localTf.Find("HUDCanvas/GlassMask/GlassMask (1)/HudParent/CollimatedHud");
                if (collHud == null && hudRadarLock != null && hudRadarLock.transform.parent != null)
                    collHud = hudRadarLock.transform.parent;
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

                hudTargetDataRoot = new GameObject("F16_HudTargetDataBlock");
                hudTargetDataRoot.layer = collHud.gameObject.layer;
                RectTransform rt = hudTargetDataRoot.AddComponent<RectTransform>();
                rt.SetParent(collHud, false);
                // Upper-left HUD data column right-aligned cleanly below WeaponInfo/AmmoCount (-331, +181)
                // and ViperShield EW XMIT (-331, +148), safely above AirSpeed/Box top (+98) and well clear
                // of the right-hand altitude tape (AltMask2/AltLadderLine).
                rt.anchoredPosition = new Vector2(-331f, 119f);
                rt.localPosition = new Vector3(-331f, 119f, 0f);
                rt.localRotation = Quaternion.identity;
                rt.localScale = Vector3.one;
                rt.sizeDelta = new Vector2(144f, 30f);

                hudTargetDataText = hudTargetDataRoot.AddComponent<Text>();
                hudTargetDataText.font = hudFont;
                if (hudMat != null) hudTargetDataText.material = hudMat;
                hudTargetDataText.color = hudColor;
                hudTargetDataText.fontSize = 24;
                hudTargetDataText.alignment = TextAnchor.MiddleRight;
                hudTargetDataText.horizontalOverflow = HorizontalWrapMode.Overflow;
                hudTargetDataText.verticalOverflow = VerticalWrapMode.Overflow;
                hudTargetDataText.raycastTarget = false;
                hudTargetDataText.text = string.Empty;

                hudTargetDataRoot.SetActive(false);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Could not build HUD right-margin target data block: " + ex.Message);
            }
        }

        private void OnTsdActivated()
        {
            AdaptLayoutForHostMfd();
            RefreshButtonLabels();
            RefreshDisplay();
        }

        private void OnTsdDeactivated()
        {
            RestoreCompactOsbLabels();
            lastHostMfd = null;
        }

        /// <summary>
        /// Compacts OSB bezel button text (fontSize 30 -> 20) and drops staggered B2/B4 labels flush
        /// onto the bottom row (hiding their vertical stems) while TSD is displayed, restoring exact
        /// stock font sizes, positions, and stems immediately on page exit.
        /// </summary>
        private void ApplyCompactOsbLabels(MFD hostMfd)
        {
            if (hostMfd == null || FiMfdButtonComps == null || FiCompText == null) return;
            if (compactOsbHostMfd == hostMfd && savedOsbVisuals.Count > 0) return;

            RestoreCompactOsbLabels();

            var comps = FiMfdButtonComps.GetValue(hostMfd) as IDictionary;
            if (comps == null) return;

            // Sample baseline bottom-row transform and TextAnchor from B1 (or B3).
            // In f16.cal, B1/B3/B5 use TextAnchor.LowerCenter(7) while B2/B4 use TextAnchor.UpperCenter(1)
            // inside a 41.6px box (~7.8 MFD units tall) AND live under plain Transform button parents.
            // Matching BOTH localPosition.y (projected from B1 world pos) AND TextAnchor.LowerCenter eliminates
            // the full-line vertical stagger on Tall_MFD, MFD1, and MFD2.
            Text bRefLbl = null;
            object bRefComp = comps.Contains(MFD.MFDButtons.B1) ? comps[MFD.MFDButtons.B1] :
                              (comps.Contains(MFD.MFDButtons.B3) ? comps[MFD.MFDButtons.B3] : null);
            if (bRefComp != null)
                bRefLbl = FiCompText.GetValue(bRefComp) as Text;

            bool hasBottomRef = bRefLbl != null;
            TextAnchor bottomRowAlign = hasBottomRef ? bRefLbl.alignment : TextAnchor.LowerCenter;

            compactOsbHostMfd = hostMfd;
            foreach (DictionaryEntry entry in comps)
            {
                object comp = entry.Value;
                if (comp == null) continue;

                Text lbl = FiCompText.GetValue(comp) as Text;
                if (lbl == null) continue;

                ContentSizeFitter fitter = FiCompSizeFitter != null ? FiCompSizeFitter.GetValue(comp) as ContentSizeFitter : null;
                Image bg = FiCompBgImage != null ? FiCompBgImage.GetValue(comp) as Image : null;

                int origFont = lbl.fontSize;
                TextAnchor origAlign = lbl.alignment;
                float origBgH = (bg != null && bg.rectTransform != null) ? bg.rectTransform.rect.height : 0f;
                Vector3 origLblPos = lbl.transform.localPosition;
                Vector3 origBgPos = bg != null ? bg.transform.localPosition : Vector3.zero;

                bool flattenBottom = hasBottomRef && entry.Key is MFD.MFDButtons &&
                    ((MFD.MFDButtons)entry.Key == MFD.MFDButtons.B2 || (MFD.MFDButtons)entry.Key == MFD.MFDButtons.B4);
                GameObject stemObj = null;
                bool origStemActive = false;
                if (flattenBottom)
                {
                    Transform stemTf = lbl.transform.Find("Image");
                    if (stemTf == null)
                    {
                        for (int c = 0; c < lbl.transform.childCount; c++)
                        {
                            Transform ch = lbl.transform.GetChild(c);
                            if (ch.GetComponent<Image>() != null)
                            {
                                stemTf = ch;
                                break;
                            }
                        }
                    }
                    if (stemTf != null)
                    {
                        stemObj = stemTf.gameObject;
                        origStemActive = stemObj.activeSelf;
                    }
                }

                savedOsbVisuals.Add(new SavedOsbVisual
                {
                    Label = lbl,
                    SizeFitter = fitter,
                    BgImage = bg,
                    OrigFontSize = origFont,
                    OrigBgHeight = origBgH,
                    Repositioned = flattenBottom,
                    OrigAlignment = origAlign,
                    OrigLabelLocalPos = origLblPos,
                    OrigBgLocalPos = origBgPos,
                    StemObj = stemObj,
                    OrigStemActive = origStemActive
                });

                lbl.fontSize = Mathf.Max(14, Mathf.RoundToInt(origFont * CompactOsbFontScale));
                if (flattenBottom)
                    lbl.alignment = bottomRowAlign;

                if (fitter != null) fitter.SetLayoutHorizontal();
                if (bg != null && bg.rectTransform != null)
                {
                    bg.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, lbl.rectTransform.rect.width);
                    if (origBgH > 0.1f)
                        bg.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, origBgH * CompactOsbBgHeightScale);
                }

                if (flattenBottom)
                {
                    Transform parentTf = lbl.transform.parent;
                    float targetY = parentTf != null
                        ? parentTf.InverseTransformPoint(bRefLbl.transform.position).y
                        : bRefLbl.transform.localPosition.y;
                    lbl.transform.localPosition = new Vector3(origLblPos.x, targetY, origLblPos.z);
                    if (bg != null)
                        bg.transform.localPosition = new Vector3(origBgPos.x, targetY, origBgPos.z);
                    if (stemObj != null)
                        stemObj.SetActive(false);
                }
            }
        }

        private void RestoreCompactOsbLabels()
        {
            if (savedOsbVisuals.Count == 0)
            {
                compactOsbHostMfd = null;
                return;
            }

            for (int i = 0; i < savedOsbVisuals.Count; i++)
            {
                SavedOsbVisual saved = savedOsbVisuals[i];
                if (saved.Label != null)
                {
                    saved.Label.fontSize = saved.OrigFontSize;
                    if (saved.Repositioned)
                        saved.Label.alignment = saved.OrigAlignment;
                    if (saved.SizeFitter != null) saved.SizeFitter.SetLayoutHorizontal();
                    if (saved.BgImage != null && saved.BgImage.rectTransform != null)
                    {
                        saved.BgImage.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, saved.Label.rectTransform.rect.width);
                        if (saved.OrigBgHeight > 0.1f)
                            saved.BgImage.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, saved.OrigBgHeight);
                    }
                    if (saved.Repositioned)
                    {
                        saved.Label.transform.localPosition = saved.OrigLabelLocalPos;
                        if (saved.BgImage != null)
                            saved.BgImage.transform.localPosition = saved.OrigBgLocalPos;
                        if (saved.StemObj != null)
                            saved.StemObj.SetActive(saved.OrigStemActive);
                    }
                }
            }

            savedOsbVisuals.Clear();
            compactOsbHostMfd = null;
        }

        /// <summary>
        /// Adapts the HSD viewport, compacts host MFD OSB labels, and flattens staggered B2/B4 onto
        /// the bottom row while TSD is active, yielding a 75x76 tactical scope (+37% area).
        /// </summary>
        private void AdaptLayoutForHostMfd()
        {
            if (tsdPage == null || pageRt == null || scopeClipRt == null) return;
            lastHostMfd = tsdPage.mfd;
            ApplyCompactOsbLabels(lastHostMfd);

            // With compact OSBs (fontSize 30 -> 20) and flush B1..B4 on y = -44.3,
            // L/R clear +-38.3 and bottom clears y = -42.4.
            const float scopeW = 77f;
            const float scopeH = 76f;

            pageRt.anchoredPosition = Vector2.zero;
            pageRt.sizeDelta = new Vector2(100f, 100f);
            scopeClipRt.anchoredPosition = new Vector2(0f, 2.5f);
            scopeClipRt.sizeDelta = new Vector2(scopeW, scopeH);
            activeHalfW = scopeW * 0.5f;
            activeHalfH = scopeH * 0.5f;
            UpdateGeometryForCenterMode();

            if (topStatusText != null)
                topStatusText.rectTransform.anchoredPosition = new Vector2(0f, 44.2f);
            if (bottomInfoText != null)
                bottomInfoText.rectTransform.anchoredPosition = new Vector2(0f, -38.8f);

            UpdateStaticRings();
        }

        private void UpdateGeometryForCenterMode()
        {
            if (depressedCenter)
            {
                // Real F-16C/V depressed HSD inside 77x76 scope: +-60 deg outer arc (r=43.0) terminates
                // cleanly unclipped at x=+-37.2 right on the +-60 deg APG-83 scan cone tips.
                activeOwnY = -12.0f;
                activeOuterR = 43.0f;
            }
            else
            {
                // Centered HSD: full 360 deg 100% ring (r=35.5) fills glass cleanly unclipped.
                activeOwnY = 0f;
                activeOuterR = 35.5f;
            }
        }

        private void UpdateStaticRings()
        {
            if (ownshipRt != null) ownshipRt.anchoredPosition = new Vector2(0f, activeOwnY);
            if (ringOuterRt != null)
            {
                if (ringOuterImg != null)
                    ringOuterImg.sprite = depressedCenter ? outerArcSprite : ringSprite;
                ringOuterRt.anchoredPosition = new Vector2(0f, activeOwnY);
                ringOuterRt.sizeDelta = new Vector2(activeOuterR * 2f, activeOuterR * 2f);
                ringOuterRt.gameObject.SetActive(!declutter);
            }
            if (ringInnerRt != null)
            {
                ringInnerRt.anchoredPosition = new Vector2(0f, activeOwnY);
                ringInnerRt.sizeDelta = new Vector2(activeOuterR, activeOuterR);
                ringInnerRt.gameObject.SetActive(!declutter);
            }
            const float lblX = -4.8f;
            float innerR = activeOuterR * 0.5f;
            if (ringInnerLbl != null)
            {
                float inY = activeOwnY + Mathf.Sqrt(Mathf.Max(1f, innerR * innerR - lblX * lblX)) - 2.3f;
                ringInnerLbl.rectTransform.anchoredPosition = new Vector2(lblX, inY);
                ringInnerLbl.gameObject.SetActive(!declutter);
            }
            if (ringOuterLbl != null)
            {
                float outY = activeOwnY + Mathf.Sqrt(Mathf.Max(1f, activeOuterR * activeOuterR - lblX * lblX)) - 2.3f;
                ringOuterLbl.rectTransform.anchoredPosition = new Vector2(lblX, Mathf.Min(outY, activeHalfH - 2.3f));
                ringOuterLbl.gameObject.SetActive(!declutter);
            }
            bool rdrOn = apg83 != null && apg83.RadarActive;
            if (radarConeLeftRt != null)
            {
                radarConeLeftRt.anchoredPosition = new Vector2(0f, activeOwnY);
                radarConeLeftRt.sizeDelta = new Vector2(0.38f, activeOuterR);
                radarConeLeftRt.gameObject.SetActive(rdrOn && !declutter);
            }
            if (radarConeRightRt != null)
            {
                radarConeRightRt.anchoredPosition = new Vector2(0f, activeOwnY);
                radarConeRightRt.sizeDelta = new Vector2(0.38f, activeOuterR);
                radarConeRightRt.gameObject.SetActive(rdrOn && !declutter);
            }
        }

        private void OnTsdInputAxis(Vector3 axis)
        {
            pendingAxis = axis;
            hasAxisInput = true;
        }

        private void OnTsdInputAxisReleased()
        {
            pendingAxis = Vector3.zero;
            hasAxisInput = false;
        }

        private void OnTsdCursorClick()
        {
            if (tsc == null) return;
            int bestIdx = trackPool.Pick(cursorPos);

            if (bestIdx >= 0)
                tsc.SelectTarget(bestIdx);
            else
                tsc.Deselect();

            RefreshDisplay();
        }

        private void ToggleCenterMode()
        {
            depressedCenter = !depressedCenter;
            UpdateGeometryForCenterMode();
            UpdateStaticRings();
            RefreshButtonLabels();
            RefreshDisplay();
        }

        private void EnsureControllers()
        {
            if (myActor == null) return;
            if (apg83 == null) apg83 = myActor.GetComponent<F16Apg83Controller>();
            if (viperShield == null) viperShield = myActor.GetComponent<ViperShieldController>();
            if (irst == null) irst = myActor.GetComponent<F16IrstController>();
            if (tsc != null && tsc.opticalTargeter == null && wm != null)
                SyncOpticalTargeterToTsc();
        }

        private void ToggleSar()
        {
            EnsureControllers();
            if (apg83 != null) apg83.ToggleBackgroundSar();
            RefreshButtonLabels();
            RefreshDisplay();
        }

        private void ToggleIrst()
        {
            EnsureControllers();
            if (irst != null) irst.ToggleIrst();
            RefreshButtonLabels();
            RefreshDisplay();
        }

        private void LockSelectedTrack()
        {
            if (tsc == null || radarUI == null || radarUI.lockingRadar == null || radarUI.playerRadar == null) return;
            if (!radarUI.playerRadar.radarEnabled) return;

            var sel = tsc.GetCurrentSelectionActorInfo();
            if (sel == null || sel.actor == null || !sel.actor.alive)
            {
                if (radarUI.lockingRadar.IsLocked() || radarUI.currentLockedActor != null)
                    radarUI.Unlock();
                RefreshButtonLabels();
                return;
            }

            Actor target = sel.actor;
            if (radarUI.currentLockedActor == target)
            {
                radarUI.Unlock();
                RefreshButtonLabels();
                return;
            }

            try
            {
                // Match RADAR MFD mode (AIR vs GND) to the selected track's domain so native HardLock
                // displays properly on the RADAR MFD and never locks a ground unit while in AIR mode.
                Actor.Roles role = target.finalCombatRole != Actor.Roles.None ? target.finalCombatRole : target.role;
                bool isSurface = role == Actor.Roles.Ground || role == Actor.Roles.GroundArmor || role == Actor.Roles.Ship;
                bool isAgNow = AnApg83RadarPatch.IsAgMode(radarUI);
                if (isSurface != isAgNow && radarUI.canToggleAG)
                {
                    radarUI.ToggleAGMode();
                }

                // Release any existing lock cleanly BEFORE ForceDetect so MFDRadarUI.OnRadarSweepDetectedActor
                // is not suppressed by lockingRadar.IsLocked() and never leaves a ghost ForceLock behind.
                if (radarUI.lockingRadar.IsLocked() || radarUI.currentLockedActor != null)
                    radarUI.Unlock();

                float sig;
                if (!radarUI.lockingRadar.CheckLockAbility(target, out sig, 1f, false, true, true))
                    return;

                // Ensure MFDRadarUI.contacts contains the actor (for L16/IRST-cued tracks not yet painted
                // by a sweep), then acquire a 100% native MFDRadarUI STT hard lock (starts LockedRoutine,
                // updates RADAR MFD STT line/BRA/hardLock, plays lock audio, and drives HUDRadarLock).
                var contactsDict = FiRadarUiContacts != null ? FiRadarUiContacts.GetValue(radarUI) as IDictionary : null;
                if (contactsDict == null || !contactsDict.Contains(target.actorID))
                    radarUI.playerRadar.ForceDetect(target);

                radarUI.AttemptHardlock(target);
                RefreshButtonLabels();
            }
            catch (Exception ex)
            {
                Main.LogWarn("TSD LOCK error: " + ex.Message);
            }
        }

        private void JamSelectedTrack()
        {
            EnsureControllers();
            if (tsc == null || viperShield == null) return;
            var sel = tsc.GetCurrentSelectionActorInfo();
            if (sel != null) viperShield.JamTscTarget(sel);
        }

        private void RangeUp()
        {
            rangeIdx = Mathf.Min(rangeIdx + 1, ViperHsdLogic.RangeScalesMeters.Length - 1);
            RefreshDisplay();
        }

        private void RangeDown()
        {
            rangeIdx = Mathf.Max(rangeIdx - 1, 0);
            RefreshDisplay();
        }

        private void CycleNextHostile()
        {
            if (tsc == null || hostileCycleOrder.Count == 0) return;
            int cur = tsc.SelectedIndex();
            int curPos = hostileCycleOrder.IndexOf(cur);
            int nextIdx = hostileCycleOrder[(curPos + 1) % hostileCycleOrder.Count];
            tsc.SelectTarget(nextIdx);
            RefreshDisplay();
        }

        private void ClearSelection()
        {
            if (tsc != null) tsc.Deselect();
            RefreshDisplay();
        }

        private void ToggleSoi()
        {
            if (tsdPage != null) tsdPage.ToggleInput();
        }

        private void SlewTgpToSelected()
        {
            if (tsc == null || tgpPage == null) return;
            var sel = tsc.GetCurrentSelectionActorInfo();
            if (sel == null) return;

            if (sel.actor != null && sel.actor.alive)
                tgpPage.SlewAndLockActor(sel.actor, 100f);
            else
                tgpPage.SlewAndLockPosition(sel.estimatedPosition, 100f);
        }

        private void SendSelectedToGps()
        {
            if (tsc == null || wm == null || wm.gpsSystem == null) return;
            var sel = tsc.GetCurrentSelectionActorInfo();
            if (sel == null) return;

            Vector3 pos = (sel.actor != null && sel.actor.alive) ? sel.actor.position : sel.estimatedPosition;
            GPSTargetSystem gps = wm.gpsSystem;
            if (gps.noGroups) gps.CreateCustomGroup(true);
            gps.AddTarget(pos, "HSD");

            gpsFlashUntil = Time.time + 0.65f;
            if (radarUI != null && radarUI.lockUnlockSource != null && radarUI.twsDesignateSound != null)
                radarUI.lockUnlockSource.PlayOneShot(radarUI.twsDesignateSound, 0.7f);
            RefreshButtonLabels();
        }

        private void CycleFilter()
        {
            filterMode = (HsdFilterMode)(((int)filterMode + 1) % 3);
            RefreshButtonLabels();
            RefreshDisplay();
        }

        private void ToggleDeclutter()
        {
            declutter = !declutter;
            UpdateStaticRings();
            RefreshButtonLabels();
            RefreshDisplay();
        }

        private void RefreshButtonLabels()
        {
            if (shutdown || tsdPage == null) return;
            EnsureControllers();
            if (centerBtn != null) { centerBtn.Button.label = depressedCenter ? "DEP" : "CNTR"; centerBtn.Refresh(); }
            if (sarBtn != null)
            {
                bool sarOn = apg83 != null && apg83.BackgroundSarEnabled;
                bool rdrOn = apg83 != null && apg83.RadarActive;
                sarBtn.Button.label = !sarOn ? "SAR" : (rdrOn ? "SAR*" : "SAR-");
                sarBtn.Refresh();
            }
            if (irstBtn != null)
            {
                bool hasPod = irst != null && irst.PodEquipped;
                irstBtn.Button.label = !hasPod ? "NO IR" : (irst.IrstEnabled ? "IRST*" : "IRST");
                irstBtn.Refresh();
            }
            if (lockBtn != null)
            {
                var sel = tsc != null ? tsc.GetCurrentSelectionActorInfo() : null;
                bool lockedOnSel = sel != null && sel.actor != null &&
                                   radarUI != null && radarUI.currentLockedActor == sel.actor;
                lockBtn.Button.label = lockedOnSel ? "UNLK" : "LOCK";
                lockBtn.Refresh();
            }
            if (gpsBtn != null)
            {
                gpsBtn.Button.label = Time.time < gpsFlashUntil ? "GPS*" : "GPS-S";
                gpsBtn.Refresh();
            }
            if (filtBtn != null)
            {
                filtBtn.Button.label = filterMode == HsdFilterMode.AirOnly ? "AIR" :
                                       (filterMode == HsdFilterMode.GroundAndSam ? "GND" : "ALL");
                filtBtn.Refresh();
            }
            if (declBtn != null)
            {
                declBtn.Button.label = declutter ? "DECL*" : "DECL";
                declBtn.Refresh();
            }
        }

        private void Update()
        {
            if (!initialized || shutdown || myActor == null || !myActor.alive)
                return;

            if (tsdPage == null || !tsdPage.isOpen)
                return;

            if (tsdPage.mfd != lastHostMfd)
                AdaptLayoutForHostMfd();

            if (hasAxisInput && cursorRt != null)
            {
                cursorPos.x = Mathf.Clamp(cursorPos.x + pendingAxis.x * 55f * Time.deltaTime, -activeHalfW + 3f, activeHalfW - 3f);
                cursorPos.y = Mathf.Clamp(cursorPos.y + pendingAxis.y * 55f * Time.deltaTime, -activeHalfH + 3f, activeHalfH - 3f);
                cursorRt.anchoredPosition = cursorPos;
            }

            if (Time.time >= nextRefreshTime)
            {
                nextRefreshTime = Time.time + 0.12f;
                RefreshButtonLabels();
                RefreshDisplay();
            }
        }

        private void RefreshDisplay()
        {
            if (tsc == null || myActor == null || scopeClipRt == null) return;

            EnsureControllers();
            UpdateStaticRings();
            float rangeM = ViperHsdLogic.RangeScalesMeters[rangeIdx];
            Vector3 ownPos = myActor.position;
            Vector3 ownFwd = myActor.transform.forward;

            // Update top status header
            if (topStatusText != null)
            {
                string rangeStr = measurements != null
                    ? measurements.FormattedDistance(rangeM)
                    : Mathf.RoundToInt(rangeM / 1000f) + "km";
                string ewTag = viperShield != null && viperShield.IsTransmitting ? " EW:XMIT" : " EW:RDY";
                string lpiTag = apg83 != null && apg83.LpiEnabled ? " LPI+" : string.Empty;
                string irstTag = (irst != null && irst.PodEquipped)
                    ? (irst.IrstEnabled ? " IR+" : " IR-")
                    : string.Empty;
                topStatusText.text = "HSD " + rangeStr + " L16" + lpiTag + irstTag + ewTag;
            }

            if (ringInnerLbl != null && ringOuterLbl != null)
            {
                float fullVal = rangeM / 1000f;
                if (measurements != null)
                {
                    if (measurements.distanceMode == MeasurementManager.DistanceModes.NautMiles)
                        fullVal = rangeM / 1852f;
                    else if (measurements.distanceMode == MeasurementManager.DistanceModes.Miles)
                        fullVal = rangeM / 1609.344f;
                }
                ringInnerLbl.text = Mathf.RoundToInt(fullVal * 0.5f).ToString();
                ringOuterLbl.text = Mathf.RoundToInt(fullVal).ToString();
            }

            // Update TGP SPI marker
            if (tgpSpiRt != null)
            {
                OpticalTargeter tgp = tsc.opticalTargeter;
                Vector2 spiPos;
                if (tgp != null && tgp.powered && tgp.locked && !tgp.lockedSky &&
                    ViperHsdLogic.ProjectWorldToHsd(ownPos, ownFwd, tgp.lockTransform.position, rangeM, activeOuterR, activeHalfW, activeHalfH, activeOwnY, out spiPos))
                {
                    tgpSpiRt.anchoredPosition = spiPos;
                    tgpSpiRt.gameObject.SetActive(true);
                }
                else
                {
                    tgpSpiRt.gameObject.SetActive(false);
                }
            }

            // Update GPS targets
            int usedGps = 0;
            if (wm != null && wm.gpsSystem != null && !wm.gpsSystem.noGroups && wm.gpsSystem.currentGroup != null)
            {
                var targets = wm.gpsSystem.currentGroup.targets;
                if (targets != null)
                {
                    for (int i = 0; i < targets.Count && usedGps < MaxPooledGpsIcons; i++)
                    {
                        GPSTarget gt = targets[i];
                        if (gt == null) continue;
                        Vector2 gpPos;
                        if (!ViperHsdLogic.ProjectWorldToHsd(ownPos, ownFwd, gt.worldPosition, rangeM, activeOuterR, activeHalfW, activeHalfH, activeOwnY, out gpPos))
                            continue;
                        gpsPool[usedGps].anchoredPosition = gpPos;
                        gpsLabels[usedGps].text = declutter ? string.Empty : ("G" + (i + 1));
                        gpsPool[usedGps].gameObject.SetActive(true);
                        usedGps++;
                    }
                }
            }
            for (int i = usedGps; i < MaxPooledGpsIcons; i++)
                gpsPool[i].gameObject.SetActive(false);

            // Populate correlated tracks from TacticalSituationController.infos
            int previousTracks = trackPool.Count;
            trackPool.BeginFrame();
            int selectedIdx = tsc.SelectedIndex();
            bool selectedVisible = false;
            Vector2 selectedUiPos = Vector2.zero;
            hostileCycleOrder.Clear();

            if (tsc.infos != null)
            {
                foreach (var kv in tsc.infos)
                {
                    var info = kv.Value as TacticalSituationController.TSActorTargetInfo;
                    if (info == null || info.actor == null || !info.actor.alive || info.actor == myActor)
                        continue;

                    if (tsc.GetTargetState(info) == TacticalSituationController.TargetStates.Lost)
                        continue;

                    Actor a = info.actor;
                    bool friendly = a.team == myActor.team;
                    Actor.Roles role = a.finalCombatRole != Actor.Roles.None ? a.finalCombatRole : a.role;
                    bool isAir = role == Actor.Roles.Air;
                    bool isMissile = role == Actor.Roles.Missile;
                    bool isSurface = role == Actor.Roles.Ground || role == Actor.Roles.GroundArmor || role == Actor.Roles.Ship;

                    if (!ViperHsdLogic.PassesFilter(filterMode, isAir || isMissile, isSurface))
                        continue;

                    if (!friendly) hostileCycleOrder.Add(info.tscIdx);

                    Vector3 worldPos = info.estimatedPosition;
                    Vector2 uiPos;
                    if (!ViperHsdLogic.ProjectWorldToHsd(ownPos, ownFwd, worldPos, rangeM, activeOuterR, activeHalfW, activeHalfH, activeOwnY, out uiPos))
                        continue;

                    TrackIconSlot slot = trackPool.Assign(info.tscIdx, uiPos);
                    if (ReferenceEquals(slot.Root, null))
                        BuildTrackIcon(slot, trackPool.Count - 1, topStatusText.font);
                    slot.Rt.anchoredPosition = uiPos;

                    bool hasOwnAesa = !friendly && F16IrstController.HasActiveOwnRadarTrack(radarUI, a);
                    OpticalTargeter activeTgp = tsc.opticalTargeter;
                    bool hasTgpLock = activeTgp != null && activeTgp.powered && activeTgp.locked && activeTgp.lockedActor == a;
                    bool isIrstOnly = !friendly && !hasOwnAesa && !hasTgpLock &&
                                      irst != null && irst.HasRecentPassiveTrack(a.actorID) &&
                                      info.bestSource == TacticalSituationController.DataSources.Optical;

                    if (friendly)
                    {
                        slot.Icon.sprite = isSurface ? squareSprite : circleSprite;
                        slot.Icon.color = new Color(0.20f, 0.85f, 1.0f, 0.95f);
                    }
                    else if (isMissile)
                    {
                        slot.Icon.sprite = diamondSprite;
                        slot.Icon.color = new Color(1.0f, 0.20f, 0.20f, 1.0f);
                    }
                    else if (isAir)
                    {
                        slot.Icon.sprite = chevronSprite;
                        slot.Icon.color = isIrstOnly
                            ? new Color(1.0f, 0.55f, 0.95f, 1.0f) // magenta-pink passive IRST track
                            : new Color(1.0f, 0.28f, 0.22f, 1.0f);
                    }
                    else
                    {
                        slot.Icon.sprite = info.radar ? diamondSprite : squareSprite;
                        slot.Icon.color = info.radar
                            ? new Color(1.0f, 0.82f, 0.15f, 1.0f) // SAM/radar emitter
                            : new Color(1.0f, 0.50f, 0.15f, 0.95f);
                    }

                    // Velocity vector line for moving air/ship tracks
                    Vector3 vel = info.estimatedVelocity;
                    float horizSpd = new Vector2(vel.x, vel.z).magnitude;
                    if (horizSpd > 25f)
                    {
                        Vector3 fwdH = new Vector3(ownFwd.x, 0f, ownFwd.z).normalized;
                        Vector3 rightH = new Vector3(fwdH.z, 0f, -fwdH.x);
                        float vx = Vector3.Dot(vel, rightH);
                        float vz = Vector3.Dot(vel, fwdH);
                        float angDeg = -Mathf.Atan2(vx, vz) * Mathf.Rad2Deg;
                        slot.VelLine.localEulerAngles = new Vector3(0f, 0f, angDeg);
                        slot.VelLine.sizeDelta = new Vector2(0.55f, Mathf.Clamp(horizSpd / 65f, 2.5f, 7.5f));
                        slot.VelLine.GetComponent<Image>().color = slot.Icon.color;
                        slot.VelLine.gameObject.SetActive(true);
                    }
                    else
                    {
                        slot.VelLine.gameObject.SetActive(false);
                    }

                    if (!declutter)
                    {
                        if (isAir)
                        {
                            int altK = Mathf.RoundToInt(worldPos.y * 3.28084f / 1000f);
                            string srcChar = isIrstOnly ? "I" : (!info.isLocalSensor ? "L" : string.Empty);
                            slot.Label.text = altK.ToString() + srcChar;
                        }
                        else if (info.radar)
                        {
                            slot.Label.text = "SAM";
                        }
                        else
                        {
                            slot.Label.text = string.Empty;
                        }
                        slot.Label.color = slot.Icon.color;
                    }
                    else
                    {
                        slot.Label.text = string.Empty;
                    }

                    slot.Root.SetActive(true);

                    if (info.tscIdx == selectedIdx)
                    {
                        selectedVisible = true;
                        selectedUiPos = uiPos;
                    }
                }
            }

            for (int i = trackPool.Count; i < previousTracks; i++)
                trackPool[i].Root.SetActive(false);

            if (selectedRingRt != null)
            {
                selectedRingRt.gameObject.SetActive(selectedVisible);
                if (selectedVisible) selectedRingRt.anchoredPosition = selectedUiPos;
            }

            // Update bottom selected target info bar
            if (bottomInfoText != null)
            {
                var sel = tsc.GetCurrentSelectionActorInfo();
                if (sel != null && sel.actor != null && sel.actor.alive)
                {
                    Vector3 delta = sel.estimatedPosition - ownPos;
                    float dist = delta.magnitude;
                    float brg = Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg;
                    if (brg < 0f) brg += 360f;
                    int altFt = Mathf.RoundToInt(sel.estimatedPosition.y * 3.28084f / 1000f);
                    float mach = sel.estimatedVelocity.magnitude / 340f;
                    bool selFriendly = sel.actor.team == myActor.team;
                    bool hasOwnAesa = !selFriendly && F16IrstController.HasActiveOwnRadarTrack(radarUI, sel.actor);
                    OpticalTargeter selTgp = tsc.opticalTargeter;
                    bool hasTgpLock = selTgp != null && selTgp.powered && selTgp.locked && selTgp.lockedActor == sel.actor;
                    bool isIrst = !selFriendly && !hasOwnAesa && !hasTgpLock &&
                                  irst != null && irst.HasRecentPassiveTrack(sel.actor.actorID) &&
                                  sel.bestSource == TacticalSituationController.DataSources.Optical;
                    string srcTag = ViperHsdLogic.FormatSourceTag(sel.bestSource, hasOwnAesa, hasTgpLock, isIrst, sel.isLocalSensor);
                    string distStr = measurements != null ? measurements.FormattedDistance(dist) : Mathf.RoundToInt(dist / 1000f) + "km";
                    string nm = string.IsNullOrEmpty(sel.identityName) ? sel.actor.actorName : sel.identityName;
                    if (nm != null && nm.Length > 10) nm = nm.Substring(0, 10);
                    bottomInfoText.text = nm + " " + Mathf.RoundToInt(brg).ToString("000") + "/" + distStr +
                                          " " + altFt + "k M" + mach.ToString("0.0") + " [" + srcTag + "]";
                }
                else
                {
                    bottomInfoText.text = "TRKS:" + trackPool.Count + "  SOI:" + (tsdPage.isSOI ? "ACT" : "OFF");
                }
            }
        }

        private void LateUpdate()
        {
            if (!initialized || shutdown || myActor == null || !myActor.alive)
                return;

            // Update collimated 3D HUD / JHMCS targeting reticle after head/aircraft motion (matching HUDRadarLock.LateUpdate)
            UpdateJhmcsCue();
        }

        private void UpdateJhmcsCue()
        {
            if (hudCueRoot == null || hudRadarLock == null || tsc == null || myActor == null)
                return;

            var sel = tsc.GetCurrentSelectionActorInfo();
            if (sel == null || sel.actor == null || !sel.actor.alive)
            {
                if (hudCueRoot.activeSelf) hudCueRoot.SetActive(false);
                if (hudTargetDataRoot != null && hudTargetDataRoot.activeSelf) hudTargetDataRoot.SetActive(false);
                return;
            }

            Vector3 targetPos = sel.estimatedPosition;
            bool friendly = sel.actor.team == myActor.team;
            float dist = Vector3.Distance(myActor.position, targetPos);
            bool hasOwnAesa = !friendly && F16IrstController.HasActiveOwnRadarTrack(radarUI, sel.actor);
            OpticalTargeter cueTgp = tsc.opticalTargeter;
            bool hasTgpLock = cueTgp != null && cueTgp.powered && cueTgp.locked && cueTgp.lockedActor == sel.actor;
            bool isIrst = !friendly && !hasOwnAesa && !hasTgpLock &&
                          irst != null && irst.HasRecentPassiveTrack(sel.actor.actorID) &&
                          sel.bestSource == TacticalSituationController.DataSources.Optical;
            string srcTag = friendly
                ? "FRND"
                : ViperHsdLogic.FormatSourceTag(sel.bestSource, hasOwnAesa, hasTgpLock, isIrst, sel.isLocalSensor);
            MeasurementManager.DistanceModes distMode = measurements != null
                ? measurements.distanceMode
                : MeasurementManager.DistanceModes.NautMiles;

            // Always update the fixed Block 70 right-margin HUD target data block (below AltBox)
            if (hudTargetDataRoot != null && hudTargetDataText != null)
            {
                hudTargetDataText.text = ViperHsdLogic.FormatHudRightBlockText(srcTag, dist, distMode);
                if (!hudTargetDataRoot.activeSelf) hudTargetDataRoot.SetActive(true);
            }

            // Avoid doubling up on top of the native HUDRadarLock STT box when the SAME actor is hard-locked on radar.
            if (hudRadarLock.radar != null && hudRadarLock.radar.IsLocked() &&
                hudRadarLock.radar.currentLock != null && hudRadarLock.radar.currentLock.actor == sel.actor)
            {
                if (hudCueRoot.activeSelf) hudCueRoot.SetActive(false);
                return;
            }

            float depth = 1000f;
            if (FiHudRadarLockDepth != null)
            {
                float dVal = (float)FiHudRadarLockDepth.GetValue(hudRadarLock);
                if (dVal > 1f) depth = dVal;
            }
            if (depth <= 1f && collHudUi != null && collHudUi.depth > 1f)
                depth = collHudUi.depth;

            Vector3 headPos = VRHead.position;
            Transform parentTf = hudCueRoot.transform.parent;
            Vector3 parentUp = parentTf != null ? parentTf.up : myActor.transform.up;
            bool isMasked = hudMaskToggler != null && hudMaskToggler.isMasked;

            Vector3 cuePos;
            Vector3 cueDir;
            bool isClamped;
            bool isVisible;
            if (!ViperHsdLogic.ComputeCollimatedCuePose(
                    headPos,
                    targetPos,
                    hudRadarLock.transform.forward,
                    depth,
                    isMasked,
                    hudRadarLock.maxMaskedAngle,
                    Time.time,
                    hudRadarLock.outOfViewBlinkRate,
                    out cuePos,
                    out cueDir,
                    out isClamped,
                    out isVisible))
            {
                if (hudCueRoot.activeSelf) hudCueRoot.SetActive(false);
                return;
            }

            Quaternion cueRot = Quaternion.LookRotation(cueDir, parentUp);
            hudCueRoot.transform.SetPositionAndRotation(cuePos, cueRot);

            if (hudCueHostileObj != null) hudCueHostileObj.SetActive(!friendly);
            if (hudCueFriendlyObj != null) hudCueFriendlyObj.SetActive(friendly);

            if (hudCueText != null)
            {
                // Keep diamond completely clean inside HUD glass; show compact Option-2 micro-tag ("A 21", "I 4.2")
                // tucked underneath ONLY when target lies off-boresight in JHMCS.
                float hudHalfAngle = (hudRadarLock.maxMaskedAngle > 1f && hudRadarLock.maxMaskedAngle < 25f)
                    ? hudRadarLock.maxMaskedAngle
                    : 11.5f;
                bool showMicroTag = ViperHsdLogic.IsTargetOffHudBoresight(cueDir, hudRadarLock.transform.forward, isMasked, hudHalfAngle);
                if (hudCueText.gameObject.activeSelf != showMicroTag)
                    hudCueText.gameObject.SetActive(showMicroTag);
                if (showMicroTag)
                    hudCueText.text = ViperHsdLogic.FormatOffBoresightMicroTag(srcTag, dist, distMode);
            }

            if (hudCueRoot.activeSelf != isVisible)
                hudCueRoot.SetActive(isVisible);

            // When an AIM-120D / radar missile is armed for TSD datalink launch without an STT/TWS lock,
            // align HUDRadarLock's missileTargetObj directly onto the TSD cue so the shoot reticle tracks it.
            if (isVisible && hudRadarLock.missileTargetObj != null && wm != null)
            {
                HPEquipRadarML rml = wm.currentEquip as HPEquipRadarML;
                if (rml != null && rml.currentTargetMode == HPEquipRadarML.TargetModes.TSD &&
                    (hudRadarLock.radar == null || !hudRadarLock.radar.IsLocked()))
                {
                    hudRadarLock.missileTargetObj.transform.SetPositionAndRotation(cuePos, cueRot);
                }
            }
        }


        private static F16PageButton MakeBtn(MFDPage page, MFD.MFDButtons slot, string label, string tip, UnityAction action)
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

        private static RectTransform CreateIconObj(RectTransform parent, string name, Sprite sprite, Color color, Vector2 size)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            go.layer = parent.gameObject.layer;
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.sizeDelta = size;
            rt.localPosition = Vector3.zero;
            rt.localRotation = Quaternion.identity;
            rt.localScale = Vector3.one;
            Image img = go.GetComponent<Image>();
            img.sprite = sprite;
            img.color = color;
            img.raycastTarget = false;
            return rt;
        }

        private static RectTransform CreateBarObj(RectTransform parent, string name, Color color, Vector2 size)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            go.layer = parent.gameObject.layer;
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.sizeDelta = size;
            rt.localPosition = Vector3.zero;
            rt.localRotation = Quaternion.identity;
            rt.localScale = Vector3.one;
            Image img = go.GetComponent<Image>();
            img.color = color;
            img.raycastTarget = false;
            return rt;
        }

        private static Text CreateSmallText(RectTransform parent, string name, Vector2 pos, Vector2 size, Font font, float heightUnits, Color color)
        {
            const int rasterFontSize = 26;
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
            t.alignment = TextAnchor.MiddleCenter;
            t.color = color;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            t.raycastTarget = false;
            return t;
        }

        private static Texture2D MakeCompassRingTexture(int size, float innerR, float outerR, float maxForwardAngleDeg)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            float half = (size - 1) * 0.5f;
            float midR = 0.5f * (innerR + outerR);
            float halfW = 0.5f * (outerR - innerR);
            for (int y = 0; y < size; y++)
            {
                float dy = y - half;
                for (int x = 0; x < size; x++)
                {
                    float dx = x - half;
                    float signedAngDeg = Mathf.Atan2(dx, dy) * Mathf.Rad2Deg;
                    if (maxForwardAngleDeg < 179.5f && Mathf.Abs(signedAngDeg) > maxForwardAngleDeg)
                    {
                        tex.SetPixel(x, y, Color.clear);
                        continue;
                    }

                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float ringAlpha = Mathf.Clamp01(1f - Mathf.Max(0f, Mathf.Abs(r - midR) - halfW));

                    // Subtle 30-deg azimuth tick marks pointing inward from ring
                    float tickAlpha = 0f;
                    if (r >= innerR - 8f && r <= innerR)
                    {
                        float angDeg = signedAngDeg < 0f ? signedAngDeg + 360f : signedAngDeg;
                        float mod30 = Mathf.Abs(Mathf.DeltaAngle(angDeg, Mathf.Round(angDeg / 30f) * 30f));
                        float mod90 = Mathf.Abs(Mathf.DeltaAngle(angDeg, Mathf.Round(angDeg / 90f) * 90f));
                        float tickLen = (mod90 < 2.0f) ? 7.5f : 4.0f;
                        float arcDist = mod30 * Mathf.Deg2Rad * r;
                        if (r >= innerR - tickLen && arcDist <= 1.25f)
                            tickAlpha = Mathf.Clamp01(1.25f - arcDist) * 0.85f;
                    }

                    float a = Mathf.Max(ringAlpha, tickAlpha);
                    tex.SetPixel(x, y, a > 0.01f ? new Color(1f, 1f, 1f, a) : Color.clear);
                }
            }
            tex.Apply(false, false);
            return tex;
        }

        private static Texture2D MakeOwnshipTexture(int size)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            float half = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                float ny = (y - half) / half; // -1 tail .. +1 nose
                for (int x = 0; x < size; x++)
                {
                    float nx = Mathf.Abs(x - half) / half;
                    bool fuselage = nx <= 0.08f && ny >= -0.78f && ny <= 0.85f;
                    bool mainWing = ny >= -0.14f && ny <= 0.10f && nx <= 0.78f;
                    bool tailPlane = ny >= -0.72f && ny <= -0.54f && nx <= 0.36f;
                    tex.SetPixel(x, y, (fuselage || mainWing || tailPlane) ? Color.white : Color.clear);
                }
            }
            tex.Apply(false, false);
            return tex;
        }

        private static Texture2D MakeRingTexture(int size, float innerR, float outerR)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            float half = (size - 1) * 0.5f;
            float midR = 0.5f * (innerR + outerR);
            float halfW = 0.5f * (outerR - innerR);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float r = Mathf.Sqrt((x - half) * (x - half) + (y - half) * (y - half));
                    float a = Mathf.Clamp01(1f - Mathf.Max(0f, Mathf.Abs(r - midR) - halfW));
                    tex.SetPixel(x, y, a > 0.01f ? new Color(1f, 1f, 1f, a) : Color.clear);
                }
            }
            tex.Apply(false, false);
            return tex;
        }

        private static Texture2D MakeChevronTexture(int size)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            float half = (size - 1) * 0.5f;
            float stroke = size * 0.055f;
            float margin = size * 0.14f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Abs(x - half);
                    float ny = (y - margin) / (size - 2f * margin);
                    float d = Mathf.Abs(dx - (1f - ny) * (half - margin));
                    float a = (ny >= 0f && ny <= 1f) ? Mathf.Clamp01(1f - Mathf.Max(0f, d - stroke)) : 0f;
                    tex.SetPixel(x, y, a > 0.01f ? new Color(1f, 1f, 1f, a) : Color.clear);
                }
            }
            tex.Apply(false, false);
            return tex;
        }

        private static Texture2D MakeSquareTexture(int size)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            int pad = Mathf.Max(3, size / 8);
            int thick = Mathf.Max(2, size / 14);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool inOuter = x >= pad && x < size - pad && y >= pad && y < size - pad;
                    bool inInner = x >= pad + thick && x < size - pad - thick && y >= pad + thick && y < size - pad - thick;
                    tex.SetPixel(x, y, (inOuter && !inInner) ? Color.white : Color.clear);
                }
            }
            tex.Apply(false, false);
            return tex;
        }

        private static Texture2D MakeDiamondTexture(int size)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            float half = (size - 1) * 0.5f;
            float target = half * 0.78f;
            float stroke = size * 0.055f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float m = Mathf.Abs(x - half) + Mathf.Abs(y - half);
                    float a = Mathf.Clamp01(1f - Mathf.Max(0f, Mathf.Abs(m - target) - stroke));
                    tex.SetPixel(x, y, a > 0.01f ? new Color(1f, 1f, 1f, a) : Color.clear);
                }
            }
            tex.Apply(false, false);
            return tex;
        }

        internal void Shutdown()
        {
            if (shutdown) return;
            shutdown = true;
            initialized = false;
            enabled = false;
            StopAllCoroutines();

            if (tsc != null)
            {
                tsc.OnUnitSelected -= OnTscUnitSelected;
                tsc.OnUnitDeselected -= OnTscUnitDeselected;
            }
            lastTscSelectedActor = null;
            arad = null;

            if (wm != null)
            {
                wm.OnWeaponEquipped -= OnWeaponInventoryChanged;
                wm.OnWeaponUnequipped -= OnWeaponInventoryChanged;
            }

            RestoreCompactOsbLabels();

            if (tsdPage != null)
            {
                tsdPage.OnInputAxis.RemoveListener(OnTsdInputAxis);
                tsdPage.OnInputAxisReleased.RemoveListener(OnTsdInputAxisReleased);
                tsdPage.OnInputButtonDown.RemoveListener(OnTsdCursorClick);
                tsdPage.OnActivatePage.RemoveListener(OnTsdActivated);
                tsdPage.OnDeactivatePage.RemoveListener(OnTsdDeactivated);
            }

            centerBtn?.Restore(); sarBtn?.Restore(); irstBtn?.Restore(); lockBtn?.Restore(); jamBtn?.Restore();
            rPlusBtn?.Restore(); rMinusBtn?.Restore(); desigBtn?.Restore(); clrBtn?.Restore(); soiBtn?.Restore();
            tgpBtn?.Restore(); gpsBtn?.Restore(); filtBtn?.Restore(); declBtn?.Restore();
            registeredTsdPage?.Restore();
            registeredTsdPage = null;
            tsdPage = null;

            if (hudCueRoot != null) { hudCueRoot.SetActive(false); Destroy(hudCueRoot); hudCueRoot = null; }
            if (hudTargetDataRoot != null) { hudTargetDataRoot.SetActive(false); Destroy(hudTargetDataRoot); hudTargetDataRoot = null; hudTargetDataText = null; }

            if (ringSprite != null) Destroy(ringSprite);
            if (outerArcSprite != null) Destroy(outerArcSprite);
            if (ownshipSprite != null) Destroy(ownshipSprite);
            if (chevronSprite != null) Destroy(chevronSprite);
            if (squareSprite != null) Destroy(squareSprite);
            if (diamondSprite != null) Destroy(diamondSprite);
            if (circleSprite != null) Destroy(circleSprite);
            if (ringTex != null) Destroy(ringTex);
            if (outerArcTex != null) Destroy(outerArcTex);
            if (ownshipTex != null) Destroy(ownshipTex);
            if (chevronTex != null) Destroy(chevronTex);
            if (squareTex != null) Destroy(squareTex);
            if (diamondTex != null) Destroy(diamondTex);
            if (circleTex != null) Destroy(circleTex);
            trackPool.Clear();
            gpsPool.Clear();
            gpsLabels.Clear();
        }

        private void OnDestroy()
        {
            Shutdown();
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlight")]
    internal static class PlayerVehicleSetup_SetupForFlight_ViperHsd_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { ViperHsdTsdPatch.ApplyToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing F-16 HSD/TSD: " + ex); }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlightMP")]
    internal static class PlayerVehicleSetup_SetupForFlightMP_ViperHsd_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { ViperHsdTsdPatch.ApplyToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing MP F-16 HSD/TSD: " + ex); }
        }
    }

    [HarmonyPatch(typeof(MFDAntiRadarAttackDisplay), "SelectTarget")]
    internal static class MFDAntiRadarAttackDisplay_SelectTarget_ViperHsd_Patch
    {
        private static void Postfix(MFDAntiRadarAttackDisplay __instance)
        {
            try { ViperHsdTsdController.SyncAradSelectionToTsd(__instance, true, __instance.selectedActor); }
            catch (Exception ex) { Main.LogError("Error syncing ARAD selection to TSD: " + ex); }
        }
    }

    // Avoids HarmonyX out/ref __state which throws PlatformNotSupportedException (Reflection.Emit)
    // on VTOL VR Mod Loader's Unity Mono runtime and aborts Harmony.PatchAll().
    [HarmonyPatch(typeof(MFDAntiRadarAttackDisplay), "DeselectTarget")]
    internal static class MFDAntiRadarAttackDisplay_DeselectTarget_ViperHsd_Patch
    {
        private static Actor pendingDeselectedActor;

        private static void Prefix(MFDAntiRadarAttackDisplay __instance)
        {
            pendingDeselectedActor = __instance != null ? __instance.selectedActor : null;
        }

        private static void Postfix(MFDAntiRadarAttackDisplay __instance)
        {
            Actor prev = pendingDeselectedActor;
            pendingDeselectedActor = null;
            try { ViperHsdTsdController.SyncAradSelectionToTsd(__instance, false, prev); }
            catch (Exception ex) { Main.LogError("Error syncing ARAD deselect to TSD: " + ex); }
        }
    }

    [HarmonyPatch(typeof(MFDAntiRadarAttackDisplay), "OnActivatePage")]
    internal static class MFDAntiRadarAttackDisplay_OnActivatePage_ViperHsd_Patch
    {
        private static void Postfix(MFDAntiRadarAttackDisplay __instance)
        {
            try
            {
                if (__instance == null || __instance.wm == null || __instance.wm.tsc == null) return;
                if (!F16VehicleUtil.IsF16GameObject(__instance.wm.gameObject)) return;
                Actor curTsd = __instance.wm.tsc.GetCurrentSelectionActor();
                if (curTsd != null)
                    ViperHsdTsdController.SyncTsdSelectionToArad(__instance, curTsd);
            }
            catch (Exception ex) { Main.LogError("Error syncing active TSD selection on ARAD open: " + ex); }
        }
    }
}
