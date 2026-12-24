using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

#if RAPTOR
using Main = F22RealismMod.Main;
using PageButton = F22RealismMod.F22PageButton;
using RadarPatch = F22RealismMod.AirGroundRadarPatch;
#else
using Main = F16RealismMod.Main;
using PageButton = F16RealismMod.F16PageButton;
using RadarPatch = F16RealismMod.AnApg83RadarPatch;
#endif

namespace TacticalDisplay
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

    // Only these three native producers use the short overload: visual spotting,
    // locked TGP and known allies. The timestamped sensor path (including Legion
    // Pod and SAR), remote reports and datalink ingestion are deliberately untouched.
    [HarmonyPatch(typeof(TacticalSituationController), "RegisterActor", new Type[] {
        typeof(Actor), typeof(Vector3), typeof(Vector3), typeof(TacticalSituationController.DataSources),
        typeof(TargetIdentity), typeof(bool), typeof(float), typeof(float), typeof(bool) })]
    internal static class TsdNativeReportPatch
    {
        private static bool Prefix(TacticalSituationController __instance, Actor a,
            TacticalSituationController.DataSources source, bool localSensor)
        {
            var ui = __instance.radarUI;
            if (!ui || ui.isRemoteUI || !RadarPatch.IsRegisteredRadarUI(ui)) return true;

            var pod = __instance.opticalTargeter;
            Actor locked = pod && pod.powered && pod.locked ? pod.lockedActor : null;
            return Accept(source, localSensor, a, locked);
        }

        internal static bool Accept(TacticalSituationController.DataSources source, bool localSensor,
            Actor reported, Actor locked) =>
            !localSensor || source != TacticalSituationController.DataSources.Optical ||
            (!ReferenceEquals(locked, null) && ReferenceEquals(locked, reported));
    }

    internal static partial class ScopeLogic
    {
        internal static bool HasActiveOwnRadarTrack(MFDRadarUI ui, Actor target)
        {
            if (ui == null || target == null) return false;
            if (ui.lockingRadar != null && ui.lockingRadar.IsLocked() && ui.lockingRadar.currentLock?.actor == target)
                return true;

            return TryOwnPaint(ui.playerRadar, target, out _);
        }

        internal static bool TryOwnPaint(Radar radar, Actor target, out Radar.DetectedUnit unit)
        {
            unit = default;
            if (!radar || !radar.radarEnabled || radar.destroyed || radar.haltedForExternalReason ||
                radar.detectedUnits == null || !radar.detectedUnits.TryGetValue(target, out unit)) return false;
            float persist = radar.detectionPersistanceTime > .5f ? radar.detectionPersistanceTime : 6f;
            // Native age uses the network clock in multiplayer, like the detection timestamp.
            return unit.age <= persist + .5f;
        }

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

    }

    // Each aircraft compiles its own controller with its own sensor bindings. The
    // drawing, TSC selection, SOI, HOJ and ARAD paths are shared, not a mod dependency.
    internal sealed partial class TacticalScope : MonoBehaviour
    {
        internal static void Attach(GameObject root)
        {
            var scope = root.GetComponent<TacticalScope>() ?? root.AddComponent<TacticalScope>();
            scope.InitializeForVehicle(root);
        }

        internal static void Cleanup()
        {
            foreach (var scope in Resources.FindObjectsOfTypeAll<TacticalScope>())
            {
                if (!scope) continue;
                scope.Shutdown();
                Destroy(scope);
            }
        }
        private const int InitialTrackIcons = 48;
        private const int MaxPooledGpsIcons = 16;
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
        private MeasurementManager measurements;

        private MfdRegistration registeredTsdPage;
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
        private TsdReadout readout;
        private readonly TsdLabels labels = new TsdLabels();

        private PageButton centerBtn, lockBtn, gpsBtn, filtBtn, declBtn;
        private readonly List<PageButton> keys = new List<PageButton>(18);

        // State
        private int rangeIdx = InitialRange;
        private bool depressedCenter = true;
        private HsdFilterMode filterMode = HsdFilterMode.All;
        private bool declutter;
        private Vector2 cursorPos = Vector2.zero;
        private Vector3 pendingAxis = Vector3.zero;
        private bool hasAxisInput;
        private float gpsFlashUntil = -1f;
        private float nextRefreshTime;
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

        private static readonly FieldInfo FiRadarUiContacts = AccessTools.Field(typeof(MFDRadarUI), "contacts");

        private void InitializeForVehicle(GameObject root)
        {
            if (initStarted || shutdown) return;
            initStarted = true;
            StartCoroutine(SetupAfterFrame(root));
        }

        private IEnumerator SetupAfterFrame(GameObject root)
        {
            yield return null;
            if (shutdown || initialized || !root) yield break;
            Transform local = root.transform.Find("Local");
            if (!local || !local.gameObject.activeInHierarchy)
            {
                Destroy(this);
                yield break;
            }
            try { SetupHsd(root, local); }
            catch (Exception ex)
            {
                Main.LogError("Could not initialize the fused TSD: " + ex);
                Shutdown();
                Destroy(this);
            }
        }

        private void SetupHsd(GameObject root, Transform localTf)
        {
            myActor = root.GetComponent<Actor>();
            wm = root.GetComponent<WeaponManager>();
            tsc = localTf.GetComponentInChildren<TacticalSituationController>(true);
            radarUI = localTf.GetComponentInChildren<MFDRadarUI>(true);
            measurements = root.GetComponentInChildren<MeasurementManager>(true);
            if (!tsc || !myActor || !wm || (radarUI && radarUI.isRemoteUI))
            {
                Destroy(this);
                return;
            }
            BindAircraft(root, localTf);
            arad = wm.arad != null
                ? wm.arad
                : localTf.GetComponentInChildren<MFDAntiRadarAttackDisplay>(true);
            tsc.OnUnitSelected += OnTscUnitSelected;
            tsc.OnUnitDeselected += OnTscUnitDeselected;
            BuildSprites();
            BuildTsdMfdPage(localTf);
            BindTargetHud(localTf);
            initialized = true;
            Main.Log("Fused TSD initialized on HOME " + HomeKey + " (" + RadarName + ").");
        }

        private string TrackSource(TacticalSituationController.TSActorTargetInfo info, bool friendly) =>
            TrackSource(info, friendly, !friendly && ScopeLogic.HasActiveOwnRadarTrack(radarUI, info.actor));

        private void OnTscUnitSelected(TacticalSituationController.TSTargetInfo info)
        {
            if (info != null) StopTsdHoj();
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
            bool aradMatches = ScopeLogic.AreActorsRelated(arad.selectedActor, prev);
            if (ScopeLogic.ComputeTsdToAradAction(false, false, aradMatches) == AradTsdSyncAction.ClearTarget && aradDeselectTargetMethod != null)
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
                if (c != null && c.active && c.radarActor != null && ScopeLogic.AreActorsRelated(c.radarActor, tsdActor))
                {
                    matched = c;
                    break;
                }
            }

            bool aradMatches = matched != null && ScopeLogic.AreActorsRelated(aradDisplay.selectedActor, matched.radarActor);
            if (ScopeLogic.ComputeTsdToAradAction(true, matched != null, aradMatches) != AradTsdSyncAction.SelectTarget)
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
            if (!IsAircraft(aradDisplay.wm.gameObject))
                return;
            TacticalSituationController t = aradDisplay.wm.tsc;
            if (t == null || actor == null)
                return;

            Actor curTsd = t.GetCurrentSelectionActor();
            bool tsdMatches = ScopeLogic.AreActorsRelated(curTsd, actor);

            Actor tscActorToSelect = null;
            if (isSelect)
            {
                if (t.GetActorInfo(actor) != null)
                    tscActorToSelect = actor;
                else if (actor.parentActor != null && t.GetActorInfo(actor.parentActor) != null)
                    tscActorToSelect = actor.parentActor;
            }

            AradTsdSyncAction action = ScopeLogic.ComputeAradToTsdAction(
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
            MFDManager mgr = MfdUi.FindPrimaryMfdManager(localTf);
            if (!mgr) throw new InvalidOperationException("No main MFD manager");

            Font font = MfdUi.FindCockpitFont(localTf);
            int uiLayer = mgr.gameObject.layer;

            GameObject pageGo = new GameObject(PageObjectName, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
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
            scopeClipRt.sizeDelta = new Vector2(TsdLabels.Width, TsdLabels.Height);
            scopeClipRt.anchoredPosition = new Vector2(0f, 2.5f);
            scopeClipRt.localPosition = new Vector3(0f, 2.5f, 0f);

            // Range rings & APG-83 scan cone lines (crisp hairline 256px ring texture)
            ringOuterRt = CreateIconObj(scopeClipRt, "OuterRing", outerArcSprite, new Color(0.22f, 0.72f, 0.42f, 0.55f), new Vector2(78f, 78f));
            ringOuterImg = ringOuterRt.GetComponent<Image>();
            ringInnerRt = CreateIconObj(scopeClipRt, "InnerRing", ringSprite, new Color(0.22f, 0.72f, 0.42f, 0.40f), new Vector2(39f, 39f));

            Color scaleColor = new Color(.32f, .88f, .52f, .9f);
            ringInnerLbl = CreateSmallText(scopeClipRt, "InnerRngLbl", Vector2.zero, new Vector2(8f, 4f), font, 2.5f, scaleColor);
            ringOuterLbl = CreateSmallText(scopeClipRt, "OuterRngLbl", Vector2.zero, new Vector2(8f, 4f), font, 2.5f, scaleColor);

            radarConeLeftRt = CreateBarObj(scopeClipRt, "ScanConeL", new Color(0.20f, 0.88f, 0.48f, 0.24f), new Vector2(0.38f, 48f));
            radarConeLeftRt.pivot = new Vector2(0.5f, 0f);
            radarConeLeftRt.localEulerAngles = new Vector3(0f, 0f, 60f);

            radarConeRightRt = CreateBarObj(scopeClipRt, "ScanConeR", new Color(0.20f, 0.88f, 0.48f, 0.24f), new Vector2(0.38f, 48f));
            radarConeRightRt.pivot = new Vector2(0.5f, 0f);
            radarConeRightRt.localEulerAngles = new Vector3(0f, 0f, -60f);

            // Distinct from hostile chevrons.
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

            readout = new TsdReadout(pageRt, font);

            // Configure MFDPage + SOI input hooks
            tsdPage = MfdUi.CreateRuntimeMfdPage(pageGo, PageName, true);
            tsdPage.OnInputAxis.AddListener(OnTsdInputAxis);
            tsdPage.OnInputAxisReleased.AddListener(OnTsdInputAxisReleased);
            tsdPage.OnInputButtonDown.AddListener(OnTsdCursorClick);
            tsdPage.OnActivatePage.AddListener(OnTsdActivated);
            tsdPage.OnDeactivatePage.AddListener(OnTsdInputAxisReleased);
            tsdPage.OnSetSOI += OnScopeSoi;

            centerBtn = MakeBtn(tsdPage, MFD.MFDButtons.L1, depressedCenter ? "DEP" : "CNTR", "Toggle Depressed / Centered HSD", ToggleCenterMode);
            lockBtn = MakeBtn(tsdPage, MFD.MFDButtons.L4, "LOCK", "Command " + RadarName + " STT Lock on Selected Track", LockSelectedTrack);
            BuildAircraftKeys();
            BindHoj();
            MakeBtn(tsdPage, MFD.MFDButtons.R2, "R+", "Increase Range Scale", RangeUp);
            MakeBtn(tsdPage, MFD.MFDButtons.R3, "R-", "Decrease Range Scale", RangeDown);
            MakeBtn(tsdPage, MFD.MFDButtons.R4, "DESIG", "Cycle Next Hostile Track", CycleNextHostile);
            MakeBtn(tsdPage, MFD.MFDButtons.R5, "CLR", "Clear Selected Track or HOJ Bearing", ClearSelection);
            MakeBtn(tsdPage, MFD.MFDButtons.T5, "SOI", "Toggle Sensor of Interest", ToggleSoi);
            gpsBtn = MakeBtn(tsdPage, MFD.MFDButtons.B2, "GPS-S", "Send Selected Track to GPS Targets", SendSelectedToGps);
            filtBtn = MakeBtn(tsdPage, MFD.MFDButtons.B3, "ALL", "Filter Tracks (ALL / AIR / GND)", CycleFilter);
            declBtn = MakeBtn(tsdPage, MFD.MFDButtons.B4, "DECL", "Toggle HSD Declutter", ToggleDeclutter);

            registeredTsdPage = new MfdRegistration(mgr, tsdPage, HomeKey, "TSD", "Fused Tactical Situation Display", "TSD");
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

        partial void UpdateAircraft();

        private void OnScopeSoi(bool active)
        {
            if (tsc) tsc.isSoi = active;
            if (!active) OnTsdInputAxisReleased();
        }

        private void OnTsdActivated()
        {
            AdaptLayoutForHostMfd();
            RefreshButtonLabels();
            RefreshDisplay();
        }

        private void AdaptLayoutForHostMfd()
        {
            if (tsdPage == null || pageRt == null || scopeClipRt == null) return;
            const float scopeW = TsdLabels.Width;
            const float scopeH = TsdLabels.Height;

            pageRt.anchoredPosition = Vector2.zero;
            pageRt.sizeDelta = new Vector2(100f, 100f);
            scopeClipRt.anchoredPosition = new Vector2(0f, 2.5f);
            scopeClipRt.sizeDelta = new Vector2(scopeW, scopeH);
            activeHalfW = scopeW * 0.5f;
            activeHalfH = scopeH * 0.5f;
            UpdateGeometryForCenterMode();

            UpdateStaticRings();
        }

        private void UpdateGeometryForCenterMode()
        {
            if (depressedCenter)
            {
                // The 120-degree arc fits the 77-unit viewport without clipping the tips.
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
            ringInnerLbl.gameObject.SetActive(!declutter);
            ringOuterLbl.gameObject.SetActive(!declutter);
            bool rdrOn = RadarOn;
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
            // Normal clicks retain the track hit area. R1 explicitly picks the
            // bearing instead when a track is drawn on top of a jammer line.
            int bestIdx = trackPool.Pick(cursorPos);
            if (bestIdx >= 0) tsc.SelectTarget(bestIdx);
            else
            {
                int line = PickJamLine(false);
                if (line >= 0) SelectJamLine(line);
                else { ClearSelection(); return; }
            }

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

        private bool RadarOn => radarUI && radarUI.playerRadar && radarUI.playerRadar.radarEnabled && !radarUI.playerRadar.destroyed;

        private void LockSelectedTrack()
        {
            if (tsc == null || radarUI == null || radarUI.lockingRadar == null || radarUI.playerRadar == null) return;
            if (!radarUI.playerRadar.radarEnabled) return;

            var sel = tsc.GetCurrentSelectionActorInfo();
            if (sel != null && tsc.GetTargetState(sel) == TacticalSituationController.TargetStates.Lost) return;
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
                if (tsc.autoPointLock) tsc.SetAutoPointLock(false);
                if (radarUI.lockingRadar.IsLocked()) radarUI.Unlock();
                RefreshButtonLabels();
                return;
            }

            try
            {
                // Match RADAR MFD mode (AIR vs GND) to the selected track's domain so native HardLock
                // displays properly on the RADAR MFD and never locks a ground unit while in AIR mode.
                Actor.Roles role = target.finalCombatRole != Actor.Roles.None ? target.finalCombatRole : target.role;
                bool isSurface = role == Actor.Roles.Ground || role == Actor.Roles.GroundArmor || role == Actor.Roles.Ship;
                bool isAgNow = RadarPatch.IsAgMode(radarUI);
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

        private void RangeUp()
        {
            rangeIdx = Mathf.Min(rangeIdx + 1, ScopeLogic.RangeScalesMeters.Length - 1);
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
            StopTsdHoj(tsc != null && tsc.SelectedIndex() < 0);
            hojNoticeUntil = 0f;
            if (tsc != null) tsc.Deselect();
            RefreshDisplay();
        }

        private void ToggleSoi()
        {
            if (tsdPage != null) tsdPage.ToggleInput();
        }

        private void SendSelectedToGps()
        {
            if (tsc == null || wm == null || wm.gpsSystem == null) return;
            var sel = tsc.GetCurrentSelectionActorInfo();
            if (sel == null || !CanSendGps(sel)) return;

            Vector3 pos = GpsPosition(sel);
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
            RefreshAircraftKeys();
            SetKey(centerBtn, depressedCenter ? "DEP" : "CNTR");
            if (lockBtn != null)
            {
                var sel = tsc != null ? tsc.GetCurrentSelectionActorInfo() : null;
                bool lockedOnSel = sel != null && sel.actor != null &&
                                   radarUI != null && radarUI.currentLockedActor == sel.actor;
                SetKey(lockBtn, lockedOnSel ? "UNLK" : "LOCK");
            }
            SetKey(gpsBtn, Time.time < gpsFlashUntil ? "GPS*" : GpsLabel());
            SetKey(filtBtn, filterMode == HsdFilterMode.AirOnly ? "AIR" :
                filterMode == HsdFilterMode.GroundAndSam ? "GND" : "ALL");
            SetKey(declBtn, declutter ? "DECL*" : "DECL");
        }

        private static void SetKey(PageButton key, string text)
        {
            if (key == null || key.Button.label == text) return;
            key.Button.label = text;
            key.Refresh();
        }

        private void Update()
        {
            if (!initialized || shutdown || myActor == null || !myActor.alive)
                return;

            UpdateAircraft();
            if (tsdPage == null || !tsdPage.isOpen)
                return;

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

            UpdateStaticRings();
            float rangeM = ScopeLogic.RangeScalesMeters[rangeIdx];
            Vector3 ownPos = myActor.position;
            Vector3 ownFwd = myActor.transform.forward;

            var units = measurements != null ? measurements.distanceMode : MeasurementManager.DistanceModes.Meters;
            readout.UpdateScale(rangeM, units, ringInnerLbl, ringOuterLbl);
            UpdateSensorStrip();

            if (!declutter)
            {
                labels.Clear();
                labels.Reserve(new Vector2(0f, activeOwnY), 2.7f, 2.7f);
                labels.Reserve(cursorPos, 1.9f, 1.9f);
            }

            // Update TGP SPI marker
            if (tgpSpiRt != null)
            {
                OpticalTargeter tgp = tsc.opticalTargeter;
                Vector2 spiPos;
                if (tgp != null && tgp.powered && tgp.locked && !tgp.lockedSky &&
                    ScopeLogic.ProjectWorldToHsd(ownPos, ownFwd, tgp.lockTransform.position, rangeM, activeOuterR, activeHalfW, activeHalfH, activeOwnY, out spiPos))
                {
                    tgpSpiRt.anchoredPosition = spiPos;
                    tgpSpiRt.gameObject.SetActive(true);
                    if (!declutter) labels.Reserve(spiPos, 2.3f, 2.3f);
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
                        if (!ScopeLogic.ProjectWorldToHsd(ownPos, ownFwd, gt.worldPosition, rangeM, activeOuterR, activeHalfW, activeHalfH, activeOwnY, out gpPos))
                            continue;
                        gpsPool[usedGps].anchoredPosition = gpPos;
                        if (!declutter) labels.Reserve(gpPos, 2f, 2f);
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
            TrackIconSlot selectedSlot = null;
            int airCount = 0, groundCount = 0;
            Vector3 fwdH = new Vector3(ownFwd.x, 0f, ownFwd.z).normalized;
            Vector3 rightH = new Vector3(fwdH.z, 0f, -fwdH.x);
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

                    if (!ScopeLogic.PassesFilter(filterMode, isAir || isMissile, isSurface))
                        continue;

                    Vector3 worldPos = info.estimatedPosition;
                    Vector2 uiPos;
                    if (!ScopeLogic.ProjectWorldToHsd(ownPos, ownFwd, worldPos, rangeM, activeOuterR, activeHalfW, activeHalfH, activeOwnY, out uiPos))
                        continue;

                    if (!friendly) hostileCycleOrder.Add(info.tscIdx);
                    if (isAir || isMissile) airCount++;
                    else if (isSurface) groundCount++;
                    TrackIconSlot slot = trackPool.Assign(info.tscIdx, uiPos);
                    if (ReferenceEquals(slot.Root, null))
                        BuildTrackIcon(slot, trackPool.Count - 1, ringInnerLbl.font);
                    slot.Rt.anchoredPosition = uiPos;
                    if (info.tscIdx == selectedIdx) selectedSlot = slot;
                    if (!declutter)
                    {
                        float radius = slot == selectedSlot ? 3.5f : 2.5f;
                        labels.Reserve(uiPos, radius, radius);
                    }

                    string source = isAir ? TrackSource(info, friendly) : null;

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
                        slot.Icon.color = source == "IRST" || source == "EO"
                            ? TsdReadout.Passive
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
                        float vx = Vector3.Dot(vel, rightH);
                        float vz = Vector3.Dot(vel, fwdH);
                        float angDeg = -Mathf.Atan2(vx, vz) * Mathf.Rad2Deg;
                        slot.VelLine.localEulerAngles = new Vector3(0f, 0f, angDeg);
                        float length = Mathf.Clamp(horizSpd / 65f, 2.5f, 7.5f);
                        slot.VelLine.sizeDelta = new Vector2(0.55f, length);
                        if (!declutter)
                        {
                            Vector2 half = new Vector2(vx, vz) * (length * .5f / horizSpd);
                            labels.Reserve(uiPos + half, Mathf.Abs(half.x) + .3f, Mathf.Abs(half.y) + .3f);
                        }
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
                            int altK = AltitudeKft(worldPos);
                            slot.Label.text = altK.ToString() + AirSuffix(source);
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
                }
            }

            for (int i = trackPool.Count; i < previousTracks; i++)
                trackPool[i].Root.SetActive(false);

            selectedRingRt.gameObject.SetActive(selectedSlot != null);
            if (selectedSlot != null) selectedRingRt.anchoredPosition = selectedSlot.UiPos;

            UpdateJamLines(ownPos, fwdH, rightH);

            // Reserve every symbol before placing the selected tag, other tags, then GPS.
            // Crowding affects text only; picking still uses the original track positions.
            if (!declutter)
            {
                if (selectedSlot != null) PlaceTag(selectedSlot.Label, selectedSlot.UiPos, 3.5f);
                PlaceRingNumber(ringInnerLbl, activeOuterR * .5f);
                PlaceRingNumber(ringOuterLbl, activeOuterR);
                for (int i = 0; i < trackPool.Count; i++)
                {
                    var slot = trackPool[i];
                    if (slot != selectedSlot) PlaceTag(slot.Label, slot.UiPos, 2.5f);
                }
                for (int i = 0; i < usedGps; i++)
                    PlaceTag(gpsLabels[i], gpsPool[i].anchoredPosition, 2f);
            }

            var sel = tsc.GetCurrentSelectionActorInfo();
            if (sel != null && (!sel.actor || !sel.actor.alive ||
                tsc.GetTargetState(sel) == TacticalSituationController.TargetStates.Lost))
            {
                tsc.Deselect();
                sel = null;
            }
            if (sel == null)
            {
                if (antenna && antenna.homingOnJam)
                    readout.ShowHoj(antenna.hojDirection, antenna.avgHojSignal > 0f);
                else
                    readout.ShowSummary(trackPool.Count, airCount, groundCount, tsdPage.isSOI);
                return;
            }

            Vector3 delta = sel.estimatedPosition - ownPos;
            bool selFriendly = sel.actor.team == myActor.team;
            string src = TrackSource(sel, selFriendly);
            readout.ShowTrack(sel.identityName, TrackFallback(sel), delta,
                AltitudeKft(sel.estimatedPosition), sel.estimatedVelocity.magnitude / 340f, src, selFriendly);
        }

        private static int AltitudeKft(Vector3 position) =>
            Mathf.RoundToInt(WaterPhysics.GetAltitude(position) * .00328084f);

        private void PlaceRingNumber(Text label, float radius)
        {
            bool visible = labels.TryPlaceRing(activeOwnY, radius, label.text.Length, out Vector2 center);
            if (visible) label.rectTransform.anchoredPosition = center;
            if (label.enabled != visible) label.enabled = visible;
        }

        private void PlaceTag(Text label, Vector2 icon, float radius)
        {
            if (string.IsNullOrEmpty(label.text)) return;
            bool visible = labels.TryPlace(icon, label.text.Length, radius, out Vector2 offset);
            if (visible) label.rectTransform.anchoredPosition = offset;
            if (label.enabled != visible) label.enabled = visible;
        }

        private PageButton MakeBtn(MFDPage page, MFD.MFDButtons slot, string label, string tip, UnityAction action)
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
            var key = new PageButton(page, info);
            keys.Add(key);
            return key;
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
                    tex.SetPixel(x, y, OwnshipPixel(nx, ny) ? Color.white : Color.clear);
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

            ReleaseTargetHud();
            ReleaseAircraft();

            if (tsdPage != null)
            {
                tsdPage.OnInputAxis.RemoveListener(OnTsdInputAxis);
                tsdPage.OnInputAxisReleased.RemoveListener(OnTsdInputAxisReleased);
                tsdPage.OnInputButtonDown.RemoveListener(OnTsdCursorClick);
                tsdPage.OnActivatePage.RemoveListener(OnTsdActivated);
                tsdPage.OnDeactivatePage.RemoveListener(OnTsdInputAxisReleased);
                if (tsdPage.isSOI) OnScopeSoi(false);
                tsdPage.OnSetSOI -= OnScopeSoi;
            }

            ReleaseHoj();
            foreach (var key in keys) key.Restore();
            keys.Clear();
            if (registeredTsdPage != null) registeredTsdPage.Restore();
            else if (pageRt != null) Destroy(pageRt.gameObject);
            registeredTsdPage = null;
            tsdPage = null;
            readout = null;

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

    [HarmonyPatch(typeof(MFDAntiRadarAttackDisplay), "SelectTarget")]
    internal static class MFDAntiRadarAttackDisplay_SelectTarget_Tsd_Patch
    {
        private static void Postfix(MFDAntiRadarAttackDisplay __instance)
        {
            try { TacticalScope.SyncAradSelectionToTsd(__instance, true, __instance.selectedActor); }
            catch (Exception ex) { Main.LogError("Error syncing ARAD selection to TSD: " + ex); }
        }
    }

    // Avoids HarmonyX out/ref __state which throws PlatformNotSupportedException (Reflection.Emit)
    // on VTOL VR Mod Loader's Unity Mono runtime and aborts Harmony.PatchAll().
    [HarmonyPatch(typeof(MFDAntiRadarAttackDisplay), "DeselectTarget")]
    internal static class MFDAntiRadarAttackDisplay_DeselectTarget_Tsd_Patch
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
            try { TacticalScope.SyncAradSelectionToTsd(__instance, false, prev); }
            catch (Exception ex) { Main.LogError("Error syncing ARAD deselect to TSD: " + ex); }
        }
    }

    [HarmonyPatch(typeof(MFDAntiRadarAttackDisplay), "OnActivatePage")]
    internal static class MFDAntiRadarAttackDisplay_OnActivatePage_Tsd_Patch
    {
        private static void Postfix(MFDAntiRadarAttackDisplay __instance)
        {
            try
            {
                if (__instance == null || __instance.wm == null || __instance.wm.tsc == null) return;
                if (!TacticalScope.IsAircraft(__instance.wm.gameObject)) return;
                Actor curTsd = __instance.wm.tsc.GetCurrentSelectionActor();
                if (curTsd != null)
                    TacticalScope.SyncTsdSelectionToArad(__instance, curTsd);
            }
            catch (Exception ex) { Main.LogError("Error syncing active TSD selection on ARAD open: " + ex); }
        }
    }
}
