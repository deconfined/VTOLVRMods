using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace F22RealismMod
{
    /// <summary>
    /// Adds a native AIR / GND Air-to-Ground SAR radar mode directly onto the F-22A's
    /// dedicated RADAR MFD page (MFDRadarDisplay / MFDRadarUI):
    /// - L1 OSB toggles AIR <-> GND (VTOL VR's native MFDRadarUI.ToggleAGMode()).
    /// - B3 OSB shows GPS-S in GND mode and sends either the hard-locked target or the
    ///   cursor-snapped surface contact to GPS with instant GPS* flash + audio feedback.
    /// - Wires VTOL VR's native GPU GroundRadarDispatcher + GroundRadarCompute terrain mapper
    ///   (loaded read-only from base game's Resources "hpequips/ah-94/ah94_agradar", zero copied assets)
    ///   mounted upright inside radialMask/RadarRefTf with explicit MP Initialize() and VR-safe
    ///   StereoTargetEyeMask.None camera setup.
    /// - Automatically switches to Plan View (PPI), widens radialMask to 120 deg with true 1:1
    ///   azimuth (uiAngle = fovs[0]) in GND mode so terrain returns align 1:1 with target blips,
    ///   blocks B-Scope switching while in GND, and restores prior AIR settings cleanly.
    /// - Suppresses TSD autoRadar auto-unlocking while in GND mode so surface hard-locks & Spotlight
    ///   SAR work immediately without touching TSD POINT mode, while keeping active A/A radar
    ///   interleaved into the TSD and allied datalink.
    /// </summary>
    internal static class AirGroundRadarPatch
    {
        private static readonly FieldInfo AgModeField =
            AccessTools.Field(typeof(MFDRadarUI), "agMode");

        private static readonly AccessTools.FieldRef<TacticalSituationController, bool> TscAutoRadarRef =
            AccessTools.FieldRefAccess<TacticalSituationController, bool>("autoRadar");

        private static readonly AccessTools.FieldRef<TacticalSituationController, MFDRadarUI> TscRadarUiRef =
            AccessTools.FieldRefAccess<TacticalSituationController, MFDRadarUI>("radarUI");

        private static readonly AccessTools.FieldRef<RadarScopeSwitcher, MFDRadarUI> SwitcherRadarUiRef =
            AccessTools.FieldRefAccess<RadarScopeSwitcher, MFDRadarUI>("radarUI");

        private static readonly List<F22AirGroundRadarController> ActiveControllers =
            new List<F22AirGroundRadarController>();
        private static readonly HashSet<MFDRadarUI> RegisteredRadarUIs =
            new HashSet<MFDRadarUI>();

        internal static void ApplyToSpawnedF22(GameObject f22Root)
        {
            if (f22Root == null || !TsdPrecisionTargeting.IsF22GameObject(f22Root))
                return;

            F22AirGroundRadarController ctrl = f22Root.GetComponent<F22AirGroundRadarController>();
            if (ctrl == null)
            {
                ctrl = f22Root.AddComponent<F22AirGroundRadarController>();
            }
            ctrl.InitializeForVehicle(f22Root);
        }

        internal static void Register(F22AirGroundRadarController ctrl)
        {
            if (ctrl != null && !ActiveControllers.Contains(ctrl))
            {
                ActiveControllers.Add(ctrl);
            }
        }

        internal static void Unregister(F22AirGroundRadarController ctrl)
        {
            if (ctrl != null)
            {
                ActiveControllers.Remove(ctrl);
            }
        }

        internal static void RegisterRadarUI(MFDRadarUI ui)
        {
            if (ui != null)
            {
                RegisteredRadarUIs.Add(ui);
            }
        }

        internal static void UnregisterRadarUI(MFDRadarUI ui)
        {
            if (ui != null)
            {
                RegisteredRadarUIs.Remove(ui);
            }
        }

        internal static bool IsRegisteredRadarUI(MFDRadarUI ui)
        {
            return ui != null && RegisteredRadarUIs.Contains(ui);
        }

        internal static bool IsAgMode(MFDRadarUI ui)
        {
            if (ui == null || AgModeField == null)
                return false;
            return (bool)AgModeField.GetValue(ui);
        }

        internal static bool TrySuspendTscAutoRadarForGnd(TacticalSituationController tsc)
        {
            if (tsc == null)
                return false;

            if (!TscAutoRadarRef(tsc))
                return false;

            MFDRadarUI ui = TscRadarUiRef(tsc);
            if (!IsRegisteredRadarUI(ui) || !IsAgMode(ui))
                return false;

            TscAutoRadarRef(tsc) = false;
            return true;
        }

        internal static void RestoreTscAutoRadar(TacticalSituationController tsc)
        {
            if (tsc != null)
            {
                TscAutoRadarRef(tsc) = true;
            }
        }

        internal static bool ShouldBlockBScopeSwitch(RadarScopeSwitcher switcher)
        {
            if (switcher == null)
                return false;

            MFDRadarUI ui = SwitcherRadarUiRef(switcher);
            return IsRegisteredRadarUI(ui) && IsAgMode(ui);
        }

        /// <summary>
        /// True AN/APG-77(V)1 AESA interleaving: while the F-22A RADAR MFD is in GND mode,
        /// playerRadar keeps detectAircraft and detectMissiles ON so the TSD and team datalink
        /// receive uninterrupted active A/A radar tracks, while this filter keeps air & missile
        /// contacts off the GND RADAR MFD scope so only surface targets + SAR terrain appear there.
        /// Always passes through during Quickload so MFDRadarUI.OnQuickload never hits KeyNotFoundException.
        /// </summary>
        internal static bool ShouldDisplayOnRadarMfd(MFDRadarUI ui, Radar.DetectedUnit d)
        {
            if (QuicksaveManager.isQuickload)
                return true;

            if (!IsRegisteredRadarUI(ui) || !IsAgMode(ui))
                return true;

            Actor.Roles role = Actor.Roles.None;
            if (d.detIdentity != null && d.detIdentity.targetRole != Actor.Roles.None)
            {
                role = d.detIdentity.targetRole;
            }
            else if (d.actor != null)
            {
                role = d.actor.finalCombatRole != Actor.Roles.None ? d.actor.finalCombatRole : d.actor.role;
            }

            if (d.actor != null && d.actor.role == Actor.Roles.Missile)
                return false;

            return role == Actor.Roles.Ground ||
                   role == Actor.Roles.GroundArmor ||
                   role == Actor.Roles.Ship;
        }

        internal static void Cleanup()
        {
            for (int i = ActiveControllers.Count - 1; i >= 0; i--)
            {
                F22AirGroundRadarController c = ActiveControllers[i];
                if (c != null)
                {
                    c.CleanupResources();
                }
            }
            ActiveControllers.Clear();
            RegisteredRadarUIs.Clear();
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "UpdateAGToggleRadar")]
    internal static class MFDRadarUI_UpdateAGToggleRadar_AesaInterleave_Patch
    {
        private static void Postfix(MFDRadarUI __instance)
        {
            if (!AirGroundRadarPatch.IsRegisteredRadarUI(__instance) || __instance.playerRadar == null)
                return;

            // AN/APG-77(V)1 AESA interleaves A/A search & missile detection simultaneously with A/G SAR
            __instance.playerRadar.detectAircraft = true;
            __instance.playerRadar.detectMissiles = true;
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "OnDetectedActor")]
    internal static class MFDRadarUI_OnDetectedActor_AesaFilter_Patch
    {
        private static bool Prefix(MFDRadarUI __instance, Radar.DetectedUnit d)
        {
            return AirGroundRadarPatch.ShouldDisplayOnRadarMfd(__instance, d);
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "PlayerRadar_OnDetectedFalseContact")]
    internal static class MFDRadarUI_PlayerRadar_OnDetectedFalseContact_AesaFilter_Patch
    {
        private static bool Prefix(MFDRadarUI __instance, Radar.DetectedUnit du)
        {
            return AirGroundRadarPatch.ShouldDisplayOnRadarMfd(__instance, du);
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "OnQuickload")]
    internal static class MFDRadarUI_OnQuickload_GndReset_Patch
    {
        private static void Prefix(MFDRadarUI __instance)
        {
            if (AirGroundRadarPatch.IsRegisteredRadarUI(__instance) && AirGroundRadarPatch.IsAgMode(__instance))
            {
                // Vanilla MFDRadarUI does not persist agMode; exit GND cleanly before restoring AIR contacts.
                __instance.ToggleAGMode();
            }
        }
    }

    [HarmonyPatch(typeof(RadarScopeSwitcher), "SetToBScope")]
    internal static class RadarScopeSwitcher_SetToBScope_GndGuard_Patch
    {
        private static bool Prefix(RadarScopeSwitcher __instance)
        {
            // Keep F-22A GND SAR mode locked to 1:1 PPI Plan View so terrain & target blips never desync.
            return !AirGroundRadarPatch.ShouldBlockBScopeSwitch(__instance);
        }
    }

    [HarmonyPatch(typeof(TacticalSituationController), "Update")]
    internal static class TacticalSituationController_Update_GndLockGuard_Patch
    {
        // Note: VTOL VR's HarmonyX/Mono runtime throws PlatformNotSupportedException on `out/ref __state`
        // (via EmitterExtensions.OpenRefType -> CecilILGenerator.DefineLabel). Use a simple main-thread static flag.
        private static bool suspendedAutoRadar;

        private static void Prefix(TacticalSituationController __instance)
        {
            suspendedAutoRadar = AirGroundRadarPatch.TrySuspendTscAutoRadarForGnd(__instance);
        }

        private static void Postfix(TacticalSituationController __instance)
        {
            if (suspendedAutoRadar)
            {
                suspendedAutoRadar = false;
                AirGroundRadarPatch.RestoreTscAutoRadar(__instance);
            }
        }
    }

    internal class F22AirGroundRadarController : MonoBehaviour
    {
        private static readonly FieldInfo EnemyGroundPoolField =
            AccessTools.Field(typeof(MFDRadarUI), "enemyGroundPool");
        private static readonly FieldInfo FriendlyGroundPoolField =
            AccessTools.Field(typeof(MFDRadarUI), "friendlyGroundPool");
        private static readonly FieldInfo AgModeField =
            AccessTools.Field(typeof(MFDRadarUI), "agMode");
        private static readonly FieldInfo CursorLockField =
            AccessTools.Field(typeof(MFDRadarUI), "cursorLock");
        private static readonly FieldInfo GrDoUpdatesField =
            AccessTools.Field(typeof(GroundRadarDispatcher), "doUpdates");
        private static readonly MethodInfo GrInitializeMethod =
            AccessTools.Method(typeof(GroundRadarDispatcher), "Initialize");
        private static readonly MethodInfo SetupDisplayMethod =
            AccessTools.Method(typeof(MFDRadarUI), "SetupDisplay");
        private static readonly MethodInfo ClearAllMethod =
            AccessTools.Method(typeof(MFDRadarUI), "ClearAll");
        private static readonly MethodInfo UpdateAGToggleRadarMethod =
            AccessTools.Method(typeof(MFDRadarUI), "UpdateAGToggleRadar");
        private static readonly MethodInfo SetToPlanViewMethod =
            AccessTools.Method(typeof(RadarScopeSwitcher), "SetToPlanView");
        private static readonly MethodInfo SetToBScopeMethod =
            AccessTools.Method(typeof(RadarScopeSwitcher), "SetToBScope");

        private static FieldInfo cachedContactActiveField;
        private static FieldInfo cachedContactActorField;

        private bool IsAgMode()
        {
            if (radarUI == null || AgModeField == null)
                return false;
            return (bool)AgModeField.GetValue(radarUI);
        }

        private bool initialized;
        private bool setupStarted;

        private MFDRadarUI radarUI;
        private MFDPage radarPage;
        private RadarScopeSwitcher scopeSwitcher;
        private Transform radialMaskTf;
        private Image radialMaskImage;
        private Transform radarRefTf;

        private MFDPage.MFDButtonInfo agModeBtn;
        private MFDPage.MFDButtonInfo gpsSendBtn;

        private RawImage groundRadarImage;
        private GroundRadarDispatcher grDispatcher;
        private Camera groundRadarCam;
        private RenderTexture radarRT;
        private RenderTexture radarLockedRT;
        private GameObject grDispatcherHost;

        private Texture2D enemyGroundTex;
        private Texture2D friendlyGroundTex;
        private Sprite enemyGroundSprite;
        private Sprite friendlyGroundSprite;

        private const float SpotlightLockedViewSize = 7.0f;
        // Vanilla AH-94 uses lockedViewSize = 2.0 with gRadarLockedCamFovFactor = 250 (125 per unit),
        // so scaling proportionally guarantees the SAR slice camera & sweep cover the full widened box.
        private const float SpotlightLockedCamFovFactor = 125f * SpotlightLockedViewSize;

        private float savedAirUiAngle = 100f;
        private float savedLockedCamFovFactor = 250f;
        private bool savedDoMultiTrack = true;
        private bool savedAllowShootOnTWS = true;
        private bool wasBScopeBeforeAG;
        private LockingRadar[] savedHaltScanOnLocked;
        private float savedMaskFillAmount = 100f / 360f;
        private Quaternion savedMaskLocalRot = Quaternion.identity;
        private Quaternion savedRefLocalRot = Quaternion.identity;
        private Vector3 savedRefLocalPos = Vector3.zero;
        private float lastViewRange = -1f;
        private bool lastAgState;
        private float gpsFlashUntil = -1f;
        private string lastGpsLabel = "";

        public void InitializeForVehicle(GameObject f22Root)
        {
            if (setupStarted)
                return;
            setupStarted = true;
            AirGroundRadarPatch.Register(this);
            StartCoroutine(SetupAfterFrame(f22Root));
        }

        private IEnumerator SetupAfterFrame(GameObject f22Root)
        {
            // Wait one frame so MFDRadarUI.Awake/Start, RadarScopeSwitcher.Start, and MfdDepthFix finish.
            yield return null;

            if (initialized || f22Root == null)
                yield break;

            Transform localTf = f22Root.transform.Find("Local");
            if (localTf == null || !localTf.gameObject.activeInHierarchy)
            {
                // Remote multiplayer aircraft or vehicle configurator preview
                yield break;
            }

            try
            {
                SetupAirGroundRadar(f22Root, localTf);
            }
            catch (Exception ex)
            {
                Main.LogError("Error initializing F-22A AIR/GND SAR radar mode: " + ex);
            }
        }

        private void SetupAirGroundRadar(GameObject f22Root, Transform localTf)
        {
            radarUI = localTf.GetComponentInChildren<MFDRadarUI>(true);
            if (radarUI == null || radarUI.mfdPage == null || radarUI.playerRadar == null)
            {
                Main.LogWarn("F-22A MFDRadarUI or playerRadar not found; skipping AIR/GND radar mode.");
                return;
            }

            radarPage = radarUI.mfdPage;
            scopeSwitcher = radarPage.GetComponent<RadarScopeSwitcher>();
            savedAirUiAngle = radarUI.uiAngle;
            savedLockedCamFovFactor = radarUI.gRadarLockedCamFovFactor;
            savedDoMultiTrack = radarUI.doMultiTrack;
            savedAllowShootOnTWS = radarUI.allowShootOnTWS;
            savedHaltScanOnLocked = radarUI.playerRadar.haltScanOnLocked;
            lastViewRange = radarUI.viewRange;

            Transform pageTf = radarPage.transform;
            radialMaskTf = pageTf.Find("radialMask");
            if (radialMaskTf != null)
            {
                radialMaskImage = radialMaskTf.GetComponent<Image>();
                savedMaskLocalRot = radialMaskTf.localRotation;
                if (radialMaskImage != null)
                {
                    savedMaskFillAmount = radialMaskImage.fillAmount;
                }

                radarRefTf = radialMaskTf.Find("RadarRefTf");
                if (radarRefTf != null)
                {
                    savedRefLocalRot = radarRefTf.localRotation;
                    savedRefLocalPos = radarRefTf.localPosition;
                }
            }

            // 1. Create ground/ship target icon templates and object pools
            SetupGroundIconPools();

            // 2. Wire native GPU GroundRadarDispatcher + GroundRadarCompute terrain mapper
            bool gpuSarOk = TrySetupGroundRadarRenderer();

            // 3. Register for AESA A/A + A/G interleaving and enable native AIR/GND mode switching.
            //    Vanilla MFDRadarUI..ctor() initializes private agMode = true (designed for AH-94);
            //    force the F-22A RADAR MFD to always boot cleanly into AIR mode.
            AirGroundRadarPatch.RegisterRadarUI(radarUI);
            radarUI.canToggleAG = true;
            if (AgModeField != null)
            {
                AgModeField.SetValue(radarUI, false);
            }
            if (UpdateAGToggleRadarMethod != null)
            {
                UpdateAGToggleRadarMethod.Invoke(radarUI, null);
            }
            if (groundRadarImage != null)
            {
                groundRadarImage.gameObject.SetActive(false);
            }
            if (grDispatcher != null)
            {
                grDispatcher.enabled = false;
            }
            radarUI.OnToggledAGMode += HandleToggledAGMode;

            // 4. Install L1 ("AIR" / "GND") and B3 ("GPS-S") buttons on the RADAR MFD page
            InstallRadarPageButtons();

            if (radarPage.OnActivatePage != null)
            {
                radarPage.OnActivatePage.AddListener(RefreshButtonLabels);
            }

            lastAgState = IsAgMode();
            initialized = true;

            Main.Log("F-22A RADAR MFD AIR/GND SAR mode initialized (gpuTerrainSAR=" + gpuSarOk +
                     ", uiHeight=" + radarUI.uiHeight.ToString("0.0") +
                     ", airUiAngle=" + savedAirUiAngle.ToString("0.0") + ").");
        }

        private void SetupGroundIconPools()
        {
            if (radarUI == null || radarUI.enemyIconTemplate == null || radarUI.friendlyIconTemplate == null)
                return;

            Transform parentTf = radarUI.enemyIconTemplate.transform.parent;

            // Enemy ground/ship symbol: crisp hollow square with bright center pip (amber-red)
            enemyGroundTex = CreateGroundIconTexture(isFriendly: false);
            enemyGroundSprite = Sprite.Create(
                enemyGroundTex,
                new Rect(0, 0, enemyGroundTex.width, enemyGroundTex.height),
                new Vector2(0.5f, 0.5f),
                100f);

            GameObject enemyGnd = Instantiate(radarUI.enemyIconTemplate, parentTf);
            enemyGnd.name = "enemyGroundIcon";
            ConfigureGroundTemplate(enemyGnd, enemyGroundSprite, new Color(1.0f, 0.45f, 0.10f, 1.0f));
            radarUI.enemyGroundTemplate = enemyGnd;

            // Friendly ground/ship symbol: crisp cyan circle-dot
            friendlyGroundTex = CreateGroundIconTexture(isFriendly: true);
            friendlyGroundSprite = Sprite.Create(
                friendlyGroundTex,
                new Rect(0, 0, friendlyGroundTex.width, friendlyGroundTex.height),
                new Vector2(0.5f, 0.5f),
                100f);

            GameObject friendlyGnd = Instantiate(radarUI.friendlyIconTemplate, parentTf);
            friendlyGnd.name = "friendlyGroundIcon";
            ConfigureGroundTemplate(friendlyGnd, friendlyGroundSprite, new Color(0.15f, 0.78f, 1.0f, 1.0f));
            radarUI.friendlyGroundTemplate = friendlyGnd;

            // MFDRadarUI.SetupPools() already ran in Start(), so build & assign the pools directly.
            ObjectPool ePool = ObjectPool.CreateObjectPool(enemyGnd, 16, true, true);
            ObjectPool fPool = ObjectPool.CreateObjectPool(friendlyGnd, 16, true, true);

            if (EnemyGroundPoolField != null)
                EnemyGroundPoolField.SetValue(radarUI, ePool);
            if (FriendlyGroundPoolField != null)
                FriendlyGroundPoolField.SetValue(radarUI, fPool);

            enemyGnd.SetActive(false);
            friendlyGnd.SetActive(false);
        }

        private static void ConfigureGroundTemplate(GameObject obj, Sprite sprite, Color tint)
        {
            // Remove cloned altText child so dense ground groups stay readable without "0" altitude clutter
            Text[] texts = obj.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                if (texts[i] != null && texts[i].gameObject != obj)
                {
                    DestroyImmediate(texts[i].gameObject);
                }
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

        private static Texture2D CreateGroundIconTexture(bool isFriendly)
        {
            const int size = 32;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;

            Color clear = new Color(0f, 0f, 0f, 0f);
            Color white = Color.white;

            float half = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool draw = false;
                    if (!isFriendly)
                    {
                        // Hostile surface target: crisp hollow square (border 3px) + 4x4 center pip
                        int margin = 4;
                        int thick = 3;
                        bool inOuter = x >= margin && x < size - margin && y >= margin && y < size - margin;
                        bool inInner = x >= margin + thick && x < size - margin - thick &&
                                       y >= margin + thick && y < size - margin - thick;
                        bool centerDot = Mathf.Abs(x - half) <= 1.8f && Mathf.Abs(y - half) <= 1.8f;
                        draw = (inOuter && !inInner) || centerDot;
                    }
                    else
                    {
                        // Friendly surface target: crisp hollow ring + center dot
                        float dx = x - half;
                        float dy = y - half;
                        float r = Mathf.Sqrt(dx * dx + dy * dy);
                        draw = (r >= 9.0f && r <= 12.2f) || r <= 2.2f;
                    }
                    tex.SetPixel(x, y, draw ? white : clear);
                }
            }

            tex.Apply(false, false);
            return tex;
        }

        private bool TrySetupGroundRadarRenderer()
        {
            if (radialMaskTf == null || radarUI.playerRadar == null || radarUI.playerRadar.radarTransform == null)
                return false;

            // Read-only reference to base VTOL VR's GroundRadar compute shader & replacement shader
            GameObject ah94RadarPrefab = Resources.Load<GameObject>("hpequips/ah-94/ah94_agradar");
            if (ah94RadarPrefab == null)
            {
                Main.LogWarn("Base-game ah94_agradar resource not found; GND mode will run with contact blips only.");
                return false;
            }

            GroundRadarDispatcher srcGrd = ah94RadarPrefab.GetComponentInChildren<GroundRadarDispatcher>(true);
            CameraReplacementShader srcRep = ah94RadarPrefab.GetComponentInChildren<CameraReplacementShader>(true);
            if (srcGrd == null || srcGrd.radarComputeShader == null || srcGrd.radarCamera == null ||
                srcRep == null || srcRep.shader == null)
            {
                Main.LogWarn("Base-game GroundRadar shaders unavailable; GND mode will run with contact blips only.");
                return false;
            }

            // 1. Create our own RenderTextures matching stock radarRT / radarLockedRT descriptor (32x512 RGBAFloat)
            if (srcGrd.radarRT != null)
            {
                radarRT = new RenderTexture(srcGrd.radarRT.descriptor);
                radarRT.name = "F22_GroundRadarCamRT";
                radarRT.filterMode = srcGrd.radarRT.filterMode;
                radarRT.Create();
            }
            else
            {
                radarRT = new RenderTexture(32, 512, 16, RenderTextureFormat.ARGBFloat);
                radarRT.name = "F22_GroundRadarCamRT";
                radarRT.Create();
            }

            if (srcGrd.radarLockedRT != null)
            {
                radarLockedRT = new RenderTexture(srcGrd.radarLockedRT.descriptor);
                radarLockedRT.name = "F22_GroundRadarLockedRT";
                radarLockedRT.filterMode = srcGrd.radarLockedRT.filterMode;
                radarLockedRT.Create();
            }
            else
            {
                radarLockedRT = new RenderTexture(radarRT.descriptor);
                radarLockedRT.name = "F22_GroundRadarLockedRT";
                radarLockedRT.Create();
            }

            // 2. Attach dedicated ground-mapping slice camera directly onto F-22A's sweeping RadarTf.
            //    Set StereoTargetEyeMask.None & targetTexture BEFORE fieldOfView so Unity never rejects
            //    FOV updates in VR ("Cannot set field of view on camera while VR is enabled").
            GameObject camGo = new GameObject("F22GroundRadarCam");
            camGo.transform.SetParent(radarUI.playerRadar.radarTransform, false);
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
            groundRadarCam.fieldOfView = radarUI.playerRadar.sweepFov;
            groundRadarCam.allowHDR = srcCam.allowHDR;
            groundRadarCam.allowMSAA = srcCam.allowMSAA;
            groundRadarCam.depth = -10f;
            groundRadarCam.SetReplacementShader(srcRep.shader, srcRep.replacementTag);
            groundRadarCam.enabled = false;

            // 3. Create 1:1 upright PPI SAR RawImage inside radialMask/RadarRefTf at sibling index 0
            //    (RadarRefTf counter-rotates radialMask's -130 deg Z rotation back to upright and sits
            //    at the exact radar sweep origin, behind rings, scan line, cursor, and target icons).
            Transform imageParent = radarRefTf != null ? radarRefTf : radialMaskTf;
            GameObject imgGo = new GameObject("F22GroundRadarImage", typeof(RectTransform), typeof(CanvasRenderer), typeof(RawImage));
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

            // 4. Create GroundRadarDispatcher on an INACTIVE host so Awake only runs AFTER fields are set!
            grDispatcherHost = new GameObject("F22GroundRadarDispatcher");
            grDispatcherHost.SetActive(false);
            grDispatcherHost.transform.SetParent(radarUI.playerRadar.transform, false);

            grDispatcher = grDispatcherHost.AddComponent<GroundRadarDispatcher>();
            grDispatcher.radarUI = radarUI;
            grDispatcher.radarTransform = radarUI.playerRadar.radarTransform;
            grDispatcher.referenceTransform = radarUI.playerRadar.transform;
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

            // Activate host so GroundRadarDispatcher.Awake() caches Shader PropertyIDs
            grDispatcherHost.SetActive(true);

            // Force doUpdates = true AND explicitly invoke Initialize() — in Multiplayer,
            // GroundRadarDispatcher.Awake() skips Initialize() when radarEq == null, which left
            // outputRT == null (solid white untextured RawImage and zero GPU SAR rendering in MP!).
            if (GrDoUpdatesField != null)
            {
                GrDoUpdatesField.SetValue(grDispatcher, true);
            }
            if (grDispatcher.outputRT == null && GrInitializeMethod != null)
            {
                GrInitializeMethod.Invoke(grDispatcher, null);
            }

            if (grDispatcher.outputRT == null)
            {
                Main.LogWarn("GroundRadarDispatcher.Initialize() failed to allocate outputRT; disabling GPU terrain overlay.");
                Destroy(imgGo);
                Destroy(grDispatcherHost);
                Destroy(camGo);
                groundRadarImage = null;
                grDispatcher = null;
                grDispatcherHost = null;
                groundRadarCam = null;
                return false;
            }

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

        private void InstallRadarPageButtons()
        {
            if (radarPage == null)
                return;

            bool agNow = IsAgMode();

            // L1: AIR / GND toggle
            agModeBtn = new MFDPage.MFDButtonInfo
            {
                button = MFD.MFDButtons.L1,
                label = agNow ? "GND" : "AIR",
                toolTip = "Toggle Air / Ground SAR Radar",
                OnPress = new UnityEvent(),
                OnHold = new UnityEvent(),
                OnRelease = new UnityEvent()
            };
            agModeBtn.OnPress.AddListener(OnAgModeButtonPressed);

            // B3: GPS-S (shown in GND mode; sends hard-locked OR cursor-snapped surface target to GPS)
            gpsSendBtn = new MFDPage.MFDButtonInfo
            {
                button = MFD.MFDButtons.B3,
                label = agNow ? "GPS-S" : "",
                toolTip = "Send Locked or Cursor Surface Target to GPS",
                OnPress = new UnityEvent(),
                OnHold = new UnityEvent(),
                OnRelease = new UnityEvent()
            };
            gpsSendBtn.OnPress.AddListener(OnGpsSendButtonPressed);

            UpsertPageButton(radarPage, agModeBtn);
            UpsertPageButton(radarPage, gpsSendBtn);
            RefreshButtonLabels();
        }

        private static void UpsertPageButton(MFDPage page, MFDPage.MFDButtonInfo btn)
        {
            MFDPage.MFDButtonInfo[] existing = page.buttons ?? new MFDPage.MFDButtonInfo[0];
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i] != null && existing[i].button == btn.button)
                {
                    existing[i] = btn;
                    return;
                }
            }

            MFDPage.MFDButtonInfo[] expanded = new MFDPage.MFDButtonInfo[existing.Length + 1];
            Array.Copy(existing, expanded, existing.Length);
            expanded[existing.Length] = btn;
            page.buttons = expanded;
        }

        private void OnAgModeButtonPressed()
        {
            if (radarUI == null)
                return;
            radarUI.ToggleAGMode();
        }

        private Actor GetCursorSnappedActor()
        {
            if (radarUI == null || CursorLockField == null)
                return null;

            object cursorObj = CursorLockField.GetValue(radarUI);
            if (cursorObj == null)
                return null;

            Type contactType = cursorObj.GetType();
            if (cachedContactActiveField == null)
            {
                cachedContactActiveField = contactType.GetField("active", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                cachedContactActorField = contactType.GetField("actor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }

            if (cachedContactActiveField != null && !(bool)cachedContactActiveField.GetValue(cursorObj))
                return null;

            return cachedContactActorField != null
                ? (cachedContactActorField.GetValue(cursorObj) as Actor)
                : null;
        }

        private void OnGpsSendButtonPressed()
        {
            if (radarUI == null || !IsAgMode())
                return;

            if (radarUI.wm == null || radarUI.wm.gpsSystem == null)
                return;

            Actor locked = radarUI.currentLockedActor;
            if (locked != null)
            {
                radarUI.GPSSendLockButton();
            }
            else
            {
                // Also support hovering the selector over a ground/ship contact and pressing GPS-S directly
                Actor hovered = GetCursorSnappedActor();
                if (hovered == null)
                    return;

                GPSTargetSystem gps = radarUI.wm.gpsSystem;
                if (gps.noGroups)
                {
                    gps.CreateCustomGroup(true);
                }
                gps.AddTarget(hovered.position, "RDR");
            }

            gpsFlashUntil = Time.time + 0.65f;
            if (radarUI.lockUnlockSource != null && radarUI.twsDesignateSound != null)
            {
                radarUI.lockUnlockSource.PlayOneShot(radarUI.twsDesignateSound, 0.7f);
            }

            RefreshButtonLabels();
        }

        private void HandleToggledAGMode(bool isAG)
        {
            if (radarUI == null)
                return;

            lastAgState = isAG;
            gpsFlashUntil = -1f;

            // Ensure any active lock is cleanly released before clearing opposite-domain tracks
            if (radarUI.lockingRadar != null && radarUI.lockingRadar.IsLocked())
            {
                radarUI.Unlock();
            }
            if (ClearAllMethod != null)
            {
                ClearAllMethod.Invoke(radarUI, null);
            }

            if (isAG)
            {
                // Single-click hard-lock -> immediate Spotlight SAR zoom & GPS-S in GND mode
                radarUI.doMultiTrack = false;
                radarUI.allowShootOnTWS = false;

                // Ensure PPI Plan View + 1:1 true azimuth (uiAngle == fovs[0]) so GPU terrain aligns dead-on with blips
                wasBScopeBeforeAG = radarUI.bScope;
                if (scopeSwitcher != null && radarUI.bScope && SetToPlanViewMethod != null)
                {
                    SetToPlanViewMethod.Invoke(scopeSwitcher, null);
                }

                float trueFov = (radarUI.fovs != null && radarUI.fovs.Length > 0) ? radarUI.fovs[0] : 120f;
                radarUI.uiAngle = trueFov;

                // Widen radialMask cleanly from 100 deg to 120 deg so outer SAR wedge & rings aren't clipped at +-50 deg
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

                // Allow narrow spotlight SAR scan sweep while hard-locked on ground/ship targets
                if (radarUI.playerRadar != null)
                {
                    radarUI.playerRadar.haltScanOnLocked = new LockingRadar[0];
                }

                if (grDispatcher != null)
                {
                    grDispatcher.defaultCameraRanges = new MinMax(12f, ComputeCameraFarClip(radarUI.viewRange));
                    grDispatcher.ClearImage();
                }
            }
            else
            {
                // Restore F-22A's original A/A TWS, scope geometry, radialMask, haltScanOnLocked, and prior PPI/B-Scope choice
                radarUI.doMultiTrack = savedDoMultiTrack;
                radarUI.allowShootOnTWS = savedAllowShootOnTWS;
                radarUI.uiAngle = savedAirUiAngle;

                if (radialMaskImage != null && radialMaskTf != null && radarRefTf != null)
                {
                    radialMaskImage.fillAmount = savedMaskFillAmount;
                    radialMaskTf.localRotation = savedMaskLocalRot;
                    radarRefTf.localRotation = savedRefLocalRot;
                    radarRefTf.localPosition = savedRefLocalPos;
                }

                if (radarUI.playerRadar != null && savedHaltScanOnLocked != null)
                {
                    radarUI.playerRadar.haltScanOnLocked = savedHaltScanOnLocked;
                }

                if (scopeSwitcher != null && wasBScopeBeforeAG && SetToBScopeMethod != null)
                {
                    SetToBScopeMethod.Invoke(scopeSwitcher, null);
                }
            }

            if (SetupDisplayMethod != null)
            {
                SetupDisplayMethod.Invoke(radarUI, null);
            }
            radarUI.RepositionAllIcons();
            radarUI.RefreshCursorPosition();

            RefreshButtonLabels();
        }

        private void RefreshButtonLabels()
        {
            if (radarPage == null || radarUI == null)
                return;

            bool agNow = IsAgMode();

            if (agModeBtn != null)
            {
                agModeBtn.label = agNow ? "GND" : "AIR";
                if (radarPage.isOpen && radarPage.mfd != null)
                {
                    radarPage.SetPageButton(agModeBtn);
                }
            }

            if (gpsSendBtn != null)
            {
                string gpsLbl = "";
                if (agNow)
                {
                    gpsLbl = (Time.time < gpsFlashUntil) ? "GPS*" : "GPS-S";
                }
                gpsSendBtn.label = gpsLbl;
                lastGpsLabel = gpsLbl;
                if (radarPage.isOpen && radarPage.mfd != null)
                {
                    radarPage.SetPageButton(gpsSendBtn);
                }
            }
        }

        private void Update()
        {
            if (!initialized || radarUI == null)
                return;

            bool agNow = IsAgMode();

            // Keep button labels synced (e.g., after GPS* flash expires or remote mode toggle)
            if (agNow != lastAgState)
            {
                lastAgState = agNow;
                RefreshButtonLabels();
            }
            else if (agNow && gpsSendBtn != null)
            {
                string desired = (Time.time < gpsFlashUntil) ? "GPS*" : "GPS-S";
                if (!string.Equals(desired, lastGpsLabel, StringComparison.Ordinal))
                {
                    RefreshButtonLabels();
                }
            }

            if (!agNow || grDispatcher == null)
                return;

            // Update SAR camera far clip and clear stale terrain buffer when pilot changes range scale (R+ / R-)
            float currentRange = radarUI.viewRange;
            if (!Mathf.Approximately(currentRange, lastViewRange))
            {
                lastViewRange = currentRange;
                grDispatcher.defaultCameraRanges = new MinMax(12f, ComputeCameraFarClip(currentRange));
                grDispatcher.ClearImage();
            }

            // Re-bind outputRT in case GroundRadarDispatcher.Initialize recreated static rwRt
            if (groundRadarImage != null && grDispatcher.outputRT != null &&
                groundRadarImage.texture != grDispatcher.outputRT)
            {
                groundRadarImage.texture = grDispatcher.outputRT;
            }

            // Keep spotlight SAR lock beam dead-centered on target even if manual azimuth slew was active
            if (grDispatcher.isLocked && radarUI.radarCtrlr != null && radarUI.radarCtrlr.azimuthTransform != null)
            {
                radarUI.radarCtrlr.azimuthTransform.localRotation = Quaternion.identity;
            }
        }

        private void LateUpdate()
        {
            if (!initialized || radarUI == null || grDispatcher == null || !grDispatcher.isLocked || !IsAgMode())
                return;

            // Clamp widened Spotlight SAR FOV/sweep at very close range (e.g. buzzing a carrier)
            // so Unity camera projection never distorts past 90 deg or exceeds the 120 deg AESA gimbal.
            if (groundRadarCam != null && groundRadarCam.fieldOfView > 90f)
            {
                groundRadarCam.fieldOfView = 90f;
            }
            if (radarUI.playerRadar != null && radarUI.playerRadar.rotationRange > 120f)
            {
                radarUI.playerRadar.rotationRange = 120f;
                radarUI.playerRadar.rotationSpeed = 120f * radarUI.gRadarLockedScanSpeed;
            }
        }

        internal void CleanupResources()
        {
            if (radarUI != null)
            {
                radarUI.OnToggledAGMode -= HandleToggledAGMode;
                if (radarUI.grDispatcher == grDispatcher)
                    radarUI.grDispatcher = null;
                if (radarUI.groundRadarImage == groundRadarImage)
                    radarUI.groundRadarImage = null;
                radarUI.gRadarLockedCamFovFactor = savedLockedCamFovFactor;
                AirGroundRadarPatch.UnregisterRadarUI(radarUI);
            }

            if (groundRadarImage != null)
            {
                Destroy(groundRadarImage.gameObject);
                groundRadarImage = null;
            }

            if (grDispatcherHost != null)
            {
                Destroy(grDispatcherHost);
                grDispatcherHost = null;
                grDispatcher = null;
            }

            if (groundRadarCam != null)
            {
                Destroy(groundRadarCam.gameObject);
                groundRadarCam = null;
            }

            if (radarRT != null)
            {
                radarRT.Release();
                Destroy(radarRT);
                radarRT = null;
            }

            if (radarLockedRT != null)
            {
                radarLockedRT.Release();
                Destroy(radarLockedRT);
                radarLockedRT = null;
            }

            if (enemyGroundSprite != null)
            {
                Destroy(enemyGroundSprite);
                enemyGroundSprite = null;
            }

            if (friendlyGroundSprite != null)
            {
                Destroy(friendlyGroundSprite);
                friendlyGroundSprite = null;
            }

            if (enemyGroundTex != null)
            {
                Destroy(enemyGroundTex);
                enemyGroundTex = null;
            }

            if (friendlyGroundTex != null)
            {
                Destroy(friendlyGroundTex);
                friendlyGroundTex = null;
            }
        }

        private void OnDestroy()
        {
            CleanupResources();
            AirGroundRadarPatch.Unregister(this);
        }
    }
}
