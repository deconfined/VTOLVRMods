using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using VTOLVR.Multiplayer;

namespace CustomAircraftAdapter
{
    /// <summary>
    /// Universal runtime carrier catapult (and A-10D tailhook switch) compatibility fix for
    /// F-22A, F-16, and A-10D. Runs on spawned runtime aircraft instances (never mutating
    /// persistent AssetBundle prefabs) and uses zero assets from any original mod.
    ///
    /// Repairs/installs:
    /// 1. Nose-gear deck-level CatapultHook force point aligned with aircraft forward (+Z),
    ///    fixing F-22A's fuselage-origin DummyCatapultHook, F-16's elevated-tail FakeCatapultHook,
    ///    and A-10D's missing CatapultHook.
    /// 2. Full engine array, GearAnimator, Rigidbody, UnityEvent, and CarrierGearSync wiring.
    /// 3. Native-styled VR cockpit "Launch Bar" switch wired to CatapultHook.SetState and
    ///    VehicleMaster.launchBarSwitch on all three aircraft (plus A-10D's disabled Arrestor Hook switch).
    /// </summary>
    internal static class CarrierCatapultFix
    {
        private const string ForcePointName = "CustomCatapultForcePoint";
        private const string LaunchBarSwitchName = "LaunchBarSwitch";

        private enum SupportedJet
        {
            None,
            F22A,
            F16,
            A10D
        }

        private static SupportedJet IdentifyJet(VehicleMaster vm)
        {
            if (vm == null) return SupportedJet.None;

            string pvName = (vm.playerVehicle != null && !string.IsNullOrEmpty(vm.playerVehicle.vehicleName))
                ? vm.playerVehicle.vehicleName
                : "";
            string goName = vm.gameObject != null ? vm.gameObject.name : "";

            if (string.Equals(pvName, "F-22A", StringComparison.OrdinalIgnoreCase) ||
                goName.StartsWith("F-22A", StringComparison.OrdinalIgnoreCase))
            {
                return SupportedJet.F22A;
            }

            if (string.Equals(pvName, "F-16", StringComparison.OrdinalIgnoreCase) ||
                goName.StartsWith("F-16", StringComparison.OrdinalIgnoreCase))
            {
                return SupportedJet.F16;
            }

            if (string.Equals(pvName, "A-10D", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pvName, "A-10", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(goName, "A-10", StringComparison.OrdinalIgnoreCase) ||
                goName.StartsWith("A-10(", StringComparison.OrdinalIgnoreCase) ||
                goName.StartsWith("A-10D", StringComparison.OrdinalIgnoreCase))
            {
                return SupportedJet.A10D;
            }

            return SupportedJet.None;
        }

        public static void ApplyToSpawnedVehicle(VehicleMaster vm)
        {
            if (vm == null || vm.gameObject == null)
                return;

            SupportedJet jet = IdentifyJet(vm);
            if (jet == SupportedJet.None)
                return;

            Transform root = vm.transform;
            if (root.Find(ForcePointName) != null)
                return; // Already configured on this instance

            // 1. Create a clean, nose-gear deck-level catapult force point aligned with aircraft +Z
            Transform forcePoint = CreateNoseGearForcePoint(root, jet);

            // 2. Repair existing CatapultHook (F-22A / F-16) or create one (A-10D)
            CatapultHook catHook = EnsureAndConfigureCatapultHook(root, forcePoint, jet);
            if (catHook == null)
                return;

            // 3. Wire cockpit Launch Bar VR switch (and A-10D Arrestor Hook switch)
            VRLever launchBarLever = SetupCockpitSwitches(root, catHook, jet);
            if (launchBarLever != null)
            {
                vm.launchBarSwitch = launchBarLever;
            }

            Vector3 lp = forcePoint.localPosition;
            Main.Log("Carrier catapult configured for " + jet +
                     " (forcePt=" + lp.x.ToString("F2") + "," + lp.y.ToString("F2") + "," + lp.z.ToString("F2") +
                     ", engines=" + (catHook.engines != null ? catHook.engines.Length : 0) +
                     ", switch=" + (launchBarLever != null ? "OK" : "MISSING") + ").");
        }

        private static Transform CreateNoseGearForcePoint(Transform root, SupportedJet jet)
        {
            var fpGo = new GameObject(ForcePointName);
            Transform fp = fpGo.transform;
            fp.SetParent(root, false);
            fp.localRotation = Quaternion.identity;
            fp.localScale = Vector3.one;

            // Dynamically locate the nose gear RaySpringDamper (front-most wheel in root +Z)
            // and place the launch bar force point at centerline deck contact level, 0.65m ahead
            // of the nose tire (matching vanilla F/A-26B's hookForcePoint geometry).
            RaySpringDamper[] dampers = root.GetComponentsInChildren<RaySpringDamper>(true);
            RaySpringDamper frontWheel = null;
            float bestZ = float.NegativeInfinity;

            for (int i = 0; i < dampers.Length; i++)
            {
                RaySpringDamper rsd = dampers[i];
                if (rsd == null) continue;
                Vector3 localPos = root.InverseTransformPoint(rsd.transform.position);
                if (localPos.z > bestZ)
                {
                    bestZ = localPos.z;
                    frontWheel = rsd;
                }
            }

            if (frontWheel != null)
            {
                Vector3 contactWorld = frontWheel.transform.position - frontWheel.transform.up * frontWheel.suspensionDistance;
                Vector3 contactLocal = root.InverseTransformPoint(contactWorld);
                fp.localPosition = new Vector3(0f, contactLocal.y + 0.02f, contactLocal.z + 0.65f);
            }
            else
            {
                // Fallback to measured wheel-deck coordinates if dampers weren't found
                switch (jet)
                {
                    case SupportedJet.F22A:
                        fp.localPosition = new Vector3(0f, -1.52f, 4.31f);
                        break;
                    case SupportedJet.F16:
                        fp.localPosition = new Vector3(0f, -1.43f, 5.00f);
                        break;
                    case SupportedJet.A10D:
                        fp.localPosition = new Vector3(0f, -2.06f, 5.97f);
                        break;
                }
            }

            return fp;
        }

        private static CatapultHook EnsureAndConfigureCatapultHook(Transform root, Transform forcePoint, SupportedJet jet)
        {
            CatapultHook catHook = root.GetComponentInChildren<CatapultHook>(true);
            if (catHook == null)
            {
                var hookGo = new GameObject("CustomCatapultHook");
                hookGo.transform.SetParent(root, false);
                hookGo.transform.localPosition = Vector3.zero;
                hookGo.transform.localRotation = Quaternion.identity;
                catHook = hookGo.AddComponent<CatapultHook>();
            }

            catHook.gameObject.SetActive(true);
            catHook.enabled = true;

            // Point physics & proximity detection at our clean nose-gear deck force point,
            // and clear broken/dummy visual turrets so nothing shifts or rotates the hook point.
            catHook.hookForcePointTransform = forcePoint;
            catHook.hookTurret = null;
            catHook.hookExtensionTransform = null;
            catHook.preHookAimTarget = null;
            catHook.startDeployed = false;

            Rigidbody rb = root.GetComponent<Rigidbody>();
            if (rb != null)
                catHook.rb = rb;

            GearAnimator gear = root.GetComponentInChildren<GearAnimator>(true);
            if (gear != null)
                catHook.gearAnimator = gear;

            // Collect all main ModuleEngine components so CarrierCatapult.ReadyRoutine's
            // throttle > 66% launch check works cleanly without NREs.
            ModuleEngine[] allEngines = root.GetComponentsInChildren<ModuleEngine>(true);
            if (allEngines != null && allEngines.Length > 0)
            {
                var validEngines = new List<ModuleEngine>(allEngines.Length);
                for (int i = 0; i < allEngines.Length; i++)
                {
                    if (allEngines[i] != null)
                        validEngines.Add(allEngines[i]);
                }
                if (validEngines.Count > 0)
                    catHook.engines = validEngines.ToArray();
            }

            if (catHook.OnHooked == null)
                catHook.OnHooked = new UnityEvent();

            // Keep MP CarrierGearSync wired to this CatapultHook
            CarrierGearSync[] syncs = root.GetComponentsInChildren<CarrierGearSync>(true);
            for (int i = 0; i < syncs.Length; i++)
            {
                if (syncs[i] != null && syncs[i].catHook == null)
                    syncs[i].catHook = catHook;
            }

            return catHook;
        }

        private static VRLever SetupCockpitSwitches(Transform root, CatapultHook catHook, SupportedJet jet)
        {
            switch (jet)
            {
                case SupportedJet.F22A:
                    return CloneHookSwitchAsLaunchBar(
                        root,
                        "Local/DashCanvas/LeftTopPanel/JettPanel",
                        "HookSwitch",
                        new Vector3(0.0002f, 0.0028f, -0.0003f),
                        "CAT BAR",
                        catHook);

                case SupportedJet.F16:
                    return CloneHookSwitchAsLaunchBar(
                        root,
                        "Local/DashCanvas/LeftFwdDash",
                        "HookSwitch (1)",
                        new Vector3(231.2f, 219.0f, 200.2f),
                        "b\na\nr",
                        catHook);

                case SupportedJet.A10D:
                    return EnableA10CarrierSwitches(root, catHook);

                default:
                    return null;
            }
        }

        private static VRLever CloneHookSwitchAsLaunchBar(
            Transform root,
            string panelPath,
            string sourceSwitchName,
            Vector3 localPos,
            string labelText,
            CatapultHook catHook)
        {
            Transform panel = root.Find(panelPath);
            if (panel == null)
            {
                Main.LogWarn("Cockpit panel not found: " + panelPath);
                return null;
            }

            Transform existing = panel.Find(LaunchBarSwitchName);
            if (existing != null)
                return existing.GetComponentInChildren<VRLever>(true);

            Transform srcSwitch = panel.Find(sourceSwitchName);
            if (srcSwitch == null)
            {
                Main.LogWarn("Source switch '" + sourceSwitchName + "' not found under " + panelPath);
                return null;
            }

            GameObject clone = UnityEngine.Object.Instantiate(srcSwitch.gameObject, panel);
            clone.name = LaunchBarSwitchName;
            clone.transform.localPosition = localPos;
            clone.transform.localRotation = srcSwitch.localRotation;
            clone.transform.localScale = srcSwitch.localScale;
            clone.SetActive(true);

            // Remove localization keys so VTLocalization doesn't revert "Launch Bar" back to "Arrestor Hook"
            StripLocalizationComponents(clone);

            // Update VR tooltip name
            VRInteractable[] interactables = clone.GetComponentsInChildren<VRInteractable>(true);
            for (int i = 0; i < interactables.Length; i++)
            {
                if (interactables[i] != null)
                    interactables[i].interactableName = "Launch Bar";
            }

            // Update switch label text
            Transform labelTf = clone.transform.Find("hookLabel");
            if (labelTf != null)
            {
                VTText vt = labelTf.GetComponent<VTText>();
                if (vt != null)
                {
                    vt.text = labelText;
                    if (clone.activeInHierarchy)
                        vt.ApplyText();
                }
            }

            VRLever lever = clone.GetComponentInChildren<VRLever>(true);
            if (lever == null)
                return null;

            WireLeverToCatapultHook(lever, catHook);
            return lever;
        }

        private static VRLever EnableA10CarrierSwitches(Transform root, CatapultHook catHook)
        {
            // Also enable A-10D's disabled Arrestor Hook switch right beside Launch Bar
            // (its VRLever is already wired to A-10/aFighter2/HookTurret.SetHook + click audio,
            // and the 3D animated Tailhook is already active on the aircraft!).
            Transform hookSwitchTf = root.Find("Local/DashCanvas/LeftFwdDash/HookSwitch");
            if (hookSwitchTf != null)
            {
                hookSwitchTf.gameObject.SetActive(true);
            }

            Transform catSwitchTf = root.Find("Local/DashCanvas/LeftFwdDash/CatapultHookSwitch");
            if (catSwitchTf == null)
            {
                Main.LogWarn("A-10D CatapultHookSwitch not found under Local/DashCanvas/LeftFwdDash.");
                return null;
            }

            catSwitchTf.gameObject.SetActive(true);

            VRInteractable[] interactables = catSwitchTf.GetComponentsInChildren<VRInteractable>(true);
            for (int i = 0; i < interactables.Length; i++)
            {
                if (interactables[i] != null && string.IsNullOrEmpty(interactables[i].interactableName))
                    interactables[i].interactableName = "Launch Bar";
            }

            VRLever lever = catSwitchTf.GetComponentInChildren<VRLever>(true);
            if (lever == null)
                return null;

            WireLeverToCatapultHook(lever, catHook);
            return lever;
        }

        private static void WireLeverToCatapultHook(VRLever lever, CatapultHook catHook)
        {
            lever.states = 2;
            lever.initialState = 0;
            lever.fireEventOnStart = false;
            lever.quicksavePersistent = false;
            lever.connectedLevers = null;

            if (lever.OnSetState == null)
            {
                lever.OnSetState = new IntEvent();
            }
            else
            {
                // Keep the switch's native AudioSource.PlayOneShot click listener enabled,
                // while turning off cloned Tailhook.SetHook or broken null SetState persistent calls.
                int count = lever.OnSetState.GetPersistentEventCount();
                for (int i = 0; i < count; i++)
                {
                    string method = lever.OnSetState.GetPersistentMethodName(i);
                    UnityEngine.Object target = lever.OnSetState.GetPersistentTarget(i);
                    bool keepAudio = target is AudioSource &&
                                     string.Equals(method, "PlayOneShot", StringComparison.Ordinal);
                    if (!keepAudio)
                    {
                        lever.OnSetState.SetPersistentListenerState(i, UnityEventCallState.Off);
                    }
                }
            }

            lever.OnSetState.AddListener(catHook.SetState);
        }

        private static void StripLocalizationComponents(GameObject root)
        {
            VTLocalizationComponentKey[] compKeys = root.GetComponentsInChildren<VTLocalizationComponentKey>(true);
            for (int i = 0; i < compKeys.Length; i++)
            {
                if (compKeys[i] != null)
                    UnityEngine.Object.DestroyImmediate(compKeys[i]);
            }

            VTLocalizationStaticText[] staticTexts = root.GetComponentsInChildren<VTLocalizationStaticText>(true);
            for (int i = 0; i < staticTexts.Length; i++)
            {
                if (staticTexts[i] != null)
                    UnityEngine.Object.DestroyImmediate(staticTexts[i]);
            }
        }
    }

    [HarmonyPatch(typeof(VehicleMaster), "Awake")]
    internal static class VehicleMaster_Awake_CatapultPatch
    {
        private static void Postfix(VehicleMaster __instance)
        {
            try
            {
                CarrierCatapultFix.ApplyToSpawnedVehicle(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error in CarrierCatapultFix.ApplyToSpawnedVehicle: " + ex);
            }
        }
    }
}
