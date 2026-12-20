using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace F16RealismMod
{
    /// <summary>
    /// Pure-managed terminal guidance helpers for Block 70/72 dual-mode weapons:
    /// - GBU-54 LJDAM: transitions seamlessly from GPS coordinates to an active laser spot
    ///   (ownship Sniper XR or buddy lase) within terminal seeker FOV and range.
    /// - AGM-88E AARGM: active millimeter-wave (MMW) radar terminal homing fallback when a
    ///   targeted SAM radar shuts down emission within terminal range.
    /// </summary>
    internal static class F16WeaponGuidanceLogic
    {
        internal const float LjdamMaxSeekerRangeMeters = 12000f;
        internal const float LjdamMaxSeekerHalfConeDeg = 42f;
        internal const float AargmMmwMaxRangeMeters = 14000f;
        internal const float AargmMmwHalfConeDeg = 38f;

        internal static bool IsLaserSpotInLjdamEnvelope(
            Vector3 bombPos,
            Vector3 bombForward,
            Vector3 laserPos,
            float maxRangeMeters,
            float maxHalfConeDeg)
        {
            Vector3 toSpot = laserPos - bombPos;
            float distSqr = toSpot.sqrMagnitude;
            if (distSqr < 1f || distSqr > maxRangeMeters * maxRangeMeters)
                return false;

            float fwdMag = bombForward.magnitude;
            if (fwdMag < 1e-4f)
                return false;

            float cosAngle = Vector3.Dot(bombForward / fwdMag, toSpot / Mathf.Sqrt(distSqr));
            float minCos = Mathf.Cos(maxHalfConeDeg * Mathf.Deg2Rad);
            return cosAngle >= minCos;
        }

        internal static bool ShouldAargmUseMmwTerminal(
            float distMeters,
            float offBoresightDeg,
            float timeSinceAntiRadUpdateSec,
            bool hasLineOfSight)
        {
            if (!hasLineOfSight) return false;
            if (distMeters < 20f || distMeters > AargmMmwMaxRangeMeters) return false;
            if (offBoresightDeg > AargmMmwHalfConeDeg) return false;
            // Engage MMW terminal handover when radar emissions cease for >= 1.2 s or inside 4 km endgame.
            return timeSinceAntiRadUpdateSec >= 1.2f || distMeters <= 4000f;
        }

        internal static Vector3 ComputeLeadInterceptPoint(
            Vector3 weaponPos,
            Vector3 weaponVel,
            Vector3 targetPos,
            Vector3 targetVel)
        {
            float dist = (targetPos - weaponPos).magnitude;
            float closing = Mathf.Max(weaponVel.magnitude, 120f);
            float tti = Mathf.Clamp(dist / closing, 0f, 8f);
            return targetPos + targetVel * (tti * 0.65f);
        }
    }

    internal static class F16WeaponGuidancePatch
    {
        private static readonly HashSet<MissileLauncher> SubscribedLjdam = new HashSet<MissileLauncher>();
        private static readonly HashSet<MissileLauncher> SubscribedAargm = new HashSet<MissileLauncher>();

        private static readonly HashSet<string> LjdamNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "f16_ext_gbu54x1",
            "f16_ext_gbu54x2"
        };

        private static readonly HashSet<string> AargmNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "f16_ext_aargm"
        };

        public static void Cleanup()
        {
            foreach (var ml in SubscribedLjdam)
                if (ml != null) ml.OnLoadMissile -= AttachLjdam;
            SubscribedLjdam.Clear();

            foreach (var ml in SubscribedAargm)
                if (ml != null) ml.OnLoadMissile -= AttachAargm;
            SubscribedAargm.Clear();

            foreach (var c in Resources.FindObjectsOfTypeAll<Gbu54LjdamSeeker>())
                if (c != null) UnityEngine.Object.Destroy(c);
            foreach (var c in Resources.FindObjectsOfTypeAll<Agm88EAargmSeeker>())
                if (c != null) UnityEngine.Object.Destroy(c);
        }

        internal static void OnEquipLauncher(HPEquipMissileLauncher hpml)
        {
            if (hpml == null || hpml.ml == null || hpml.gameObject == null)
                return;

            string baseName = F16VehicleUtil.StripClone(hpml.gameObject.name);
            MissileLauncher ml = hpml.ml;

            if (LjdamNames.Contains(baseName))
            {
                SubscribedLjdam.RemoveWhere(x => x == null);
                if (SubscribedLjdam.Add(ml))
                    ml.OnLoadMissile += AttachLjdam;
                if (ml.missiles != null)
                {
                    for (int i = 0; i < ml.missiles.Length; i++)
                        if (ml.missiles[i] != null) AttachLjdam(ml.missiles[i]);
                }
            }
            else if (AargmNames.Contains(baseName))
            {
                SubscribedAargm.RemoveWhere(x => x == null);
                if (SubscribedAargm.Add(ml))
                    ml.OnLoadMissile += AttachAargm;
                if (ml.missiles != null)
                {
                    for (int i = 0; i < ml.missiles.Length; i++)
                        if (ml.missiles[i] != null) AttachAargm(ml.missiles[i]);
                }
            }
        }

        private static void AttachLjdam(Missile m)
        {
            if (m == null) return;
            if (m.GetComponent<Gbu54LjdamSeeker>() == null)
                m.gameObject.AddComponent<Gbu54LjdamSeeker>();
        }

        private static void AttachAargm(Missile m)
        {
            if (m == null) return;
            // AGM-88E AARGM upgraded solid motor & digital INS backup
            m.insBackup = true;
            m.overrideINSDriftRate = 0.04f;
            m.maxTorque = Mathf.Max(m.maxTorque, 9.0f);
            m.steerMult = Mathf.Max(m.steerMult, 5.5f);
            if (m.GetComponent<Agm88EAargmSeeker>() == null)
                m.gameObject.AddComponent<Agm88EAargmSeeker>();
        }
    }

    /// <summary>
    /// Dual-mode GPS + Laser terminal guidance controller for GBU-54 LJDAM bombs.
    /// Keeps native GPS guidance intact until an active laser designation (ownship Sniper XR
    /// or allied buddy laser) is seen within the bomb's terminal seeker cone, then updates the
    /// live target point smoothly so LJDAM tracks moving vehicles.
    /// </summary>
    internal sealed class Gbu54LjdamSeeker : MonoBehaviour
    {
        private static readonly System.Reflection.FieldInfo LaserPointsField =
            AccessTools.Field(typeof(TargetManager), "laserPoints");

        private Missile missile;
        private float nextScanTime;
        private const float ScanIntervalSec = 0.08f;

        private void Awake()
        {
            missile = GetComponent<Missile>();
        }

        private void FixedUpdate()
        {
            if (missile == null || !missile.fired || !missile.isLocal)
                return;
            if (Time.time < nextScanTime)
                return;
            nextScanTime = Time.time + ScanIntervalSec;

            Vector3 bombPos = missile.transform.position;
            Vector3 bombFwd = missile.rb != null && missile.rb.velocity.sqrMagnitude > 25f
                ? missile.rb.velocity.normalized
                : missile.transform.forward;

            Vector3 bestSpot = Vector3.zero;
            Vector3 bestVel = Vector3.zero;
            float bestDistSqr = float.PositiveInfinity;
            bool found = false;

            // 1. Check ownship OpticalTargeter active laser designation first
            Actor launcher = missile.launchedByActor;
            if (launcher != null && launcher.weaponManager != null && launcher.weaponManager.opticalTargeter != null)
            {
                OpticalTargeter tgp = launcher.weaponManager.opticalTargeter;
                if (tgp.powered && tgp.locked && !tgp.lockedSky && !tgp.laserOccluded)
                {
                    Vector3 spot = tgp.visibleLaser ? tgp.visibleLaserPoint.point : tgp.lockTransform.position;
                    if (F16WeaponGuidanceLogic.IsLaserSpotInLjdamEnvelope(
                            bombPos, bombFwd, spot,
                            F16WeaponGuidanceLogic.LjdamMaxSeekerRangeMeters,
                            F16WeaponGuidanceLogic.LjdamMaxSeekerHalfConeDeg) &&
                        !Physics.Linecast(bombPos, spot, 1, QueryTriggerInteraction.Ignore))
                    {
                        bestSpot = spot;
                        bestVel = tgp.lockedActor != null ? tgp.lockedActor.velocity : tgp.targetVelocity;
                        bestDistSqr = (spot - bombPos).sqrMagnitude;
                        found = true;
                    }
                }
            }

            // 2. Also support allied buddy-lase points registered in TargetManager.laserPoints
            TargetManager tm = TargetManager.instance;
            var laserPoints = (tm != null && LaserPointsField != null)
                ? LaserPointsField.GetValue(tm) as List<TargetManager.LaserPoint>
                : null;
            if (laserPoints != null)
            {
                for (int i = 0; i < laserPoints.Count; i++)
                {
                    TargetManager.LaserPoint lp = laserPoints[i];
                    if (lp == null || !lp.active) continue;
                    Vector3 spot = lp.position.point;
                    float dSqr = (spot - bombPos).sqrMagnitude;
                    if (dSqr >= bestDistSqr) continue;
                    if (F16WeaponGuidanceLogic.IsLaserSpotInLjdamEnvelope(
                            bombPos, bombFwd, spot,
                            F16WeaponGuidanceLogic.LjdamMaxSeekerRangeMeters,
                            F16WeaponGuidanceLogic.LjdamMaxSeekerHalfConeDeg) &&
                        !Physics.Linecast(bombPos, spot, 1, QueryTriggerInteraction.Ignore))
                    {
                        bestSpot = spot;
                        bestVel = lp.velocity;
                        bestDistSqr = dSqr;
                        found = true;
                    }
                }
            }

            if (found)
            {
                Vector3 leadPos = F16WeaponGuidanceLogic.ComputeLeadInterceptPoint(
                    bombPos,
                    missile.rb != null ? missile.rb.velocity : bombFwd * 250f,
                    bestSpot,
                    bestVel);
                missile.SetGPSTarget(new GPSTarget(leadPos, "LJDAM", 1));
            }
        }
    }

    /// <summary>
    /// Active millimeter-wave (MMW) terminal seeker fallback for AGM-88E AARGM.
    /// When the targeted SAM radar shuts down emission to defeat passive ARM homing,
    /// AARGM's Ka-band MMW seeker acquires the vehicle within 14 km and guides to impact.
    /// </summary>
    internal sealed class Agm88EAargmSeeker : MonoBehaviour
    {
        private static readonly System.Reflection.FieldInfo AntiRadTargetField =
            AccessTools.Field(typeof(Missile), "antiRadTargetActor");
        private static readonly System.Reflection.FieldInfo LastAntiRadTimeField =
            AccessTools.Field(typeof(Missile), "lastAntiRadUpdateTime");

        private Missile missile;
        private Actor trackedActor;
        private float nextTickTime;
        private const float TickIntervalSec = 0.10f;

        private void Awake()
        {
            missile = GetComponent<Missile>();
        }

        private void FixedUpdate()
        {
            if (missile == null || !missile.fired || !missile.isLocal)
                return;
            if (Time.time < nextTickTime)
                return;
            nextTickTime = Time.time + TickIntervalSec;

            if (trackedActor == null && AntiRadTargetField != null)
            {
                trackedActor = AntiRadTargetField.GetValue(missile) as Actor;
            }
            if (trackedActor == null || !trackedActor.alive)
                return;

            Vector3 mPos = missile.transform.position;
            Vector3 tPos = trackedActor.position;
            Vector3 toTgt = tPos - mPos;
            float dist = toTgt.magnitude;
            if (dist < 15f || dist > F16WeaponGuidanceLogic.AargmMmwMaxRangeMeters)
                return;

            Vector3 fwd = missile.rb != null && missile.rb.velocity.sqrMagnitude > 25f
                ? missile.rb.velocity.normalized
                : missile.transform.forward;
            float offAngle = Vector3.Angle(fwd, toTgt / dist);
            float lastUpdate = LastAntiRadTimeField != null ? (float)LastAntiRadTimeField.GetValue(missile) : 0f;
            float age = Time.time - lastUpdate;

            bool hasLos = !Physics.Linecast(mPos, tPos + Vector3.up * 2f, 1, QueryTriggerInteraction.Ignore);
            if (F16WeaponGuidanceLogic.ShouldAargmUseMmwTerminal(dist, offAngle, age, hasLos))
            {
                missile.QS_SetTargetData(tPos, trackedActor.velocity);
            }
        }
    }

    [HarmonyPatch(typeof(HPEquipMissileLauncher), "OnEquip")]
    [HarmonyPriority(Priority.Last)]
    internal static class HPEquipMissileLauncher_OnEquip_F16Guidance_Patch
    {
        private static void Postfix(HPEquipMissileLauncher __instance)
        {
            try
            {
                F16WeaponGuidancePatch.OnEquipLauncher(__instance);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error attaching Block 70/72 weapon guidance: " + ex.Message);
            }
        }
    }
}
