using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;

namespace F16RealismMod
{
    internal enum F16EngineVariant
    {
        Block70Ge129 = 0, // General Electric F110-GE-129 (76.5 kN MIL / 131.0 kN AB)
        Block72Pw229 = 1  // Pratt & Whitney F100-PW-229 EEP (79.2 kN MIL / 129.7 kN AB)
    }

    /// <summary>
    /// Pure-managed flight envelope, CFT mass/TWR, and external store RCS math for F-16 Block 70/72.
    /// Kept free of HarmonyLib static initializers for offline regression verification.
    /// </summary>
    internal static class F16AirframeLogic
    {
        internal const float InternalFuelLiters = 3890.0f;
        internal const float F16FuelDensityTonnesPerLiter = 0.00084f; // JP-8 (0.84 kg/L)
        internal const float CftFuelLiters = 1703.0f;                 // 450 US gal conformal fuel tanks
        internal const float Block70BaseMassTonnes = 9.207f;          // 20,300 lb reinforced 12,000-hr airframe
        internal const float CftDryMassTonnes = 0.270f;               // ~595 lb empty CFT structure
        internal const float CftDragDelta = 0.0025f;
        internal const float CftRcsDelta = 0.08f;
        internal const float Cat1MaxG = 9.0f;
        internal const float Cat3MaxG = 6.2f;
        internal const float MaxEngineSwapSurfaceSpeedMs = 2.5f;

        /// <summary>
        /// Engine variant swaps (Block 70 F110-GE-129 vs Block 72 F100-PW-229 EEP) are only permitted
        /// while parked on the ramp or carrier deck — never during takeoff roll or in flight.
        /// </summary>
        internal static bool CanSwapEngineVariant(bool isLanded, float surfaceSpeedMs)
        {
            return isLanded && surfaceSpeedMs < MaxEngineSwapSurfaceSpeedMs;
        }

        /// <summary>
        /// Computes aircraft fuel capacity, loaded mass (tonnes), and sea-level static TWR for clean
        /// vs E12 CFT-mounted Block 70/72 configurations.
        /// </summary>
        internal static void ComputeVehicleMassAndTwr(
            bool cftMounted,
            float fuelFraction,
            float externalStoresTonnes,
            float thrustKn,
            out float maxFuelLiters,
            out float totalMassTonnes,
            out float twr)
        {
            float frac = Mathf.Clamp01(fuelFraction);
            maxFuelLiters = InternalFuelLiters + (cftMounted ? CftFuelLiters : 0f);
            float fuelMassTonnes = maxFuelLiters * frac * F16FuelDensityTonnesPerLiter;
            float dryCft = cftMounted ? CftDryMassTonnes : 0f;
            totalMassTonnes = Block70BaseMassTonnes + dryCft + fuelMassTonnes + Mathf.Max(0f, externalStoresTonnes);
            twr = totalMassTonnes > 0.1f ? (thrustKn / (totalMassTonnes * 9.81f)) : 0f;
        }

        /// <summary>
        /// Schedules DFLCC G-limit smoothly with AoA (CAT I ~25 deg AoA wall) and heavy A/G store weight
        /// (CAT III transition above ~2.5 t external stores).
        /// </summary>
        internal static float ComputeScheduledGLimit(float aoaDeg, float externalStoreMassTonnes)
        {
            // Heavy A/G stores smoothly lower structural G-limit from CAT I (9.0G) toward CAT III (6.2G)
            float storeBlend = Mathf.InverseLerp(2.2f, 5.5f, externalStoreMassTonnes);
            float baseLimit = Mathf.Lerp(Cat1MaxG, Cat3MaxG, storeBlend);

            // DFLCC AoA limiter tapers commanded G sharply past 19 deg toward the 25.5 deg CAT I AoA ceiling
            float aoaScale = 1.0f - 0.65f * Mathf.InverseLerp(19.0f, 26.0f, Mathf.Abs(aoaDeg));
            return Mathf.Clamp(baseLimit * aoaScale, 2.2f, Cat1MaxG);
        }

        /// <summary>
        /// Evaluates size-proportional per-munition RCS for external F-16 stores so small AAMs / SDBs
        /// do not incur VTOL VR's flat +3.0 m^2 per-missile penalty.
        /// </summary>
        internal static float GetExternalPerMissileRcs(string equipName, string shortName)
        {
            string id = ((equipName ?? string.Empty) + " " + (shortName ?? string.Empty)).ToLowerInvariant();

            if (id.Contains("aim9") || id.Contains("aim-9") ||
                id.Contains("airst") || id.Contains("airs-t") || id.Contains("iris-t") ||
                id.Contains("gbu39") || id.Contains("gbu-39") ||
                id.Contains("gbu53") || id.Contains("gbu-53"))
                return 0.40f;

            if (id.Contains("apkws") || id.Contains("agm-27"))
                return 0.12f;

            if (id.Contains("gbu38") || id.Contains("gbu-38") ||
                id.Contains("gbu54") || id.Contains("gbu-54") ||
                id.Contains("gbu12") || id.Contains("gbu-12") ||
                id.Contains("mk82") || id.Contains("mk-82"))
                return 0.85f;

            if (id.Contains("aim120") || id.Contains("aim-120") || id.Contains("amraam") ||
                id.Contains("aim7") || id.Contains("aim-7") ||
                id.Contains("harm") || id.Contains("aargm") || id.Contains("agm88") || id.Contains("agm-88") ||
                id.Contains("maverick") || id.Contains("agm65") || id.Contains("agm-65"))
                return 1.05f;

            if (id.Contains("cbu97") || id.Contains("cbu-97"))
                return 1.25f;

            if (id.Contains("gbu31") || id.Contains("gbu-31") ||
                id.Contains("gbu10") || id.Contains("gbu-10") ||
                id.Contains("mk84") || id.Contains("mk-84"))
                return 1.65f;

            if (id.Contains("agm161") || id.Contains("agm-161"))
                return 1.90f;

            if (id.Contains("agm89") || id.Contains("agm-89"))
                return 2.40f;

            return 1.20f;
        }
    }

    internal sealed class F16PrefabAirframeState : MonoBehaviour
    {
        public ModuleEngine Engine;
        public float OrigMaxThrust;
        public float OrigAbThrustMult;
        public float OrigFuelDrain;
        public float OrigSpoolRate;
        public bool OrigUseSpeedCurve;
        public SOCurve OrigSpeedCurve;
        public bool OrigUseAtmosCurve;
        public SOCurve OrigAtmosCurve;

        public AutoPilot PatchedAutoPilot;
        public bool OrigAutoPilotEnginesNull;
        public List<ModuleEngine> OrigAutoPilotEngines;

        public OverGWarning PatchedOverG;
        public float OrigOverGMaxG;

        public MassUpdater PatchedMass;
        public float OrigBaseMass;
    }

    /// <summary>
    /// Upgrades the F-16C prefab &amp; spawned flight instances to Block 70/72 propulsion, reinforced
    /// airframe mass, DFLCC AoA-scheduled G-limiter, and Have Glass V external store RCS scaling:
    /// - Repairs dangling AutoPilot.engines (leftover VTOL4 Kestrel references -> f16-Engine)
    /// - Fixes OverGWarning.maxG (8.0G -> 9.0G matching F-16 9G structural envelope)
    /// - Installs authentic Block 70 F110-GE-129 / Block 72 F100-PW-229 EEP DEEC spool &amp; F-16 NSI
    ///   normal-shock inlet Mach-2.05 curves (switchable on MFD OPT -> R5)
    /// - Sets clean reinforced Block 70/72 empty mass (9.207 t); optional 450-gal CFTs are mounted
    ///   in the rearming bay on dedicated hardpoint E12 (F16LoadoutPatch) so weight, TWR, fuel,
    ///   and drag update natively before flight.
    /// - Applies DFLCC CAT I/III AoA-scheduled G-limiting and size-proportional external store RCS.
    /// </summary>
    internal static class F16EngineAndAirframePatch
    {
        // Block 70: F110-GE-129 (SL MIL = 102 * 0.75 = 76.5 kN / 17,200 lbf; AB = 102 * 1.284 = 131.0 kN / 29,443 lbf)
        internal const float Ge129MaxThrust = 102.0f;
        internal const float Ge129AbMult = 1.284f;
        internal const float Ge129FuelDrain = 1.88f;
        internal const float Ge129SpoolRate = 1.05f;

        // Block 72: F100-PW-229 EEP (SL MIL = 105.6 * 0.75 = 79.2 kN / 17,800 lbf; AB = 105.6 * 1.228 = 129.7 kN / 29,160 lbf)
        internal const float Pw229MaxThrust = 105.6f;
        internal const float Pw229AbMult = 1.228f;
        internal const float Pw229FuelDrain = 1.81f;
        internal const float Pw229SpoolRate = 1.15f;

        private static GameObject patchedPrefab;
        private static SOCurve f16NsiSpeedCurve;
        private static SOCurve f16AtmosCurve;
        private static F16EngineVariant selectedVariant = F16EngineVariant.Block70Ge129;

        internal static F16EngineVariant SelectedVariant => selectedVariant;

        private static AnimationCurve BuildLinearCurve(float[] times, float[] values)
        {
            int n = times.Length;
            Keyframe[] keys = new Keyframe[n];
            for (int i = 0; i < n; i++)
            {
                float inTan = i > 0 ? (values[i] - values[i - 1]) / (times[i] - times[i - 1]) : 0f;
                float outTan = i < n - 1 ? (values[i + 1] - values[i]) / (times[i + 1] - times[i]) : 0f;
                keys[i] = new Keyframe(times[i], values[i], inTan, outTan);
            }
            return new AnimationCurve(keys);
        }

        private static void EnsureCurves()
        {
            if (f16NsiSpeedCurve == null)
            {
                f16NsiSpeedCurve = ScriptableObject.CreateInstance<SOCurve>();
                f16NsiSpeedCurve.name = "F16_Block70_NSI_SpeedCurve";
                f16NsiSpeedCurve.hideFlags = HideFlags.HideAndDontSave;
                // Fixed Normal-Shock Inlet (NSI): crisp transonic acceleration through Mach 1.2-1.6,
                // tapering cleanly past 590 m/s to cap clean high-altitude dash at ~Mach 2.02-2.05.
                f16NsiSpeedCurve.curve = BuildLinearCurve(
                    new float[] { 0f, 180f, 340f, 470f, 560f, 625f, 680f, 760f },
                    new float[] { 1.00f, 1.10f, 1.38f, 1.68f, 1.48f, 0.92f, 0.35f, 0.05f });
            }

            if (f16AtmosCurve == null)
            {
                f16AtmosCurve = ScriptableObject.CreateInstance<SOCurve>();
                f16AtmosCurve.name = "F16_Block70_AtmosCurve";
                f16AtmosCurve.hideFlags = HideFlags.HideAndDontSave;
                f16AtmosCurve.curve = BuildLinearCurve(
                    new float[] { 0.00f, 0.14f, 0.25f, 0.60f, 1.00f },
                    new float[] { 0.00f, 0.28f, 0.44f, 0.80f, 1.00f });
            }
        }

        internal static void ApplyVariantToEngine(ModuleEngine eng, F16EngineVariant variant)
        {
            if (eng == null) return;
            EnsureCurves();
            if (variant == F16EngineVariant.Block72Pw229)
            {
                eng.maxThrust = Pw229MaxThrust;
                eng.abThrustMult = Pw229AbMult;
                eng.fuelDrain = Pw229FuelDrain;
                eng.spoolRate = Pw229SpoolRate;
            }
            else
            {
                eng.maxThrust = Ge129MaxThrust;
                eng.abThrustMult = Ge129AbMult;
                eng.fuelDrain = Ge129FuelDrain;
                eng.spoolRate = Ge129SpoolRate;
            }
            eng.useSpeedCurve = true;
            eng.speedCurve = f16NsiSpeedCurve;
            eng.useAtmosCurve = true;
            eng.atmosCurve = f16AtmosCurve;
        }

        public static void ApplyToPrefab(PlayerVehicle f16)
        {
            if (f16 == null || f16.vehiclePrefab == null || f16.vehiclePrefab == patchedPrefab)
                return;

            CleanupPrefab();
            GameObject prefab = f16.vehiclePrefab;
            ModuleEngine engine = prefab.GetComponentInChildren<ModuleEngine>(true);
            if (engine == null) return;

            EnsureCurves();
            F16PrefabAirframeState state = prefab.GetComponent<F16PrefabAirframeState>()
                ?? prefab.AddComponent<F16PrefabAirframeState>();

            // 1. Engine DEEC spool & NSI curves
            state.Engine = engine;
            state.OrigMaxThrust = engine.maxThrust;
            state.OrigAbThrustMult = engine.abThrustMult;
            state.OrigFuelDrain = engine.fuelDrain;
            state.OrigSpoolRate = engine.spoolRate;
            state.OrigUseSpeedCurve = engine.useSpeedCurve;
            state.OrigSpeedCurve = engine.speedCurve;
            state.OrigUseAtmosCurve = engine.useAtmosCurve;
            state.OrigAtmosCurve = engine.atmosCurve;
            ApplyVariantToEngine(engine, selectedVariant);

            // 2. Repair dangling AutoPilot.engines (VTOL4 Kestrel -> F-16 F110/F100 engine)
            AutoPilot ap = prefab.GetComponent<AutoPilot>() ?? prefab.GetComponentInChildren<AutoPilot>(true);
            if (ap != null)
            {
                state.PatchedAutoPilot = ap;
                state.OrigAutoPilotEnginesNull = ap.engines == null;
                state.OrigAutoPilotEngines = ap.engines != null ? new List<ModuleEngine>(ap.engines) : null;
                ap.engines = new List<ModuleEngine> { engine };
            }

            // 3. Raise OverGWarning.maxG from 8.0G to 9.0G
            OverGWarning overG = prefab.GetComponentInChildren<OverGWarning>(true);
            if (overG != null)
            {
                state.PatchedOverG = overG;
                state.OrigOverGMaxG = overG.maxG;
                overG.maxG = 9.0f;
            }

            // 4. Clean reinforced Block 70/72 empty airframe mass (9.207 t); CFTs mount via E12 hardpoint
            MassUpdater mass = prefab.GetComponent<MassUpdater>();
            if (mass != null)
            {
                state.PatchedMass = mass;
                state.OrigBaseMass = mass.baseMass;
                mass.baseMass = F16AirframeLogic.Block70BaseMassTonnes;
            }

            patchedPrefab = prefab;
            Main.Log("Applied F-16C/D Block 70/72 propulsion, AutoPilot.engines fix, 9G OverGWarning, and 9.207 t clean airframe baseline (CFTs mount on E12).");
        }

        public static void AttachToSpawnedF16(PlayerVehicleSetup pvs)
        {
            if (pvs == null || pvs.gameObject == null || !F16VehicleUtil.IsF16GameObject(pvs.gameObject))
                return;

            var ctrl = pvs.gameObject.GetComponent<F16AirframeRuntimeController>();
            if (ctrl == null)
                ctrl = pvs.gameObject.AddComponent<F16AirframeRuntimeController>();
            ctrl.InitializeForVehicle(pvs.gameObject);
        }

        public static void CleanupPrefab()
        {
            foreach (var ctrl in Resources.FindObjectsOfTypeAll<F16AirframeRuntimeController>())
            {
                if (ctrl != null)
                {
                    ctrl.Shutdown();
                    UnityEngine.Object.Destroy(ctrl);
                }
            }

            foreach (var state in Resources.FindObjectsOfTypeAll<F16PrefabAirframeState>())
            {
                if (state == null) continue;
                if (state.Engine != null)
                {
                    state.Engine.maxThrust = state.OrigMaxThrust;
                    state.Engine.abThrustMult = state.OrigAbThrustMult;
                    state.Engine.fuelDrain = state.OrigFuelDrain;
                    state.Engine.spoolRate = state.OrigSpoolRate;
                    state.Engine.useSpeedCurve = state.OrigUseSpeedCurve;
                    state.Engine.speedCurve = state.OrigSpeedCurve;
                    state.Engine.useAtmosCurve = state.OrigUseAtmosCurve;
                    state.Engine.atmosCurve = state.OrigAtmosCurve;
                }
                if (state.PatchedAutoPilot != null)
                {
                    state.PatchedAutoPilot.engines = state.OrigAutoPilotEnginesNull ? null : state.OrigAutoPilotEngines;
                }
                if (state.PatchedOverG != null)
                {
                    state.PatchedOverG.maxG = state.OrigOverGMaxG;
                }
                if (state.PatchedMass != null)
                {
                    state.PatchedMass.baseMass = state.OrigBaseMass;
                }
                UnityEngine.Object.Destroy(state);
            }

            patchedPrefab = null;
            if (f16NsiSpeedCurve != null) { UnityEngine.Object.Destroy(f16NsiSpeedCurve); f16NsiSpeedCurve = null; }
            if (f16AtmosCurve != null) { UnityEngine.Object.Destroy(f16AtmosCurve); f16AtmosCurve = null; }
        }

        internal static void SetSelectedVariant(F16EngineVariant variant)
        {
            selectedVariant = variant;
        }

        internal static bool TryComputeF16LauncherRcs(HPEquipMissileLauncher launcher, out float rcs)
        {
            rcs = 0f;
            if (launcher == null || launcher.weaponManager == null)
                return false;
            if (!F16VehicleUtil.IsF16GameObject(launcher.weaponManager.gameObject))
                return false;

            int count = launcher.ml != null ? launcher.ml.missileCount : 0;
            float perMsl = F16AirframeLogic.GetExternalPerMissileRcs(
                launcher.gameObject != null ? launcher.gameObject.name : string.Empty,
                launcher.shortName);
            rcs = launcher.baseRadarCrossSection + count * perMsl;
            return true;
        }
    }

    /// <summary>
    /// Per-aircraft Block 70/72 runtime controller:
    /// - DFLCC CAT I / CAT III AoA-scheduled G-limiter
    /// - MFD OPT -> R5 toggle for Block 70 (F110-GE-129) vs Block 72 (F100-PW-229 EEP)
    /// - Ensures spawned instance AutoPilot.engines &amp; OverGWarning are repaired even if spawned before prefab patch.
    /// </summary>
    internal sealed class F16AirframeRuntimeController : MonoBehaviour
    {
        private bool initStarted;
        private bool initialized;
        private bool shutdown;

        private ModuleEngine engine;
        private FlightInfo flightInfo;
        private FlightAssist flightAssist;
        private WeaponManager wm;

        private float origFlightAssistGLimit = 9.4f;
        private F16EngineVariant activeVariant = F16EngineVariant.Block70Ge129;

        private F16PageButton engineToggleBtn;
        private UnityEvent optActivated;
        private HUDMessages hudMessages;
        private bool lastCanSwapEngine = true;
        private float clearHudMsgTime;
        private float cachedStoreMass;
        private float nextStoreMassTime;

        private const string EngineHudMsgKey = "F16_ENG_SWAP";

        public void InitializeForVehicle(GameObject f16Root)
        {
            if (initStarted || shutdown) return;
            initStarted = true;
            StartCoroutine(SetupAfterFrame(f16Root));
        }

        private System.Collections.IEnumerator SetupAfterFrame(GameObject f16Root)
        {
            yield return null;
            if (shutdown || initialized || f16Root == null) yield break;

            Transform localTf = F16VehicleUtil.FindActiveLocalTransform(f16Root);
            if (localTf == null)
            {
                Destroy(this);
                yield break;
            }

            engine = f16Root.GetComponentInChildren<ModuleEngine>(true);
            flightInfo = f16Root.GetComponent<FlightInfo>() ?? f16Root.GetComponentInChildren<FlightInfo>(true);
            flightAssist = f16Root.GetComponent<FlightAssist>();
            wm = f16Root.GetComponent<WeaponManager>();
            if (wm != null && wm.vm != null)
                hudMessages = wm.vm.hudMessages;
            lastCanSwapEngine = CanSwapEngineNow();

            // Guarantee P0 repairs on live instance even if spawned early
            if (engine != null)
            {
                AutoPilot ap = f16Root.GetComponent<AutoPilot>() ?? f16Root.GetComponentInChildren<AutoPilot>(true);
                if (ap != null && (ap.engines == null || ap.engines.Count == 0 || ap.engines[0] != engine))
                    ap.engines = new List<ModuleEngine> { engine };

                activeVariant = F16EngineAndAirframePatch.SelectedVariant;
                F16EngineAndAirframePatch.ApplyVariantToEngine(engine, activeVariant);
            }

            OverGWarning overG = localTf.GetComponentInChildren<OverGWarning>(true);
            if (overG != null && overG.maxG < 9.0f)
                overG.maxG = 9.0f;

            if (flightAssist != null)
                origFlightAssistGLimit = flightAssist.gLimit;

            InstallMfdToggles(localTf);
            initialized = true;
        }

        private void InstallMfdToggles(Transform localTf)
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

            // Options -> R5: Block 70 (F110-GE-129) / Block 72 (F100-PW-229) engine switch
            if (optionsPage != null && !F16PageButton.IsOccupied(optionsPage, MFD.MFDButtons.R5))
            {
                var engBtn = new MFDPage.MFDButtonInfo
                {
                    button = MFD.MFDButtons.R5,
                    label = GetEngineLabel(),
                    toolTip = "Toggle Block 70 F110-GE-129 / Block 72 F100-PW-229 Engine",
                    OnPress = new UnityEvent(),
                    OnHold = new UnityEvent(),
                    OnRelease = new UnityEvent()
                };
                engBtn.OnPress.AddListener(ToggleEngineVariant);
                engineToggleBtn = new F16PageButton(optionsPage, engBtn);
                optActivated = optionsPage.OnActivatePage;
                optActivated?.AddListener(RefreshEngineButton);
            }
        }

        private bool CanSwapEngineNow()
        {
            if (flightInfo == null) return true;
            return F16AirframeLogic.CanSwapEngineVariant(flightInfo.isLanded, flightInfo.surfaceSpeed);
        }

        private string GetEngineLabel()
        {
            bool parked = CanSwapEngineNow();
            if (activeVariant == F16EngineVariant.Block72Pw229)
                return parked ? "B72 PW" : "PW LCK";
            return parked ? "B70 GE" : "GE LCK";
        }

        private void RefreshEngineButton()
        {
            if (engineToggleBtn == null) return;
            engineToggleBtn.Button.label = GetEngineLabel();
            engineToggleBtn.Refresh();
        }

        private void FlashEngineHudMessage(string text, float durationSec)
        {
            if (hudMessages == null && wm != null && wm.vm != null)
                hudMessages = wm.vm.hudMessages;
            if (hudMessages == null) return;
            hudMessages.SetMessage(EngineHudMsgKey, text);
            clearHudMsgTime = Time.time + durationSec;
        }

        public void ToggleEngineVariant()
        {
            if (shutdown || engine == null) return;
            if (!CanSwapEngineNow())
            {
                RefreshEngineButton();
                FlashEngineHudMessage("ENGINE SWAP: PARKED ONLY", 2.5f);
                Main.Log("F-16 engine swap blocked while taxiing or airborne.");
                return;
            }

            activeVariant = (activeVariant == F16EngineVariant.Block70Ge129)
                ? F16EngineVariant.Block72Pw229
                : F16EngineVariant.Block70Ge129;
            F16EngineAndAirframePatch.SetSelectedVariant(activeVariant);
            F16EngineAndAirframePatch.ApplyVariantToEngine(engine, activeVariant);
            RefreshEngineButton();
            string label = activeVariant == F16EngineVariant.Block72Pw229
                ? "Block 72 F100-PW-229 EEP"
                : "Block 70 F110-GE-129";
            FlashEngineHudMessage(activeVariant == F16EngineVariant.Block72Pw229
                ? "ENGINE: B72 F100-PW-229"
                : "ENGINE: B70 F110-GE-129", 2.0f);
            Main.Log("F-16 propulsion switched to " + label + ".");
        }

        private void FixedUpdate()
        {
            if (!initialized || shutdown || flightAssist == null || flightInfo == null)
                return;

            if (clearHudMsgTime > 0f && Time.time >= clearHudMsgTime)
            {
                clearHudMsgTime = 0f;
                if (hudMessages != null)
                    hudMessages.RemoveMessage(EngineHudMsgKey);
            }

            bool canSwap = CanSwapEngineNow();
            if (canSwap != lastCanSwapEngine)
            {
                lastCanSwapEngine = canSwap;
                RefreshEngineButton();
            }

            if (Time.time >= nextStoreMassTime)
            {
                nextStoreMassTime = Time.time + 1.0f;
                cachedStoreMass = EstimateExternalStoreMass();
            }

            if (flightInfo.isLanded)
            {
                flightAssist.gLimit = origFlightAssistGLimit;
                return;
            }

            flightAssist.gLimit = F16AirframeLogic.ComputeScheduledGLimit(flightInfo.aoa, cachedStoreMass);
        }

        private float EstimateExternalStoreMass()
        {
            if (wm == null) return 0f;
            float total = 0f;
            int count = wm.equipCount;
            for (int i = 1; i < count; i++) // skip HP 0 internal gun
            {
                HPEquippable eq = wm.GetEquip(i);
                if (eq != null)
                    total += Mathf.Max(0f, eq.GetEstimatedMass());
            }
            return total;
        }

        internal void Shutdown()
        {
            if (shutdown) return;
            shutdown = true;
            initialized = false;
            enabled = false;
            StopAllCoroutines();

            if (clearHudMsgTime > 0f && hudMessages != null)
            {
                clearHudMsgTime = 0f;
                hudMessages.RemoveMessage(EngineHudMsgKey);
            }

            if (flightAssist != null)
                flightAssist.gLimit = origFlightAssistGLimit;

            if (engineToggleBtn != null)
            {
                optActivated?.RemoveListener(RefreshEngineButton);
                engineToggleBtn.Button.OnPress.RemoveListener(ToggleEngineVariant);
                engineToggleBtn.Restore();
                engineToggleBtn = null;
            }
            optActivated = null;
        }

        private void OnDestroy()
        {
            Shutdown();
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlight")]
    internal static class PlayerVehicleSetup_SetupForFlight_F16Airframe_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { F16EngineAndAirframePatch.AttachToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing F-16 airframe/propulsion: " + ex); }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlightMP")]
    internal static class PlayerVehicleSetup_SetupForFlightMP_F16Airframe_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { F16EngineAndAirframePatch.AttachToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing F-16 MP airframe/propulsion: " + ex); }
        }
    }

    [HarmonyPatch(typeof(HPEquipMissileLauncher), "_GetRadarCrossSection")]
    internal static class HPEquipMissileLauncher_GetRcs_F16_Patch
    {
        private static bool Prefix(HPEquipMissileLauncher __instance, ref float __result)
        {
            float rcs;
            if (F16EngineAndAirframePatch.TryComputeF16LauncherRcs(__instance, out rcs))
            {
                __result = rcs;
                return false;
            }
            return true;
        }
    }
}
