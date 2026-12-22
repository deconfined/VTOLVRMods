using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace F16RealismMod
{
    /// <summary>
    /// Pure-managed infrared physics for the AN/ASG-34 Legion Pod (IRST21):
    /// - Computes passive IR detection range from target HeatEmitter radiance (or aerodynamic/engine fallback),
    ///   aspect angle (tail plume > beam > nose), supersonic kinetic skin heating, and altitude transmittance.
    /// - Strictly passive (zero RF emissions, invisible to enemy RWR, defeats radar-stealth RCS).
    /// </summary>
    internal static class F16IrstLogic
    {
        internal const float MaxAzimuthDeg = 65f;
        internal const float MaxElevationDeg = 45f;
        internal const float MinRangeMeters = 250f;
        internal const float AbsoluteMaxRangeMeters = 85000f;

        /// <summary>
        /// Evaluates aspect multiplier from cosine of the angle between target forward vector and
        /// the vector from target toward the IRST sensor (+1 = head-on nose, -1 = tailpipe rear).
        /// </summary>
        internal static float ComputeAspectFactor(float cosAspectFromTargetNose)
        {
            float c = Mathf.Clamp(cosAspectFromTargetNose, -1f, 1f);
            if (c >= 0f)
            {
                // Beam (0) = 0.90 -> Head-on nose (+1) = 0.55
                return Mathf.Lerp(0.90f, 0.55f, c);
            }
            // Beam (0) = 0.90 -> Direct tailpipe (-1) = 1.40
            return Mathf.Lerp(0.90f, 1.40f, -c);
        }

        /// <summary>
        /// Higher dry air transmits LWIR/MWIR much farther than humid sea-level air.
        /// </summary>
        internal static float ComputeAltitudeTransmittance(float avgAltitudeMeters)
        {
            float t = Mathf.Clamp01(avgAltitudeMeters / 10000f);
            return Mathf.Lerp(0.70f, 1.35f, t);
        }

        /// <summary>
        /// Computes maximum passive IRST21 detection range (meters) for an airborne target.
        /// </summary>
        internal static float ComputeMaxDetectionRangeMeters(
            float heatValue,
            float targetSpeedMs,
            float cosAspectFromTargetNose,
            float avgAltitudeMeters,
            bool isMissile)
        {
            float aspect = ComputeAspectFactor(cosAspectFromTargetNose);
            float atmo = ComputeAltitudeTransmittance(avgAltitudeMeters);

            // Supersonic skin friction (stagnation heating scales with Mach^2 above ~M 0.9)
            float mach = Mathf.Max(0f, targetSpeedMs / 310f);
            float kineticHeat = mach > 0.85f ? (mach - 0.85f) * (mach - 0.85f) * 320f : 0f;

            // Effective thermal signature combining engine/plume HeatEmitter + kinetic skin heating
            float baseHeat = Mathf.Max(heatValue, isMissile ? 450f : 180f);
            float effectiveHeat = baseHeat * aspect + kineticHeat;

            // Calibrated to IRST21 operational envelopes:
            // - Dry fighter nose-on @ low alt (~180..350 heat): ~24..32 km
            // - Dry fighter nose-on @ 30k ft: ~36..48 km
            // - Afterburning / tail-aspect fighter @ altitude (~1200+ heat): ~60..80 km
            // - Stealth cooled nose-on (~100 heat): ~18..26 km
            float rawRange = 1750f * Mathf.Sqrt(Mathf.Max(effectiveHeat, 25f)) * atmo;
            if (isMissile)
                rawRange = Mathf.Min(rawRange * 0.72f, 32000f);

            return Mathf.Clamp(rawRange, 4000f, AbsoluteMaxRangeMeters);
        }

        internal static bool IsWithinIrstGimbal(Vector3 localUnitDir)
        {
            if (localUnitDir.z <= 0.05f) return false;
            float az = Mathf.Abs(Mathf.Atan2(localUnitDir.x, localUnitDir.z) * Mathf.Rad2Deg);
            if (az > MaxAzimuthDeg) return false;
            float el = Mathf.Abs(Mathf.Asin(Mathf.Clamp(localUnitDir.y, -1f, 1f)) * Mathf.Rad2Deg);
            return el <= MaxElevationDeg;
        }
    }

    /// <summary>
    /// Attaches AN/ASG-34 Legion Pod (IRST21) passive infrared search &amp; track to spawned F-16C/D aircraft.
    /// </summary>
    internal static class F16IrstSystem
    {
        internal static void ApplyToSpawnedF16(PlayerVehicleSetup pvs)
        {
            if (pvs == null || pvs.gameObject == null || !F16VehicleUtil.IsF16GameObject(pvs.gameObject))
                return;

            var ctrl = pvs.gameObject.GetComponent<F16IrstController>();
            if (ctrl == null)
                ctrl = pvs.gameObject.AddComponent<F16IrstController>();
            ctrl.InitializeForVehicle(pvs.gameObject);
        }

        public static void Cleanup()
        {
            foreach (var c in Resources.FindObjectsOfTypeAll<F16IrstController>())
            {
                if (c != null)
                {
                    c.Shutdown();
                    UnityEngine.Object.Destroy(c);
                }
            }
        }
    }

    internal sealed class F16IrstController : MonoBehaviour
    {
        private const float ScanIntervalSec = 0.50f;

        private bool initStarted;
        private bool initialized;
        private bool shutdown;
        private bool irEnabled = true;

        private Actor myActor;
        private WeaponManager wm;
        private TacticalSituationController tsc;
        private MFDRadarUI radarUI;
        private float nextScanTime;
        private readonly Dictionary<int, float> passiveTrackExpiry = new Dictionary<int, float>();
        private readonly Dictionary<int, HeatEmitter[]> heatCache = new Dictionary<int, HeatEmitter[]>();

        internal bool PodEquipped => FindLegionPod() != null;
        internal bool IrstEnabled => irEnabled && PodEquipped;

        internal void ToggleIrst()
        {
            if (!PodEquipped) return;
            irEnabled = !irEnabled;
            if (irEnabled)
                nextScanTime = Time.time;
            else
                passiveTrackExpiry.Clear();
            Main.Log("AN/ASG-34 Legion Pod IRST21 " + (irEnabled ? "ACTIVE" : "STBY") + ".");
        }

        internal bool HasRecentPassiveTrack(int actorId)
        {
            float exp;
            return passiveTrackExpiry.TryGetValue(actorId, out exp) && Time.time <= exp;
        }

        /// <summary>
        /// True when own-ship APG-83 radar is currently holding an STT lock or an active, non-expired
        /// search/TWS detection on <paramref name="tgt"/>. Active AESA outranks passive angle-only IRST21.
        /// </summary>
        internal static bool HasActiveOwnRadarTrack(MFDRadarUI ui, Actor tgt)
        {
            if (ui == null || tgt == null) return false;
            if (ui.lockingRadar != null && ui.lockingRadar.IsLocked() &&
                ui.lockingRadar.currentLock != null && ui.lockingRadar.currentLock.actor == tgt)
                return true;

            Radar rdr = ui.playerRadar;
            if (rdr == null || !rdr.radarEnabled || rdr.detectedUnits == null)
                return false;

            Radar.DetectedUnit du;
            if (!rdr.detectedUnits.TryGetValue(tgt, out du))
                return false;

            float persist = rdr.detectionPersistanceTime > 0.5f ? rdr.detectionPersistanceTime : 6.0f;
            return (Time.time - du.timeDetected) <= persist + 0.5f;
        }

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

            myActor = f16Root.GetComponent<Actor>();
            wm = f16Root.GetComponent<WeaponManager>();
            tsc = localTf.GetComponentInChildren<TacticalSituationController>(true);
            radarUI = localTf.GetComponentInChildren<MFDRadarUI>(true);
            initialized = true;
            nextScanTime = Time.time + 0.8f;
        }

        private HPEquippable FindLegionPod()
        {
            if (wm == null) wm = GetComponent<WeaponManager>();
            if (wm == null) return null;
            int count = wm.equipCount;
            for (int i = 0; i < count; i++)
            {
                HPEquippable eq = wm.GetEquip(i);
                if (eq == null) continue;
                if (eq is F16LegionPodEquip ||
                    string.Equals(F16VehicleUtil.StripClone(eq.gameObject.name), F16LoadoutPatch.LegionPodEquipName, StringComparison.OrdinalIgnoreCase))
                {
                    return eq;
                }
            }
            return null;
        }

        private void Update()
        {
            if (!initialized || shutdown || myActor == null || !myActor.alive || tsc == null)
                return;
            if (Time.time < nextScanTime)
                return;
            nextScanTime = Time.time + ScanIntervalSec;

            HPEquippable pod = FindLegionPod();
            if (pod == null || !irEnabled)
                return;

            PerformPassiveScan(pod.transform.position);
        }

        private void PerformPassiveScan(Vector3 sensorPos)
        {
            TargetManager tm = TargetManager.instance;
            if (tm == null) return;

            List<Actor> candidates = myActor.team == Teams.Allied ? tm.enemyUnits : tm.alliedUnits;
            if (candidates == null || candidates.Count == 0) return;

            Transform refTf = myActor.transform;
            float myAlt = Mathf.Max(0f, sensorPos.y);
            float now = TacticalSituationController.currentTime;

            for (int i = 0; i < candidates.Count; i++)
            {
                Actor tgt = candidates[i];
                if (tgt == null || !tgt.alive || !tgt.gameObject.activeInHierarchy) continue;

                Actor.Roles role = tgt.role != Actor.Roles.None ? tgt.role : tgt.finalCombatRole;
                bool isAir = role == Actor.Roles.Air;
                bool isMissile = role == Actor.Roles.Missile;
                if (!isAir && !isMissile) continue;

                Vector3 tgtPos = tgt.position;
                Vector3 toTgt = tgtPos - sensorPos;
                float dist = toTgt.magnitude;
                if (dist < F16IrstLogic.MinRangeMeters || dist > F16IrstLogic.AbsoluteMaxRangeMeters)
                    continue;

                Vector3 dirToTgt = toTgt / dist;
                Vector3 localDir = refTf.InverseTransformDirection(dirToTgt);
                if (!F16IrstLogic.IsWithinIrstGimbal(localDir))
                    continue;

                float heatVal = SampleActorHeat(tgt);
                float cosAspect = Vector3.Dot(tgt.transform.forward, -dirToTgt);
                float avgAlt = 0.5f * (myAlt + Mathf.Max(0f, tgtPos.y));
                float maxRange = F16IrstLogic.ComputeMaxDetectionRangeMeters(
                    heatVal, tgt.velocity.magnitude, cosAspect, avgAlt, isMissile);

                if (dist > maxRange)
                    continue;

                // Terrain line-of-sight check
                if (Physics.Linecast(sensorPos, tgtPos, 1, QueryTriggerInteraction.Ignore))
                    continue;

                // Keep passive track timer warm for seamless EMCON/notch handoff, but do not overwrite
                // TacticalSituationController.bestSource with Optical(3) while own-ship APG-83 AESA(2)
                // is actively painting the target (AESA range+Doppler outranks angle-only IRST21).
                passiveTrackExpiry[tgt.actorID] = Time.time + 3.0f;
                if (HasActiveOwnRadarTrack(radarUI, tgt))
                    continue;

                // Register passive infrared track into TacticalSituationController (falseId=0 for real tracks!)
                tsc.RegisterActor(
                    tgt,
                    tgtPos,
                    tgt.velocity,
                    now,
                    TacticalSituationController.DataSources.Optical,
                    tgt.trueIdentity,
                    false,
                    0f,
                    0.08f,
                    0,
                    true);

            }
        }

        private float SampleActorHeat(Actor tgt)
        {
            HeatEmitter[] emitters;
            if (!heatCache.TryGetValue(tgt.actorID, out emitters) || emitters == null)
            {
                emitters = tgt.GetComponentsInChildren<HeatEmitter>(true);
                heatCache[tgt.actorID] = emitters;
            }

            float sum = 0f;
            if (emitters != null)
            {
                for (int i = 0; i < emitters.Length; i++)
                {
                    HeatEmitter he = emitters[i];
                    if (he != null && he.isActiveAndEnabled && !he.isCountermeasure)
                        sum += Mathf.Max(0f, he.heat);
                }
            }
            return sum;
        }

        internal void Shutdown()
        {
            if (shutdown) return;
            shutdown = true;
            initialized = false;
            enabled = false;
            StopAllCoroutines();
            passiveTrackExpiry.Clear();
            heatCache.Clear();
        }

        private void OnDestroy()
        {
            Shutdown();
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlight")]
    internal static class PlayerVehicleSetup_SetupForFlight_F16Irst_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { F16IrstSystem.ApplyToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing F-16 Legion Pod IRST21: " + ex); }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlightMP")]
    internal static class PlayerVehicleSetup_SetupForFlightMP_F16Irst_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { F16IrstSystem.ApplyToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing MP F-16 Legion Pod IRST21: " + ex); }
        }
    }
}
