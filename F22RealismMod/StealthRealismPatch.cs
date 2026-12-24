using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;

namespace F22RealismMod
{
    /// <summary>
    /// Realistic 5th-generation stealth physics for the F-22A Raptor (scoped strictly to F-22A):
    /// 1. True all-aspect low-observable RCS curve eliminating the coarse 18-sample +/-15..30 deg
    ///    belly/top bleed (0.12 nose, 0.36 at 30 deg crank, 0.42 at +/-20 deg alt, 1.40 beam,
    ///    0.40 rear, 4.50 belly/top).
    /// 2. Realistic recessed internal weapon bay RCS spike when bay doors cycle open (0.15 + 0.20/msl
    ///    plus the 0.50 open-bay door penalty, instead of VTOL VR's flat +3.0/msl external penalty).
    /// 3. Size-proportional external wing store RCS so "beast mode" genuinely degrades stealth
    ///    without tiny SDBs out-flaring 600-gallon drop tanks.
    /// 4. Automatic AN/APG-77 LPI radar enabled by default at mission start (respecting quickloads
    ///    and still freely toggleable on the TSD).
    /// 5. 2D serrated vectoring-nozzle IR stealth using VTOL VR's native AspectHeat (0.35 front /
    ///    0.55 side / 0.85 rear) and cooled dry exhaust (thrustHeatMult 25 -> 18) while preserving
    ///    the full 2x afterburner heat penalty.
    /// </summary>
    internal static class StealthRealismPatch
    {
        // Unity copies these baselines with the prefab and remaps the component
        // and transform references, including on clones that never run Awake.
        [Serializable]
        internal sealed class EngineBackup
        {
            public ModuleEngine Engine;
            public float Multiplier;
            public HeatEmitter Emitter;
            public AspectHeat Aspect;
            public Transform AspectTransform;
            public bool HasAspect;
            [NonSerialized] public bool CapturedHere;
        }

        [Serializable]
        internal sealed class ReturnBackup
        {
            public RadarCrossSection Component;
            public float[] Values;
            public float[] Installed;
            [NonSerialized] public List<RadarCrossSection.RadarReturn> Returns;
            [NonSerialized] public object FinalReturns;
            [NonSerialized] public object FinalSize;
            [NonSerialized] public float InstalledSize;
            [NonSerialized] public bool CapturedFinal;
            [NonSerialized] public int InstanceId;
        }

        // All-aspect F-22A airframe RCS constants (clean, internal bays closed)
        private const float NoseRcs = 0.12f;
        private const float BeamRcs = 1.40f;
        private const float RearRcs = 0.40f;
        private const float TopBottomRcs = 4.50f;
        private const float FrontAzExponent = 2.4f;
        private const float ElevationExponent = 2.5f;

        // Recessed RAM-lined internal bay weapon exposure while bay doors are open
        private const float InternalBayRackRcs = 0.15f;
        private const float InternalBayPerMissileRcs = 0.20f;

        // 2D thrust-vectoring cooled nozzle IR signature
        private const float CooledThrustHeatMult = 18.0f;
        private const float NozzleFrontIrMult = 0.35f;
        private const float NozzleSideIrMult = 0.55f;
        private const float NozzleRearIrMult = 0.85f;

        private static readonly HashSet<int> F22RcsInstanceIds = new HashSet<int>();
        private static readonly FieldInfo HasAspectHeatField = AccessTools.Field(typeof(HeatEmitter), "hasAspectHeat");
        private static readonly FieldInfo FinalReturnsField = AccessTools.Field(typeof(RadarCrossSection), "finalReturns");
        private static readonly FieldInfo FinalSizeField = AccessTools.Field(typeof(RadarCrossSection), "finalSize");

        private static AspectHeat sharedNozzleAspectHeat;

        private static F22StealthState GetState(GameObject root)
        {
            var state = root.GetComponent<F22StealthState>();
            if (state != null && state.Retired)
            {
                foreach (var candidate in root.GetComponents<F22StealthState>())
                    if (!candidate.Retired) return candidate;
                state = null;
            }
            return state != null ? state : root.AddComponent<F22StealthState>();
        }

        internal static void Unregister(int id)
        {
            F22RcsInstanceIds.Remove(id);
        }

        public static void Cleanup()
        {
            foreach (var state in Resources.FindObjectsOfTypeAll<F22StealthState>())
            {
                if (state == null || state.Retired) continue;
                for (int i = state.Engines.Count - 1; i >= 0; i--)
                {
                    EngineBackup b = state.Engines[i];
                    if (b.Engine != null && b.Engine.thrustHeatMult == CooledThrustHeatMult)
                        b.Engine.thrustHeatMult = b.Multiplier;
                    if (b.Emitter == null || b.Emitter.aspectHeat != sharedNozzleAspectHeat) continue;
                    b.Emitter.aspectHeat = b.Aspect;
                    if (b.Emitter.heatAspectTransform == state.transform)
                        b.Emitter.heatAspectTransform = b.AspectTransform;
                    if (HasAspectHeatField != null && (bool)HasAspectHeatField.GetValue(b.Emitter))
                    {
                        // Awake derives this private, nonserialized flag from the asset.
                        HasAspectHeatField.SetValue(b.Emitter, b.CapturedHere ? b.HasAspect : b.Aspect != null);
                    }
                }
                foreach (var b in state.Returns)
                {
                    RadarCrossSection rcs = b.Component;
                    if (rcs == null) continue;
                    var returns = b.Returns ?? rcs.returns;
                    if (returns != null && b.Values != null && returns.Count == b.Values.Length)
                    {
                        for (int i = 0; i < returns.Count; i++)
                        {
                            var sample = returns[i];
                            if (sample.returnValue != b.Installed[i]) continue;
                            sample.returnValue = b.Values[i];
                            returns[i] = sample;
                        }
                    }
                    if (!b.CapturedFinal) continue;
                    if (FinalReturnsField != null && ReferenceEquals(FinalReturnsField.GetValue(rcs), b.Returns))
                        FinalReturnsField.SetValue(rcs, b.FinalReturns);
                    if (FinalSizeField != null && (float)FinalSizeField.GetValue(rcs) == b.InstalledSize)
                        FinalSizeField.SetValue(rcs, b.FinalSize);
                }
                state.Engines.Clear();
                state.Returns.Clear();
                state.Retired = true;
                UnityEngine.Object.Destroy(state);
            }
            F22RcsInstanceIds.Clear();

            if (sharedNozzleAspectHeat == null) return;
            AspectHeat asset = sharedNozzleAspectHeat;
            sharedNozzleAspectHeat = null;
            foreach (var emitter in Resources.FindObjectsOfTypeAll<HeatEmitter>())
            {
                if (emitter != null && emitter.aspectHeat == asset)
                {
                    // A separately cloned child or another consumer still owns a reference.
                    asset.hideFlags &= ~HideFlags.DontUnloadUnusedAsset;
                    return;
                }
            }
            UnityEngine.Object.Destroy(asset);
        }

        private static AspectHeat GetOrCreateNozzleAspectHeat()
        {
            if (sharedNozzleAspectHeat == null)
            {
                sharedNozzleAspectHeat = ScriptableObject.CreateInstance<AspectHeat>();
                sharedNozzleAspectHeat.name = "F22A_2DNozzleAspectHeat";
                sharedNozzleAspectHeat.hideFlags = HideFlags.DontUnloadUnusedAsset;
                sharedNozzleAspectHeat.front = NozzleFrontIrMult;
                sharedNozzleAspectHeat.side = NozzleSideIrMult;
                sharedNozzleAspectHeat.rear = NozzleRearIrMult;
            }
            return sharedNozzleAspectHeat;
        }

        /// <summary>
        /// Evaluates smooth, C1-continuous all-aspect clean F-22A airframe RCS for a local-space
        /// unit vector pointing FROM the F-22A TOWARD the illuminating radar (+Z nose, -Z rear,
        /// +/-X beam, +/-Y top/bottom).
        /// </summary>
        public static float EvalF22AirframeRcs(Vector3 localDirToRadar)
        {
            float absY = Mathf.Clamp01(Mathf.Abs(localDirToRadar.y));
            float horizLen = Mathf.Sqrt(
                localDirToRadar.x * localDirToRadar.x +
                localDirToRadar.z * localDirToRadar.z);

            float rcsHoriz;
            if (horizLen > 1e-5f)
            {
                float sinAz = Mathf.Clamp01(Mathf.Abs(localDirToRadar.x) / horizLen);
                if (localDirToRadar.z >= 0f)
                {
                    // Front hemisphere: 0 deg = 0.12, 30 deg = 0.36, 90 deg = 1.40
                    rcsHoriz = NoseRcs + (BeamRcs - NoseRcs) * Mathf.Pow(sinAz, FrontAzExponent);
                }
                else
                {
                    // Rear hemisphere: 90 deg = 1.40, 150 deg = 0.65, 180 deg = 0.40
                    rcsHoriz = RearRcs + (BeamRcs - RearRcs) * (sinAz * sinAz);
                }
            }
            else
            {
                rcsHoriz = BeamRcs;
            }

            // Shallow elevation (+/-10..20 deg) stays stealthy; steep belly/top exposure ramps to 4.50
            float elBlend = Mathf.Pow(absY, ElevationExponent);
            return Mathf.Lerp(rcsHoriz, TopBottomRcs, elBlend);
        }

        public static bool IsRegisteredF22Rcs(RadarCrossSection rcs)
        {
            return rcs != null && F22RcsInstanceIds.Contains(rcs.GetInstanceID());
        }

        /// <summary>
        /// Registers an F-22A RadarCrossSection instance and updates its return samples so
        /// GetAverageCrossSection() and any external RCS inspectors match the realistic profile.
        /// </summary>
        public static void ConfigureRcsComponent(RadarCrossSection rcs)
        {
            if (rcs == null)
                return;

            GameObject root = rcs.transform.root != null ? rcs.transform.root.gameObject : rcs.gameObject;
            if (!TsdPrecisionTargeting.IsF22GameObject(root))
                return;

            var state = GetState(root);
            ReturnBackup backup = null;
            foreach (var saved in state.Returns)
                if (saved.Component == rcs) { backup = saved; break; }
            if (backup == null)
            {
                backup = new ReturnBackup { Component = rcs };
                state.Returns.Add(backup);
            }
            backup.InstanceId = rcs.GetInstanceID();
            F22RcsInstanceIds.Add(backup.InstanceId);
            if (!rcs.useProfile && !backup.CapturedFinal)
            {
                backup.FinalReturns = FinalReturnsField?.GetValue(rcs);
                backup.FinalSize = FinalSizeField?.GetValue(rcs);
                backup.CapturedFinal = true;
            }
            backup.Returns = rcs.returns;

            float mult = rcs.overrideMultiplier > 0.001f ? rcs.overrideMultiplier : 0.5f;
            float size = rcs.size > 0.001f ? rcs.size : 10.387f;
            float scaleDenom = 100f * mult * size;

            if (rcs.returns != null && rcs.returns.Count > 0 && scaleDenom > 0.001f)
            {
                bool capture = backup.Values == null || backup.Values.Length != rcs.returns.Count;
                if (capture)
                {
                    backup.Values = new float[rcs.returns.Count];
                    backup.Installed = new float[rcs.returns.Count];
                }
                for (int i = 0; i < rcs.returns.Count; i++)
                {
                    RadarCrossSection.RadarReturn ret = rcs.returns[i];
                    if (capture) backup.Values[i] = ret.returnValue;
                    if (ret.normal.sqrMagnitude > 1e-6f)
                    {
                        ret.returnValue = EvalF22AirframeRcs(ret.normal.normalized) / scaleDenom;
                        rcs.returns[i] = ret;
                    }
                    backup.Installed[i] = ret.returnValue;
                }
            }

            if (FinalReturnsField != null && rcs.returns != null && !rcs.useProfile)
            {
                FinalReturnsField.SetValue(rcs, rcs.returns);
            }
            if (FinalSizeField != null && !rcs.useProfile)
            {
                backup.InstalledSize = size;
                FinalSizeField.SetValue(rcs, size);
            }
        }

        /// <summary>
        /// Applies all stealth upgrades that belong on the F-22A prefab (and thus propagate to both
        /// singleplayer and multiplayer aircraft, including remote MP Raptors).
        /// </summary>
        public static void ApplyToF22Prefab(GameObject f22Prefab)
        {
            if (f22Prefab == null || !TsdPrecisionTargeting.IsF22GameObject(f22Prefab))
                return;

            ConfigureAllRcsOnVehicle(f22Prefab);
            ConfigureNozzleIrStealth(f22Prefab);
        }

        /// <summary>
        /// Applies runtime stealth upgrades to a spawned local F-22A instance, including defaulting
        /// AN/APG-77 LPI radar ON at sortie start.
        /// </summary>
        public static void ApplyToSpawnedF22(GameObject f22Root)
        {
            if (f22Root == null || !TsdPrecisionTargeting.IsF22GameObject(f22Root))
                return;

            ConfigureAllRcsOnVehicle(f22Root);
            ConfigureNozzleIrStealth(f22Root);

            F22LpiDefaultHelper lpiHelper = f22Root.GetComponent<F22LpiDefaultHelper>();
            if (lpiHelper == null)
            {
                f22Root.AddComponent<F22LpiDefaultHelper>();
            }

            WeaponManager wm = f22Root.GetComponent<WeaponManager>();
            if (wm != null)
            {
                wm.SetRCSDirty();
            }
        }

        private static void ConfigureAllRcsOnVehicle(GameObject f22Root)
        {
            RadarCrossSection[] rcsList = f22Root.GetComponentsInChildren<RadarCrossSection>(true);
            for (int i = 0; i < rcsList.Length; i++)
            {
                ConfigureRcsComponent(rcsList[i]);
            }
        }

        private static void ConfigureNozzleIrStealth(GameObject f22Root)
        {
            AspectHeat nozzleAspect = GetOrCreateNozzleAspectHeat();
            var state = GetState(f22Root);
            ModuleEngine[] engines = f22Root.GetComponentsInChildren<ModuleEngine>(true);
            int updated = 0;

            for (int i = 0; i < engines.Length; i++)
            {
                ModuleEngine eng = engines[i];
                if (eng == null) continue;

                bool captured = false;
                foreach (var saved in state.Engines)
                    if (saved.Engine == eng && saved.Emitter == eng.heat) { captured = true; break; }
                if (!captured)
                {
                    state.Engines.Add(new EngineBackup
                    {
                        Engine = eng,
                        Multiplier = eng.thrustHeatMult,
                        Emitter = eng.heat,
                        Aspect = eng.heat != null ? eng.heat.aspectHeat : null,
                        AspectTransform = eng.heat != null ? eng.heat.heatAspectTransform : null,
                        HasAspect = eng.heat != null && HasAspectHeatField != null && (bool)HasAspectHeatField.GetValue(eng.heat),
                        CapturedHere = true
                    });
                }
                eng.thrustHeatMult = CooledThrustHeatMult;

                if (eng.heat != null)
                {
                    eng.heat.aspectHeat = nozzleAspect;
                    eng.heat.heatAspectTransform = f22Root.transform;
                    if (HasAspectHeatField != null)
                    {
                        HasAspectHeatField.SetValue(eng.heat, true);
                    }
                    updated++;
                }
            }

            if (updated > 0)
            {
                Main.Log("Configured F-22A 2D-nozzle IR stealth on " + updated +
                         " engine(s) (thrustHeatMult=" + CooledThrustHeatMult.ToString("0.0") +
                         ", AspectHeat=" + NozzleFrontIrMult.ToString("0.00") + "/" +
                         NozzleSideIrMult.ToString("0.00") + "/" + NozzleRearIrMult.ToString("0.00") + ").");
            }
        }

        /// <summary>
        /// Computes realistic per-munition RCS for F-22A missile/bomb launchers:
        /// - Internal bays (HP 0..6, only evaluated while bay doors are open): recessed cavity RCS.
        /// - External wing hardpoints (HP 7..10): size-proportional RCS.
        /// </summary>
        public static bool TryComputeF22LauncherRcs(HPEquipMissileLauncher launcher, out float rcs)
        {
            rcs = 0f;
            if (launcher == null || launcher.weaponManager == null)
                return false;

            if (!TsdPrecisionTargeting.IsF22GameObject(launcher.weaponManager.gameObject))
                return false;

            int count = (launcher.ml != null) ? launcher.ml.missileCount : 0;

            // Internal weapon bays (HP 0..6): only reached when bay doors are open (rcsMasked == false)
            if (launcher.hardpointIdx >= 0 && launcher.hardpointIdx <= 6)
            {
                rcs = InternalBayRackRcs + count * InternalBayPerMissileRcs;
                return true;
            }

            // External wing hardpoints (HP 7..10): rack base RCS + size-proportional munition RCS
            float perMsl = GetExternalPerMissileRcs(launcher);
            rcs = launcher.baseRadarCrossSection + count * perMsl;
            return true;
        }

        private static float GetExternalPerMissileRcs(HPEquipMissileLauncher launcher)
        {
            string id = ((launcher.gameObject != null ? launcher.gameObject.name : "") + " " +
                         (launcher.shortName ?? "")).ToLowerInvariant();

            // Small munitions (SDB, Sidewinder, AIRS-T, SideARM)
            if (id.Contains("gbu39") || id.Contains("gbu-39") ||
                id.Contains("aim9") || id.Contains("aim-9") ||
                id.Contains("airst") || id.Contains("airs-t") || id.Contains("iris-t") ||
                id.Contains("agm126") || id.Contains("agm-126") || id.Contains("sidearm"))
            {
                return 0.45f;
            }

            // 500 lb bombs (GBU-38, Mk-82 / Mk-82 AIR)
            if (id.Contains("gbu38") || id.Contains("gbu-38") ||
                id.Contains("mk82") || id.Contains("mk-82"))
            {
                return 1.00f;
            }

            // Medium AAM & SEAD missiles (AIM-120D, AIM-260A, AGM-88 HARM)
            if (id.Contains("aim120") || id.Contains("aim-120") || id.Contains("amraam") ||
                id.Contains("aim260") || id.Contains("aim-260") ||
                id.Contains("agm88") || id.Contains("agm-88") || id.Contains("harm"))
            {
                return 1.20f;
            }

            // 1,000 lb / cluster bombs (GBU-32, Mk-83, CBU-97)
            if (id.Contains("gbu32") || id.Contains("gbu-32") ||
                id.Contains("mk83") || id.Contains("mk-83") ||
                id.Contains("cbu97") || id.Contains("cbu-97"))
            {
                return 1.40f;
            }

            // Stealth standoff cruise missile (AGM-161)
            if (id.Contains("agm161") || id.Contains("agm-161"))
            {
                return 2.50f;
            }

            // Heavy anti-ship cruise missile (AGM-89)
            if (id.Contains("agm89") || id.Contains("agm-89"))
            {
                return 2.80f;
            }

            return 1.50f;
        }
    }

    internal sealed class F22StealthState : MonoBehaviour
    {
        public List<StealthRealismPatch.EngineBackup> Engines = new List<StealthRealismPatch.EngineBackup>();
        public List<StealthRealismPatch.ReturnBackup> Returns = new List<StealthRealismPatch.ReturnBackup>();
        public bool Retired;

        private void OnDestroy()
        {
            foreach (var backup in Returns)
                StealthRealismPatch.Unregister(backup.InstanceId);
        }
    }

    /// <summary>
    /// Helper attached to a newly spawned F-22A that:
    /// 1. Enables AN/APG-77 LPI radar by default after RaptorLPI.Awake() and OnLoadVehicleData()
    ///    complete (skipped on quickload so saved mid-mission state is preserved).
    /// 2. Installs a native T2 ("LPI+" / "LPI-") bezel toggle button on the dedicated RADAR
    ///    MFD page (MFDRadarDisplay), synced live with RaptorLPI whether toggled from RADAR or TSD.
    /// </summary>
    internal class F22LpiDefaultHelper : MonoBehaviour
    {
        private bool applied;
        private MonoBehaviour raptorLpi;
        private PropertyInfo lpiEnabledProp;
        private MethodInfo toggleLpiMethod;
        private readonly List<F22PageButton> radarButtons = new List<F22PageButton>();
        private bool shutdown;
        private bool changedDefault;
        private bool lastLpiState;
        private float nextSyncTime;

        internal static void Cleanup()
        {
            foreach (var helper in Resources.FindObjectsOfTypeAll<F22LpiDefaultHelper>())
            {
                if (helper == null) continue;
                helper.Shutdown();
                Destroy(helper);
            }
        }

        private void Shutdown()
        {
            if (shutdown) return;
            shutdown = true;
            enabled = false;
            StopAllCoroutines();
            foreach (var binding in radarButtons)
            {
                binding.Button.OnPress.RemoveListener(OnRadarLpiButtonPressed);
                binding.Restore();
            }
            radarButtons.Clear();
            if (changedDefault && ReadLpiEnabled())
            {
                try
                {
                    toggleLpiMethod.Invoke(raptorLpi, null);
                }
                catch (TargetInvocationException ex)
                {
                    Main.LogWarn("Could not restore LPI default: " + ex.InnerException);
                }
            }
            raptorLpi = null;
            toggleLpiMethod = null;
            lpiEnabledProp = null;
        }

        private void OnDestroy()
        {
            Shutdown();
        }

        private void Start()
        {
            if (!shutdown && !applied)
            {
                StartCoroutine(InitializeLpiAndRadarButton());
            }
        }

        private IEnumerator InitializeLpiAndRadarButton()
        {
            // Wait one frame so Awake(), SetupForFlight, and PersistentVehicleData.OnLoadVehicleData() complete
            yield return null;

            if (shutdown || applied)
                yield break;
            applied = true;

            Transform localTf = transform.Find("Local");
            if (localTf == null || !localTf.gameObject.activeInHierarchy)
            {
                // Remote multiplayer aircraft or configurator preview
                yield break;
            }

            try
            {
                MonoBehaviour[] components = GetComponentsInChildren<MonoBehaviour>(true);
                for (int i = 0; i < components.Length; i++)
                {
                    MonoBehaviour mb = components[i];
                    if (mb == null) continue;

                    Type t = mb.GetType();
                    if (!string.Equals(t.Name, "RaptorLPI", StringComparison.Ordinal))
                        continue;

                    PropertyInfo prop = t.GetProperty("lpiEnabled", BindingFlags.Public | BindingFlags.Instance);
                    MethodInfo toggle = t.GetMethod("ToggleLPI", BindingFlags.Public | BindingFlags.Instance);
                    if (prop == null || toggle == null)
                        continue;

                    raptorLpi = mb;
                    lpiEnabledProp = prop;
                    toggleLpiMethod = toggle;
                    break;
                }

                if (raptorLpi == null)
                    yield break;

                bool currentlyEnabled = ReadLpiEnabled();
                if (!QuicksaveManager.isQuickload && !currentlyEnabled)
                {
                    toggleLpiMethod.Invoke(raptorLpi, null);
                    currentlyEnabled = ReadLpiEnabled();
                    changedDefault = currentlyEnabled;
                    Main.Log("Enabled AN/APG-77 LPI radar by default on F-22A spawn.");
                }

                lastLpiState = currentlyEnabled;
                InstallRadarPageLpiButton(localTf, currentlyEnabled);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Could not initialize RaptorLPI / RADAR MFD LPI button on F-22A: " + ex.Message);
                Shutdown();
                Destroy(this);
            }
        }

        private bool ReadLpiEnabled()
        {
            if (raptorLpi == null || lpiEnabledProp == null)
                return false;
            try
            {
                return (bool)lpiEnabledProp.GetValue(raptorLpi, null);
            }
            catch
            {
                return false;
            }
        }

        private void InstallRadarPageLpiButton(Transform localTf, bool initialLpiOn)
        {
            MFDPage[] pages = localTf.GetComponentsInChildren<MFDPage>(true);
            int installed = 0;
            for (int i = 0; i < pages.Length; i++)
            {
                MFDPage page = pages[i];
                if (page == null || !string.Equals(page.pageName, "radar", StringComparison.OrdinalIgnoreCase))
                    continue;

                MFDPage.MFDButtonInfo btn = new MFDPage.MFDButtonInfo();
                btn.button = MFD.MFDButtons.T2;
                btn.label = initialLpiOn ? "LPI+" : "LPI-";
                btn.toolTip = "Toggle AN/APG-77 LPI Radar";
                btn.OnPress = new UnityEvent();
                btn.OnHold = new UnityEvent();
                btn.OnRelease = new UnityEvent();
                btn.OnPress.AddListener(OnRadarLpiButtonPressed);

                var binding = new F22PageButton(page, btn);
                radarButtons.Add(binding);
                binding.Refresh();
                installed++;
            }

            if (installed > 0)
            {
                Main.Log("Installed synced T2 LPI toggle button on F-22A RADAR MFD page.");
            }
        }

        internal string LpiLabel => raptorLpi == null ? "---" : lastLpiState ? "LPI+" : "LPI-";

        internal void OnRadarLpiButtonPressed()
        {
            if (raptorLpi == null || toggleLpiMethod == null)
                return;

            try
            {
                toggleLpiMethod.Invoke(raptorLpi, null);
                bool nowOn = ReadLpiEnabled();
                changedDefault = false;
                lastLpiState = nowOn;
                RefreshRadarButtonLabels(nowOn);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error toggling RaptorLPI from RADAR MFD page: " + ex.Message);
            }
        }

        private void RefreshRadarButtonLabels(bool lpiOn)
        {
            string lbl = lpiOn ? "LPI+" : "LPI-";
            foreach (var binding in radarButtons)
            {
                binding.Button.label = lbl;
                binding.Refresh();
            }
        }

        private void Update()
        {
            if (raptorLpi == null || radarButtons.Count == 0)
                return;

            if (Time.time < nextSyncTime)
                return;
            nextSyncTime = Time.time + 0.25f;

            bool currentLpi = ReadLpiEnabled();
            if (currentLpi != lastLpiState)
            {
                changedDefault = false;
                lastLpiState = currentLpi;
                RefreshRadarButtonLabels(currentLpi);
            }
        }
    }

    [HarmonyPatch(typeof(RadarCrossSection), "Awake")]
    internal static class RadarCrossSection_Awake_Patch
    {
        private static void Postfix(RadarCrossSection __instance)
        {
            try
            {
                StealthRealismPatch.ConfigureRcsComponent(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error configuring F-22A RadarCrossSection in Awake: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(RadarCrossSection), "GetCrossSection")]
    internal static class RadarCrossSection_GetCrossSection_Patch
    {
        private static bool Prefix(RadarCrossSection __instance, Vector3 inDirection, ref float __result)
        {
            if (!StealthRealismPatch.IsRegisteredF22Rcs(__instance))
                return true;

            if (__instance.overrideSphericalRCS > 0f)
            {
                __result = __instance.overrideSphericalRCS;
                return false;
            }

            Transform refTf = __instance.referenceTf != null ? __instance.referenceTf : __instance.transform;
            Vector3 localDirToRadar = -refTf.InverseTransformDirection(inDirection).normalized;

            float rcs = StealthRealismPatch.EvalF22AirframeRcs(localDirToRadar);
            if (__instance.weaponManager != null)
            {
                rcs += __instance.weaponManager.GetAdditionalRadarCrossSection();
            }

            __result = rcs;
            return false;
        }
    }

    [HarmonyPatch(typeof(HPEquipMissileLauncher), "_GetRadarCrossSection")]
    internal static class HPEquipMissileLauncher_GetRadarCrossSection_Patch
    {
        private static void Postfix(HPEquipMissileLauncher __instance, ref float __result)
        {
            try
            {
                float adjusted;
                if (StealthRealismPatch.TryComputeF22LauncherRcs(__instance, out adjusted))
                {
                    __result = adjusted;
                }
            }
            catch (Exception ex)
            {
                Main.LogError("Error computing realistic F-22A launcher RCS: " + ex);
            }
        }
    }
}
