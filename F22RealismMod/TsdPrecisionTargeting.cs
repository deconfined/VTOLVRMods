using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using TacticalDisplay;
using UnityEngine;
using UnityEngine.Events;

namespace F22RealismMod
{
    /// <summary>
    /// Realistic F-22A precision targeting via TSD (no TGP required):
    /// 1. AN/ALR-94 passive ESM precision upgrade (rwrPrecision 1.0 -> 0.05 deg) so passive RWR
    ///    triangulation converges to weapon-grade GPS precision on emitting radars.
    /// 2. AN/APG-77 AESA SAR (Synthetic Aperture Radar) ground/surface sweep toggled via the
    ///    TSD L3 ("SAR") button, feeding exact DataSources.Radar fixes straight to the TSD
    ///    (respecting radar power, LPI range, AESA cone, and terrain LOS) without cluttering the A2A radar.
    /// </summary>
    internal static class TsdPrecisionTargeting
    {
        public const float Alr94PrecisionDeg = 0.05f;

        public static bool IsF22GameObject(GameObject root)
        {
            if (root == null) return false;
            if (root.transform.Find("F-22_Exterior") != null) return true;
            return root.name != null && root.name.IndexOf("F-22A", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsF22Tsd(MFDPTacticalSituationDisplay tsd)
        {
            if (tsd == null || tsd.transform == null || tsd.transform.root == null)
                return false;
            return IsF22GameObject(tsd.transform.root.gameObject);
        }

        /// <summary>
        /// Ensures the TSD GPS-S (GPS Send) button label reliably appears on the F-22A for all
        /// ground and naval surface tracks (stationary or moving) whenever the track has a SAR,
        /// datalink, triangulated, or converged AN/ALR-94 passive ESM fix. Vanilla VTOL VR hides
        /// gpsSendButtonObj on RWR-only tracks (bestSource == RWR) and on vehicles/ships moving
        /// faster than 3.16 m/s, and never refreshes the label if the track upgrades while selected.
        /// </summary>
        public static void UpdateF22GpsSendButton(
            MFDPTacticalSituationDisplay tsd,
            TacticalSituationController.TSTargetInfo info)
        {
            if (tsd == null || tsd.gpsSendButtonObj == null || !IsF22Tsd(tsd))
                return;

            var actorInfo = info as TacticalSituationController.TSActorTargetInfo;
            if (actorInfo == null || actorInfo.actor == null)
                return;

            bool shouldShow = HasGpsFix(actorInfo);
            if (tsd.gpsSendButtonObj.activeSelf != shouldShow)
            {
                var button = tsd.gpsSendButtonObj;
                var state = button.GetComponent<F22GpsButtonState>();
                if (state == null)
                {
                    state = button.AddComponent<F22GpsButtonState>();
                    state.Previous = button.activeSelf;
                }
                button.SetActive(shouldShow);
            }
        }

        internal static bool HasGpsFix(TacticalSituationController.TSActorTargetInfo info)
        {
            Actor actor = info.actor;
            if (!actor || !actor.alive) return false;
            Actor.Roles role = actor.role != Actor.Roles.None ? actor.role : actor.finalCombatRole;
            return ScopeLogic.HasGpsFix(role, actor.velocity.sqrMagnitude, info.bestSource, info.confidence);
        }

        public static void ApplyToF22Instance(GameObject f22Root)
        {
            if (!IsF22GameObject(f22Root))
                return;

            RaptorApg77SarController sar = f22Root.GetComponent<RaptorApg77SarController>();
            if (sar == null)
                sar = f22Root.AddComponent<RaptorApg77SarController>();

            // 1. Upgrade AN/ALR-94 passive RWR geolocation precision
            ModuleRWR[] rwrs = f22Root.GetComponentsInChildren<ModuleRWR>(true);
            for (int i = 0; i < rwrs.Length; i++)
            {
                if (rwrs[i] != null && rwrs[i].rwrPrecision > Alr94PrecisionDeg)
                {
                    float oldPrec = rwrs[i].rwrPrecision;
                    sar.RememberPrecision(rwrs[i], oldPrec);
                    rwrs[i].rwrPrecision = Alr94PrecisionDeg;
                    Main.Log("AN/ALR-94 precision upgraded on " + rwrs[i].gameObject.name +
                             ": " + oldPrec.ToString("0.00") + " -> " + Alr94PrecisionDeg.ToString("0.00") + " deg.");
                }
            }

            // 2. Attach APG-77 SAR ground/surface controller
            sar.InitializeForVehicle(f22Root);
            TacticalScope.Attach(f22Root);
        }

        internal static void Cleanup()
        {
            TacticalScope.Cleanup();
            foreach (var controller in Resources.FindObjectsOfTypeAll<RaptorApg77SarController>())
            {
                if (controller == null) continue;
                controller.Shutdown();
                UnityEngine.Object.Destroy(controller);
            }
            foreach (var state in Resources.FindObjectsOfTypeAll<F22GpsButtonState>())
            {
                if (state == null) continue;
                state.gameObject.SetActive(state.Previous);
                UnityEngine.Object.Destroy(state);
            }
        }
    }

    internal sealed class F22GpsButtonState : MonoBehaviour
    {
        public bool Previous;
    }

    /// <summary>
    /// Simulates the F-22A AN/APG-77 AESA Synthetic Aperture Radar (SAR) / Sea-Search mode.
    /// Feeds ground & naval surface detections directly into TacticalSituationController as
    /// DataSources.Radar (100% confidence, exact 3D coordinates for TSD GPS-S) without cluttering
    /// the Air-to-Air MFDRadarUI.
    /// </summary>
    internal class RaptorApg77SarController : MonoBehaviour
    {
        private const float SweepIntervalSec = 1.0f;
        // Realistic AN/APG-77(V)1 AESA SAR / Sea-Search standoff ranges (real-world ~100-160+ km)
        private const float NormalGroundRangeMeters = 105000f; // ~56.7 nm
        private const float NormalShipRangeMeters = 150000f;   // ~81.0 nm
        private const float LpiGroundRangeMeters = 65000f;     // ~35.1 nm (stealthy LPI standoff)
        private const float LpiShipRangeMeters = 95000f;       // ~51.3 nm
        private const float LpiPowerThreshold = 20000f;        // Normal APG-77=140000, LPI=5000
        private const float MaxAzimuthDeg = 60f;
        private const float MaxDownPitchDeg = 65f;
        private const float MaxUpPitchDeg = 25f;

        private Actor myActor;
        private Radar radar;
        private TacticalSituationController tsc;
        private MFDPage tsdMfdPage;
        private F22PageButton sarButton;
        private UnityEvent pageActivated;
        private Dictionary<ModuleRWR, float> previousPrecision;
        private bool shutdown;

        internal void RememberPrecision(ModuleRWR module, float value)
        {
            if (previousPrecision == null) previousPrecision = new Dictionary<ModuleRWR, float>();
            if (!previousPrecision.ContainsKey(module)) previousPrecision.Add(module, value);
        }

        internal void Shutdown()
        {
            if (shutdown) return;
            shutdown = true;
            enabled = false;
            initialized = false;
            StopAllCoroutines();
            if (previousPrecision != null)
            {
                foreach (var pair in previousPrecision)
                    if (pair.Key != null && pair.Key.rwrPrecision == TsdPrecisionTargeting.Alr94PrecisionDeg)
                        pair.Key.rwrPrecision = pair.Value;
                previousPrecision = null;
            }
            if (sarButton != null)
            {
                pageActivated?.RemoveListener(RefreshSarButtonLabel);
                pageActivated = null;
                sarButton.Button.OnPress.RemoveListener(ToggleSar);
                sarButton.Restore();
                sarButton = null;
            }
            tsdMfdPage = null;
            myActor = null;
            radar = null;
            tsc = null;
        }

        private void OnDestroy()
        {
            Shutdown();
        }

        private bool initialized;
        private bool initStarted;
        private bool sarEnabled = true;
        private bool lastLabelRadarOn;
        private bool lastLabelSarEnabled;
        private float nextSweepTime;

        public void InitializeForVehicle(GameObject f22Root)
        {
            if (f22Root == null || initStarted) return;
            initStarted = true;
            StartCoroutine(InitializeAfterFrame(f22Root));
        }

        private IEnumerator InitializeAfterFrame(GameObject f22Root)
        {
            // Wait one frame so SetupForFlight / SetupForFlightMP activates Local vs Remote cleanly
            yield return null;

            if (shutdown || initialized || f22Root == null)
                yield break;

            Transform localTf = f22Root.transform.Find("Local");
            if (localTf == null || !localTf.gameObject.activeInHierarchy)
            {
                // Keep only the rollback data if this instance had its own override.
                if (previousPrecision == null) Destroy(this);
                else enabled = false;
                yield break;
            }

            myActor = f22Root.GetComponent<Actor>();
            tsc = localTf.GetComponentInChildren<TacticalSituationController>(true)
                  ?? f22Root.GetComponentInChildren<TacticalSituationController>(true);
            // Use the APG-77 feeding the pilot's TSC, never a seeker on a loaded rail.
            var ui = localTf.GetComponentInChildren<MFDRadarUI>(true);
            radar = ui && ui.playerRadar ? ui.playerRadar : tsc ? tsc.radar : null;

            // Locate the TSD MFDPage and wire the L3 "SAR" toggle button
            MFDPage[] pages = localTf.GetComponentsInChildren<MFDPage>(true);
            for (int i = 0; i < pages.Length; i++)
            {
                if (pages[i] != null && string.Equals(pages[i].pageName, "tsdPage", StringComparison.OrdinalIgnoreCase))
                {
                    tsdMfdPage = pages[i];
                    break;
                }
            }

            try
            {
                WireSarButton();
            }
            catch (Exception ex)
            {
                Main.LogError("Could not install TSD button: " + ex);
                Shutdown();
                Destroy(this);
                yield break;
            }
            initialized = true;
            nextSweepTime = Time.time + 1.0f;

            Main.Log("AN/APG-77 SAR controller initialized (radar=" + (radar != null) +
                     ", tsc=" + (tsc != null) + ", tsdPage=" + (tsdMfdPage != null) + ").");
        }

        private void WireSarButton()
        {
            if (tsdMfdPage == null || sarButton != null || F22PageButton.IsOccupied(tsdMfdPage, MFD.MFDButtons.L3))
                return;

            var sarButtonInfo = new MFDPage.MFDButtonInfo
            {
                button = MFD.MFDButtons.L3,
                label = GetSarLabel(),
                toolTip = "APG-77 SAR Ground Mapping",
                OnPress = new UnityEvent(),
                OnHold = new UnityEvent(),
                OnRelease = new UnityEvent()
            };
            sarButtonInfo.OnPress.AddListener(ToggleSar);

            sarButton = new F22PageButton(tsdMfdPage, sarButtonInfo);

            pageActivated = tsdMfdPage.OnActivatePage;
            pageActivated?.AddListener(RefreshSarButtonLabel);

            RefreshSarButtonLabel();
        }

        public void ToggleSar()
        {
            sarEnabled = !sarEnabled;
            RefreshSarButtonLabel();
            if (sarEnabled)
            {
                nextSweepTime = Time.time;
            }
        }

        internal string GetSarLabel()
        {
            if (!sarEnabled)
                return "SAR";

            bool rdrOn = radar != null && radar.radarEnabled && !radar.destroyed;
            return rdrOn ? "SAR*" : "SAR-";
        }

        private void RefreshSarButtonLabel()
        {
            if (sarButton == null || tsdMfdPage == null)
                return;

            bool rdrOn = radar != null && radar.radarEnabled && !radar.destroyed;
            lastLabelRadarOn = rdrOn;
            lastLabelSarEnabled = sarEnabled;
            sarButton.Button.label = GetSarLabel();
            sarButton.Refresh();
        }

        private void Update()
        {
            if (!initialized || myActor == null || !myActor.alive)
                return;

            bool rdrOn = radar != null && radar.radarEnabled && !radar.destroyed;
            if (sarButton != null && (rdrOn != lastLabelRadarOn || sarEnabled != lastLabelSarEnabled))
            {
                RefreshSarButtonLabel();
            }

            if (!sarEnabled || !rdrOn || tsc == null)
                return;

            if (Time.time < nextSweepTime)
                return;

            nextSweepTime = Time.time + SweepIntervalSec;
            PerformSarSweep();
        }

        private void PerformSarSweep()
        {
            TargetManager tm = TargetManager.instance;
            if (tm == null)
                return;

            List<Actor> candidates = (myActor.team == Teams.Allied) ? tm.enemyUnits : tm.alliedUnits;
            if (candidates == null || candidates.Count == 0)
                return;

            bool isLpi = radar.transmissionStrength < LpiPowerThreshold;
            float maxGroundRangeSqr = (isLpi ? LpiGroundRangeMeters : NormalGroundRangeMeters);
            maxGroundRangeSqr *= maxGroundRangeSqr;

            float maxShipRangeSqr = (isLpi ? LpiShipRangeMeters : NormalShipRangeMeters);
            maxShipRangeSqr *= maxShipRangeSqr;

            Transform refTf = myActor.transform;
            Vector3 radarOrigin = (radar.radarTransform != null) ? radar.radarTransform.position : refTf.position;
            float now = TacticalSituationController.currentTime;

            for (int i = 0; i < candidates.Count; i++)
            {
                Actor target = candidates[i];
                if (target == null || !target.alive || !target.gameObject.activeInHierarchy)
                    continue;

                Actor.Roles role = target.role != Actor.Roles.None ? target.role : target.finalCombatRole;
                bool isShip = (role == Actor.Roles.Ship);
                bool isGround = (role == Actor.Roles.Ground || role == Actor.Roles.GroundArmor);
                if (!isGround && !isShip)
                    continue;

                Vector3 targetPos = target.position;
                Vector3 toTarget = targetPos - radarOrigin;
                float distSqr = toTarget.sqrMagnitude;
                float limitSqr = isShip ? maxShipRangeSqr : maxGroundRangeSqr;
                if (distSqr > limitSqr || distSqr < 100f)
                    continue;

                // Fixed AESA forward field-of-regard check in aircraft frame
                Vector3 dir = toTarget / Mathf.Sqrt(distSqr);
                Vector3 localDir = refTf.InverseTransformDirection(dir);
                if (localDir.z <= 0.05f)
                    continue;

                float azDeg = Mathf.Abs(Mathf.Atan2(localDir.x, localDir.z) * Mathf.Rad2Deg);
                if (azDeg > MaxAzimuthDeg)
                    continue;

                float horiz = Mathf.Sqrt(localDir.x * localDir.x + localDir.z * localDir.z);
                float elDeg = Mathf.Atan2(localDir.y, horiz) * Mathf.Rad2Deg;
                if (elDeg < -MaxDownPitchDeg || elDeg > MaxUpPitchDeg)
                    continue;

                // Terrain line-of-sight occlusion check:
                // Start 3m clear of own radome, aim slightly above target base to avoid false
                // grazing-angle clips on concrete pads/revetments/ship hulls while still respecting hills.
                Vector3 losStart = radarOrigin + dir * 3f;
                Vector3 losEnd = targetPos + Vector3.up * (isShip ? 8f : 4f);
                float nearTargetTolSqr = isShip ? 2500f : 144f; // 50m for large ships, 12m for ground structures
                RaycastHit hit;
                if (Physics.Linecast(losStart, losEnd, out hit, 1))
                {
                    if ((hit.point - targetPos).sqrMagnitude > nearTargetTolSqr)
                    {
                        Actor hitActor = hit.collider != null ? hit.collider.GetComponentInParent<Actor>() : null;
                        if (hitActor != target && hitActor != myActor)
                            continue;
                    }
                }

                // Register weapon-grade SAR radar fix directly on the TSD (falseId=0 for real tracks!)
                tsc.RegisterActor(
                    target,
                    targetPos,
                    target.velocity,
                    now,
                    TacticalSituationController.DataSources.Radar,
                    target.trueIdentity,
                    target.hasRadar,
                    0f,
                    0f,
                    0,
                    true);
            }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlight")]
    internal static class PlayerVehicleSetup_SetupForFlight_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try
            {
                if (__instance != null)
                {
                    TsdPrecisionTargeting.ApplyToF22Instance(__instance.gameObject);
                    ExternalHardpointsPatch.ApplyToSpawnedF22(__instance.gameObject);
                    AutoGcasRegistry.AttachIfF22(__instance);
                    AirGroundRadarPatch.ApplyToSpawnedF22(__instance.gameObject);
                }
            }
            catch (Exception ex)
            {
                Main.LogError("Error applying F-22A runtime enhancements in SetupForFlight: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlightMP")]
    internal static class PlayerVehicleSetup_SetupForFlightMP_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try
            {
                if (__instance != null)
                {
                    TsdPrecisionTargeting.ApplyToF22Instance(__instance.gameObject);
                    ExternalHardpointsPatch.ApplyToSpawnedF22(__instance.gameObject);
                    AutoGcasRegistry.AttachIfF22(__instance);
                    AirGroundRadarPatch.ApplyToSpawnedF22(__instance.gameObject);
                }
            }
            catch (Exception ex)
            {
                Main.LogError("Error applying F-22A runtime enhancements in SetupForFlightMP: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(MFDPTacticalSituationDisplay), "UpdateSnapIconActions")]
    internal static class MFDPTacticalSituationDisplay_UpdateSnapIconActions_Patch
    {
        private static void Postfix(
            MFDPTacticalSituationDisplay __instance,
            TacticalSituationController.TSTargetInfo hoverTgt)
        {
            try
            {
                TsdPrecisionTargeting.UpdateF22GpsSendButton(__instance, hoverTgt);
            }
            catch (Exception ex)
            {
                Main.LogError("Error updating F-22A TSD GPS-S button in UpdateSnapIconActions: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(MFDPTacticalSituationDisplay), "UpdateTargetInfo")]
    internal static class MFDPTacticalSituationDisplay_UpdateTargetInfo_Patch
    {
        private static void Postfix(
            MFDPTacticalSituationDisplay __instance,
            TacticalSituationController.TSActorTargetInfo aInfo)
        {
            try
            {
                TsdPrecisionTargeting.UpdateF22GpsSendButton(__instance, aInfo);
            }
            catch (Exception ex)
            {
                Main.LogError("Error updating F-22A TSD GPS-S button in UpdateTargetInfo: " + ex);
            }
        }
    }
}
