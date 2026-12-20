using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace F16RealismMod
{
    internal enum Gbu53GuidanceMode
    {
        Mmw = 0,
        Gps = 1,
        Laser = 2,
        Dumb = 3
    }

    /// <summary>
    /// Pure-managed terminal guidance helpers for Block 70/72 multi-mode weapons:
    /// - GBU-53/B StormBreaker (SDB II): selectable MMW / GPS / LASER / DUMB tri-mode seeker
    ///   combining GPS/INS glide, active Ka-band MMW terminal lock onto moving/static surface
    ///   vehicles (plus Link-16 midcourse updates), and semi-active laser homing.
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
        internal const float StormBreakerMmwMaxRangeMeters = 14000f;
        internal const float StormBreakerMmwHalfConeDeg = 42f;
        internal const float StormBreakerMmwBasketRadiusMeters = 1500f;

        internal static Gbu53GuidanceMode NextStormBreakerMode(Gbu53GuidanceMode current)
        {
            switch (current)
            {
                case Gbu53GuidanceMode.Mmw: return Gbu53GuidanceMode.Gps;
                case Gbu53GuidanceMode.Gps: return Gbu53GuidanceMode.Laser;
                case Gbu53GuidanceMode.Laser: return Gbu53GuidanceMode.Dumb;
                default: return Gbu53GuidanceMode.Mmw;
            }
        }

        internal static string GetStormBreakerModeLabel(Gbu53GuidanceMode mode)
        {
            switch (mode)
            {
                case Gbu53GuidanceMode.Gps: return "GPS";
                case Gbu53GuidanceMode.Mmw: return "MMW";
                case Gbu53GuidanceMode.Laser: return "LASER";
                default: return "DUMB";
            }
        }

        internal static string GetStormBreakerSmsTag(Gbu53GuidanceMode mode)
        {
            switch (mode)
            {
                case Gbu53GuidanceMode.Gps: return "GPS";
                case Gbu53GuidanceMode.Mmw: return "MMW";
                case Gbu53GuidanceMode.Laser: return "LASR";
                default: return "DUMB";
            }
        }

        internal static bool IsStormBreakerSurfaceRole(Actor.Roles role)
        {
            return role == Actor.Roles.Ground || role == Actor.Roles.GroundArmor || role == Actor.Roles.Ship;
        }

        internal static bool IsStormBreakerMmwTargetInEnvelope(
            Vector3 bombPos,
            Vector3 bombForward,
            Vector3 targetPos,
            Vector3 basketPos,
            float maxSeekerRangeMeters,
            float maxHalfConeDeg,
            float maxBasketRadiusMeters,
            bool requireBasketProximity)
        {
            if (requireBasketProximity)
            {
                Vector3 basketDelta = targetPos - basketPos;
                basketDelta.y = 0f;
                if (basketDelta.sqrMagnitude > maxBasketRadiusMeters * maxBasketRadiusMeters)
                    return false;
            }
            return IsLaserSpotInLjdamEnvelope(bombPos, bombForward, targetPos, maxSeekerRangeMeters, maxHalfConeDeg);
        }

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

    internal sealed class Gbu53StormBreakerRackState : MonoBehaviour
    {
        public Gbu53GuidanceMode Mode = Gbu53GuidanceMode.Mmw;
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

        private static readonly HashSet<string> StormBreakerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "f16_ext_gbu53x4"
        };

        // Cached reflection fields for HPEquipLaserBombRack & HUDGPSBombTargeter (zero per-frame lookup)
        private static readonly FieldInfo LaserImpactPointField = AccessTools.Field(typeof(HPEquipLaserBombRack), "_impactPoint");
        private static readonly FieldInfo LaserDragAreaField = AccessTools.Field(typeof(HPEquipLaserBombRack), "dragArea");
        private static readonly FieldInfo LaserBombMassField = AccessTools.Field(typeof(HPEquipLaserBombRack), "bombMass");
        private static readonly FieldInfo LaserTimeToImpactField = AccessTools.Field(typeof(HPEquipLaserBombRack), "timeToImpact");
        private static readonly FieldInfo LaserLastTimeFiredField = AccessTools.Field(typeof(HPEquipLaserBombRack), "lastTimeFired");
        private static readonly PropertyInfo LaserWillLaunchLoalProp = AccessTools.Property(typeof(HPEquipLaserBombRack), "willLaunchLOAL");
        private static readonly MethodInfo LaserHideLoalMsgMethod = AccessTools.Method(typeof(HPEquipLaserBombRack), "HideLOALMsg");
        private static readonly MethodInfo LaserHideSeekerMsgMethod = AccessTools.Method(typeof(HPEquipLaserBombRack), "HideSeekerMsg");

        private static readonly FieldInfo HudGuidedRackField = AccessTools.Field(typeof(HUDGPSBombTargeter), "guidedBombRack");
        private static readonly FieldInfo HudWmField = AccessTools.Field(typeof(HUDGPSBombTargeter), "wm");
        private static readonly FieldInfo HudRefTfField = AccessTools.Field(typeof(HUDGPSBombTargeter), "referenceTransform");
        private static readonly FieldInfo HudRadiusField = AccessTools.Field(typeof(HUDGPSBombTargeter), "hudRadius");
        private static readonly FieldInfo HudGpsIconsField = AccessTools.Field(typeof(HUDGPSBombTargeter), "gpsIconTfs");
        private static readonly FieldInfo HudTargetTemplateField = AccessTools.Field(typeof(HUDGPSBombTargeter), "targetTemplate");
        private static readonly FieldInfo HudSelectedTfField = AccessTools.Field(typeof(HUDGPSBombTargeter), "selectedTargetTf");
        private static readonly FieldInfo HudBearingRotField = AccessTools.Field(typeof(HUDGPSBombTargeter), "bearingRotator");
        private static readonly FieldInfo HudOptScalerField = AccessTools.Field(typeof(HUDGPSBombTargeter), "optimumScaler");
        private static readonly FieldInfo HudOptMinAltField = AccessTools.Field(typeof(HUDGPSBombTargeter), "optScaleMinAlt");
        private static readonly FieldInfo HudOptMaxAltField = AccessTools.Field(typeof(HUDGPSBombTargeter), "optScaleMaxAlt");
        private static readonly FieldInfo HudOptMinField = AccessTools.Field(typeof(HUDGPSBombTargeter), "optScaleMin");
        private static readonly FieldInfo HudOptMaxField = AccessTools.Field(typeof(HUDGPSBombTargeter), "optScaleMax");
        private static readonly FieldInfo HudCrossRangeLblField = AccessTools.Field(typeof(HUDGPSBombTargeter), "crossRangeLabel");
        private static readonly FieldInfo HudMeasurementsField = AccessTools.Field(typeof(HUDGPSBombTargeter), "measurements");
        private static readonly FieldInfo HudDisabledIconsField = AccessTools.Field(typeof(HUDGPSBombTargeter), "hasDisabledIcons");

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
            foreach (var c in Resources.FindObjectsOfTypeAll<Gbu53StormBreakerSeeker>())
                if (c != null) UnityEngine.Object.Destroy(c);
            foreach (var c in Resources.FindObjectsOfTypeAll<Gbu53StormBreakerRackState>())
                if (c != null) UnityEngine.Object.Destroy(c);
        }

        internal static bool IsStormBreakerRack(HPEquippable eq)
        {
            if (eq == null || eq.gameObject == null) return false;
            return StormBreakerNames.Contains(F16VehicleUtil.StripClone(eq.gameObject.name));
        }

        internal static Gbu53StormBreakerRackState GetOrAddStormBreakerState(HPEquipLaserBombRack rack)
        {
            if (rack == null) return null;
            Gbu53StormBreakerRackState st = rack.GetComponent<Gbu53StormBreakerRackState>();
            if (st == null)
                st = rack.gameObject.AddComponent<Gbu53StormBreakerRackState>();
            return st;
        }

        internal static Gbu53GuidanceMode GetStormBreakerMode(HPEquipLaserBombRack rack)
        {
            if (rack == null) return Gbu53GuidanceMode.Laser;
            Gbu53StormBreakerRackState st = rack.GetComponent<Gbu53StormBreakerRackState>();
            return st != null ? st.Mode : Gbu53GuidanceMode.Mmw;
        }

        internal static void SyncStormBreakerModeOnRack(HPEquipLaserBombRack rack, Gbu53GuidanceMode mode)
        {
            if (rack == null) return;
            Gbu53StormBreakerRackState st = GetOrAddStormBreakerState(rack);
            st.Mode = mode;
            rack.targetMode = (mode == Gbu53GuidanceMode.Dumb)
                ? HPEquipLaserBombRack.TargetModes.DUMB
                : HPEquipLaserBombRack.TargetModes.LASER;
            if (rack.equipFunctions != null && rack.equipFunctions.Length > 0 && rack.equipFunctions[0] != null)
                rack.equipFunctions[0].optionReturnLabel = F16WeaponGuidanceLogic.GetStormBreakerModeLabel(mode);
        }

        internal static void OnStormBreakerEquip(HPEquipLaserBombRack rack)
        {
            if (!IsStormBreakerRack(rack)) return;
            Gbu53GuidanceMode mode = Gbu53GuidanceMode.Mmw;
            WeaponManager wm = rack.weaponManager;
            if (wm != null)
            {
                int count = wm.equipCount;
                for (int i = 0; i < count; i++)
                {
                    HPEquipLaserBombRack other = wm.GetEquip(i) as HPEquipLaserBombRack;
                    if (other != null && other != rack && IsStormBreakerRack(other))
                    {
                        Gbu53StormBreakerRackState otherSt = other.GetComponent<Gbu53StormBreakerRackState>();
                        if (otherSt != null)
                        {
                            mode = otherSt.Mode;
                            break;
                        }
                    }
                }
            }
            SyncStormBreakerModeOnRack(rack, mode);
        }

        internal static bool HandleStormBreakerToggle(HPEquipLaserBombRack rack, ref string result)
        {
            if (!IsStormBreakerRack(rack)) return true;

            Gbu53GuidanceMode next = F16WeaponGuidanceLogic.NextStormBreakerMode(GetStormBreakerMode(rack));
            SyncStormBreakerModeOnRack(rack, next);

            // Keep all paired GBU-53 racks on the aircraft synchronized
            WeaponManager wm = rack.weaponManager;
            if (wm != null)
            {
                int count = wm.equipCount;
                for (int i = 0; i < count; i++)
                {
                    HPEquipLaserBombRack other = wm.GetEquip(i) as HPEquipLaserBombRack;
                    if (other != null && other != rack && IsStormBreakerRack(other))
                        SyncStormBreakerModeOnRack(other, next);
                }
                if (rack.itemActivated)
                    wm.RefreshWeapon();
            }

            result = F16WeaponGuidanceLogic.GetStormBreakerModeLabel(next);
            return false;
        }

        internal static bool TryResolveStormBreakerTarget(
            HPEquipLaserBombRack rack,
            Gbu53GuidanceMode mode,
            out Vector3 targetPos,
            out Actor targetActor,
            out GPSTarget gpsTarget)
        {
            targetPos = Vector3.zero;
            targetActor = null;
            gpsTarget = null;
            if (rack == null || rack.weaponManager == null) return false;
            WeaponManager wm = rack.weaponManager;

            if (mode == Gbu53GuidanceMode.Gps)
            {
                if (wm.gpsSystem != null && wm.gpsSystem.hasTarget
                    && wm.gpsSystem.currentGroup != null && wm.gpsSystem.currentGroup.currentTarget != null)
                {
                    gpsTarget = wm.gpsSystem.currentGroup.currentTarget;
                    targetPos = gpsTarget.worldPosition;
                    return true;
                }
                return false;
            }

            if (mode == Gbu53GuidanceMode.Mmw)
            {
                // 1. TSD-designated surface/naval actor (live network/datalink target)
                if (wm.tsc != null)
                {
                    Actor sel = wm.tsc.GetCurrentSelectionActor();
                    if (sel != null && sel.alive && F16WeaponGuidanceLogic.IsStormBreakerSurfaceRole(sel.role))
                    {
                        targetActor = sel;
                        targetPos = sel.position;
                        return true;
                    }
                }

                // 2. Ownship Sniper XR TGP lock on surface/naval target or ground point
                OpticalTargeter tgp = wm.opticalTargeter;
                if (tgp != null && tgp.powered && tgp.locked && !tgp.lockedSky && tgp.lockTransform != null)
                {
                    Actor tgpActor = tgp.lockedActor;
                    if (tgpActor != null && tgpActor.alive && F16WeaponGuidanceLogic.IsStormBreakerSurfaceRole(tgpActor.role))
                        targetActor = tgpActor;
                    targetPos = tgpActor != null ? tgpActor.position : tgp.lockTransform.position;
                    return true;
                }

                // 3. Active GPS waypoint as the Ka-band MMW search basket center
                if (wm.gpsSystem != null && wm.gpsSystem.hasTarget
                    && wm.gpsSystem.currentGroup != null && wm.gpsSystem.currentGroup.currentTarget != null)
                {
                    gpsTarget = wm.gpsSystem.currentGroup.currentTarget;
                    targetPos = gpsTarget.worldPosition;
                    return true;
                }
            }

            return false;
        }

        internal static bool HandleStormBreakerHasTarget(HPEquipLaserBombRack rack, ref bool result)
        {
            if (!IsStormBreakerRack(rack)) return true;
            Gbu53GuidanceMode mode = GetStormBreakerMode(rack);
            if (mode != Gbu53GuidanceMode.Gps && mode != Gbu53GuidanceMode.Mmw) return true;

            if (rack.ml == null || rack.ml.missileCount <= 0)
            {
                result = false;
                return false;
            }

            Vector3 pos;
            Actor actor;
            GPSTarget gps;
            result = TryResolveStormBreakerTarget(rack, mode, out pos, out actor, out gps);
            return false;
        }

        internal static bool HandleStormBreakerGetImpactPoint(HPEquipLaserBombRack rack, ref Vector3 result)
        {
            if (!IsStormBreakerRack(rack)) return true;
            Gbu53GuidanceMode mode = GetStormBreakerMode(rack);
            if (mode != Gbu53GuidanceMode.Gps && mode != Gbu53GuidanceMode.Mmw) return true;

            WeaponManager wm = rack.weaponManager;
            if (wm == null || wm.vesselRB == null || rack.ml == null) return true;

            Vector3 targetPos;
            Actor targetActor;
            GPSTarget gps;
            bool hasTarget = TryResolveStormBreakerTarget(rack, mode, out targetPos, out targetActor, out gps);

            Vector3 initPos = wm.transform.position;
            Vector3 initVel = wm.vesselRB.velocity;
            Missile next = rack.ml.GetNextMissile();
            if (next != null)
                initVel += next.decoupleSpeed * next.decoupleDirection;

            float dragArea = LaserDragAreaField != null ? (float)LaserDragAreaField.GetValue(rack) : 0.05f;
            float bombMass = LaserBombMassField != null ? (float)LaserBombMassField.GetValue(rack) : 0.11f;
            Vector3 wind = wm.windMaster != null ? wm.windMaster.wind : Vector3.zero;

            float tti;
            Vector3 impact = HPEquipBombRack.GetBombImpactPoint(
                out tti, rack.ml, 0.2f, 60f, dragArea, bombMass,
                hasTarget, targetPos, initPos, initVel, wind, false);

            if (LaserImpactPointField != null)
                LaserImpactPointField.SetValue(rack, new FixedPoint(impact));
            if (LaserTimeToImpactField != null)
                LaserTimeToImpactField.SetValue(rack, tti);

            result = impact;
            return false;
        }

        internal static bool HandleStormBreakerCheckLaunchAuthorized(
            HPEquipLaserBombRack rack,
            bool requireLaserLOS,
            ref bool result)
        {
            if (!IsStormBreakerRack(rack)) return true;
            Gbu53GuidanceMode mode = GetStormBreakerMode(rack);
            if (mode != Gbu53GuidanceMode.Gps && mode != Gbu53GuidanceMode.Mmw) return true;

            if (LaserWillLaunchLoalProp != null)
                LaserWillLaunchLoalProp.SetValue(rack, false, null);
            LaserHideLoalMsgMethod?.Invoke(rack, null);
            LaserHideSeekerMsgMethod?.Invoke(rack, null);

            if (rack.ml == null || rack.ml.missileCount <= 0)
            {
                result = false;
                return false;
            }
            if (!requireLaserLOS)
            {
                result = true;
                return false;
            }

            Vector3 targetPos;
            Actor targetActor;
            GPSTarget gps;
            if (!TryResolveStormBreakerTarget(rack, mode, out targetPos, out targetActor, out gps))
            {
                result = false;
                return false;
            }

            float tti = LaserTimeToImpactField != null ? (float)LaserTimeToImpactField.GetValue(rack) : 1f;
            if (tti < 0f)
            {
                result = false;
                return false;
            }

            FixedPoint impactFp = LaserImpactPointField != null
                ? (FixedPoint)LaserImpactPointField.GetValue(rack)
                : new FixedPoint(rack.GetImpactPoint());
            float deployRadius = rack.GetDeployRadius(targetPos);
            result = (impactFp.point - targetPos).sqrMagnitude < deployRadius * deployRadius;
            return false;
        }

        internal static bool HandleStormBreakerDropBomb(HPEquipLaserBombRack rack)
        {
            if (!IsStormBreakerRack(rack)) return true;
            Gbu53GuidanceMode mode = GetStormBreakerMode(rack);
            if (mode != Gbu53GuidanceMode.Gps && mode != Gbu53GuidanceMode.Mmw) return true;

            if (rack.ml == null || rack.ml.missileCount <= 0)
                return false;

            Missile next = rack.ml.GetNextMissile();
            if (next != null)
            {
                Vector3 targetPos;
                Actor targetActor;
                GPSTarget gps;
                if (TryResolveStormBreakerTarget(rack, mode, out targetPos, out targetActor, out gps))
                {
                    next.guidanceMode = Missile.GuidanceModes.GPS;
                    GPSTarget launchTarget = gps ?? new GPSTarget(targetPos, mode == Gbu53GuidanceMode.Mmw ? "SDB2-MMW" : "SDB2-GPS", 1);
                    next.SetGPSTarget(launchTarget);

                    Gbu53StormBreakerSeeker seeker = next.GetComponent<Gbu53StormBreakerSeeker>()
                        ?? next.gameObject.AddComponent<Gbu53StormBreakerSeeker>();
                    Teams team = (rack.weaponManager != null && rack.weaponManager.actor != null)
                        ? rack.weaponManager.actor.team
                        : Teams.Allied;
                    seeker.Configure(mode, targetPos, targetActor, team, rack.weaponManager != null ? rack.weaponManager.actor : null);
                }
                else
                {
                    next.guidanceMode = Missile.GuidanceModes.Bomb;
                }
            }

            rack.ml.FireMissile();
            if (LaserLastTimeFiredField != null)
                LaserLastTimeFiredField.SetValue(rack, Time.time);
            if (rack.weaponManager != null)
                rack.weaponManager.ToggleCombinedWeapon();
            return false;
        }

        internal static void UpdateStormBreakerHudTargeter(HUDGPSBombTargeter hud)
        {
            if (hud == null || HudGuidedRackField == null) return;
            HPEquipLaserBombRack rack = HudGuidedRackField.GetValue(hud) as HPEquipLaserBombRack;
            if (rack == null || !IsStormBreakerRack(rack)) return;

            Gbu53GuidanceMode mode = GetStormBreakerMode(rack);
            if (mode != Gbu53GuidanceMode.Gps && mode != Gbu53GuidanceMode.Mmw) return;

            WeaponManager wm = HudWmField != null ? HudWmField.GetValue(hud) as WeaponManager : rack.weaponManager;
            Transform refTf = HudRefTfField != null ? HudRefTfField.GetValue(hud) as Transform : null;
            List<Transform> icons = HudGpsIconsField != null ? HudGpsIconsField.GetValue(hud) as List<Transform> : null;
            Transform selectedTf = HudSelectedTfField != null ? HudSelectedTfField.GetValue(hud) as Transform : null;
            Transform bearingRot = HudBearingRotField != null ? HudBearingRotField.GetValue(hud) as Transform : null;
            if (wm == null || refTf == null || icons == null || icons.Count == 0) return;

            Vector3 selWorldPos;
            Actor selActor;
            GPSTarget selGps;
            if (!TryResolveStormBreakerTarget(rack, mode, out selWorldPos, out selActor, out selGps))
            {
                for (int i = 0; i < icons.Count; i++)
                    if (icons[i] != null) icons[i].gameObject.SetActive(false);
                if (selectedTf != null) selectedTf.gameObject.SetActive(false);
                if (bearingRot != null) bearingRot.gameObject.SetActive(false);
                if (HudDisabledIconsField != null) HudDisabledIconsField.SetValue(hud, true);
                return;
            }

            float deployRadius = Mathf.Max(1f, rack.GetDeployRadius(refTf.position));
            float hudRadius = HudRadiusField != null ? (float)HudRadiusField.GetValue(hud) : 50f;
            float scale = hudRadius / deployRadius;
            bool launchAuth = rack.LaunchAuthorized();

            if (mode == Gbu53GuidanceMode.Gps && wm.gpsSystem != null && wm.gpsSystem.hasTarget
                && wm.gpsSystem.currentGroup != null && wm.gpsSystem.currentGroup.targets != null)
            {
                var targets = wm.gpsSystem.currentGroup.targets;
                int selIdx = wm.gpsSystem.currentGroup.currentTargetIdx;
                GameObject template = HudTargetTemplateField != null ? HudTargetTemplateField.GetValue(hud) as GameObject : null;
                while (icons.Count < targets.Count && template != null && icons[0] != null)
                {
                    GameObject extra = UnityEngine.Object.Instantiate(template, icons[0].parent);
                    icons.Add(extra.transform);
                }

                int shown = Mathf.Min(targets.Count, icons.Count);
                for (int i = 0; i < icons.Count; i++)
                {
                    if (icons[i] == null) continue;
                    if (i < shown && targets[i] != null)
                    {
                        Vector3 rel = refTf.InverseTransformPoint(targets[i].worldPosition);
                        Vector3 local = new Vector3(rel.x, rel.z, 0f) * scale;
                        icons[i].gameObject.SetActive(true);
                        icons[i].localPosition = local;
                        if (i == selIdx)
                        {
                            if (selectedTf != null)
                            {
                                selectedTf.localPosition = local;
                                selectedTf.gameObject.SetActive(launchAuth);
                            }
                            if (bearingRot != null)
                            {
                                bearingRot.gameObject.SetActive(true);
                                bearingRot.localRotation = Quaternion.LookRotation(Vector3.forward, local - bearingRot.localPosition);
                            }
                        }
                    }
                    else
                    {
                        icons[i].gameObject.SetActive(false);
                    }
                }
            }
            else
            {
                // MMW mode: plot live TSD/TGP/GPS basket center inside HUD deploy ring
                Vector3 rel = refTf.InverseTransformPoint(selWorldPos);
                Vector3 local = new Vector3(rel.x, rel.z, 0f) * scale;
                for (int i = 0; i < icons.Count; i++)
                {
                    if (icons[i] == null) continue;
                    if (i == 0)
                    {
                        icons[i].gameObject.SetActive(true);
                        icons[i].localPosition = local;
                    }
                    else
                    {
                        icons[i].gameObject.SetActive(false);
                    }
                }
                if (selectedTf != null)
                {
                    selectedTf.localPosition = local;
                    selectedTf.gameObject.SetActive(launchAuth);
                }
                if (bearingRot != null)
                {
                    bearingRot.gameObject.SetActive(true);
                    bearingRot.localRotation = Quaternion.LookRotation(Vector3.forward, local - bearingRot.localPosition);
                }
            }

            Transform optScaler = HudOptScalerField != null ? HudOptScalerField.GetValue(hud) as Transform : null;
            if (optScaler != null)
            {
                float minAlt = HudOptMinAltField != null ? (float)HudOptMinAltField.GetValue(hud) : 500f;
                float maxAlt = HudOptMaxAltField != null ? (float)HudOptMaxAltField.GetValue(hud) : 12000f;
                float optMin = HudOptMinField != null ? (float)HudOptMinField.GetValue(hud) : 0.25f;
                float optMax = HudOptMaxField != null ? (float)HudOptMaxField.GetValue(hud) : 0.85f;
                float altDelta = wm.transform.position.y - selWorldPos.y;
                float optScale = Mathf.Lerp(optMin, optMax, Mathf.InverseLerp(minAlt, maxAlt, altDelta));
                optScaler.localScale = Vector3.one * optScale;
            }

            Text crLbl = HudCrossRangeLblField != null ? HudCrossRangeLblField.GetValue(hud) as Text : null;
            MeasurementManager meas = HudMeasurementsField != null ? HudMeasurementsField.GetValue(hud) as MeasurementManager : null;
            if (crLbl != null && meas != null)
                crLbl.text = string.Format("CR|{0}", meas.FormattedDistance(deployRadius, false));

            if (HudDisabledIconsField != null)
                HudDisabledIconsField.SetValue(hud, false);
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

    /// <summary>
    /// Tri-mode terminal seeker for GBU-53/B StormBreaker (SDB II) when launched in MMW mode:
    /// 1. Laser override (ownship Sniper XR or buddy lase inside 12 km / +/-42 deg terminal cone).
    /// 2. Active Ka-band MMW terminal lock-on (14 km / +/-42 deg, clear terrain LOS) to the
    ///    designated surface/naval vehicle or autonomous target acquisition inside a 1.5 km basket.
    /// 3. Link-16 network midcourse updates for a TSD/TGP-designated moving target prior to terminal range.
    /// 4. Falls back cleanly to GPS/INS basket impact on static structures if no vehicles are present.
    /// </summary>
    internal sealed class Gbu53StormBreakerSeeker : MonoBehaviour
    {
        private static readonly FieldInfo LaserPointsField =
            AccessTools.Field(typeof(TargetManager), "laserPoints");

        private Missile missile;
        private Gbu53GuidanceMode mode = Gbu53GuidanceMode.Gps;
        private Vector3 basketPos;
        private Actor designatedActor;
        private Actor lockedMmwActor;
        private Teams launcherTeam = Teams.Allied;
        private Actor launcherActor;
        private float nextScanTime;
        private float nextMidcourseTime;
        private const float ScanIntervalSec = 0.08f;
        private const float MidcourseIntervalSec = 1.0f;

        private void Awake()
        {
            missile = GetComponent<Missile>();
        }

        public void Configure(
            Gbu53GuidanceMode guidanceMode,
            Vector3 initialBasketPos,
            Actor initialActor,
            Teams team,
            Actor launcher)
        {
            mode = guidanceMode;
            basketPos = initialBasketPos;
            designatedActor = initialActor;
            lockedMmwActor = initialActor;
            launcherTeam = team;
            launcherActor = launcher;
        }

        private void FixedUpdate()
        {
            if (mode != Gbu53GuidanceMode.Mmw || missile == null || !missile.fired || !missile.isLocal)
                return;
            if (Time.time < nextScanTime)
                return;
            nextScanTime = Time.time + ScanIntervalSec;

            Vector3 bombPos = missile.transform.position;
            Vector3 bombVel = missile.rb != null && missile.rb.velocity.sqrMagnitude > 25f
                ? missile.rb.velocity
                : missile.transform.forward * 220f;
            Vector3 bombFwd = bombVel.normalized;

            // 1. Tri-mode SAL laser override (ownship Sniper XR or allied buddy laser)
            Vector3 laserSpot;
            Vector3 laserVel;
            if (TryFindLaserOverride(bombPos, bombFwd, out laserSpot, out laserVel))
            {
                Vector3 leadLaser = F16WeaponGuidanceLogic.ComputeLeadInterceptPoint(bombPos, bombVel, laserSpot, laserVel);
                missile.SetGPSTarget(new GPSTarget(leadLaser, "SDB2-SAL", 1));
                return;
            }

            // 2. Active Ka-band MMW terminal seeker (<= 14 km, +/-42 deg, clear terrain LOS)
            if (lockedMmwActor != null && (!lockedMmwActor.alive || !F16WeaponGuidanceLogic.IsStormBreakerSurfaceRole(lockedMmwActor.role)))
                lockedMmwActor = null;

            if (lockedMmwActor != null)
            {
                Vector3 tPos = lockedMmwActor.position;
                bool inMmw = F16WeaponGuidanceLogic.IsStormBreakerMmwTargetInEnvelope(
                    bombPos, bombFwd, tPos, basketPos,
                    F16WeaponGuidanceLogic.StormBreakerMmwMaxRangeMeters,
                    F16WeaponGuidanceLogic.StormBreakerMmwHalfConeDeg,
                    F16WeaponGuidanceLogic.StormBreakerMmwBasketRadiusMeters,
                    requireBasketProximity: false);
                if (inMmw && !Physics.Linecast(bombPos, tPos + Vector3.up * 2f, 1, QueryTriggerInteraction.Ignore))
                {
                    basketPos = tPos;
                    Vector3 lead = F16WeaponGuidanceLogic.ComputeLeadInterceptPoint(bombPos, bombVel, tPos, lockedMmwActor.velocity);
                    missile.SetGPSTarget(new GPSTarget(lead, "SDB2-MMW", 1));
                    return;
                }
            }

            // 3. Autonomous Ka-band MMW acquisition inside search basket when within terminal range
            float basketDistSqr = (basketPos - bombPos).sqrMagnitude;
            float maxRange = F16WeaponGuidanceLogic.StormBreakerMmwMaxRangeMeters;
            if (basketDistSqr <= (maxRange + F16WeaponGuidanceLogic.StormBreakerMmwBasketRadiusMeters) * (maxRange + F16WeaponGuidanceLogic.StormBreakerMmwBasketRadiusMeters))
            {
                Actor acquired = ScanBasketForMmwTarget(bombPos, bombFwd);
                if (acquired != null)
                {
                    lockedMmwActor = acquired;
                    basketPos = acquired.position;
                    Vector3 lead = F16WeaponGuidanceLogic.ComputeLeadInterceptPoint(bombPos, bombVel, acquired.position, acquired.velocity);
                    missile.SetGPSTarget(new GPSTarget(lead, "SDB2-MMW", 1));
                    return;
                }
            }

            // 4. Link-16 network midcourse update while gliding from standoff (> 14 km)
            if (designatedActor != null && designatedActor.alive && Time.time >= nextMidcourseTime)
            {
                nextMidcourseTime = Time.time + MidcourseIntervalSec;
                if (launcherActor != null && launcherActor.alive && launcherActor.weaponManager != null
                    && launcherActor.weaponManager.tsc != null)
                {
                    basketPos = designatedActor.position;
                    Vector3 midLead = F16WeaponGuidanceLogic.ComputeLeadInterceptPoint(bombPos, bombVel, basketPos, designatedActor.velocity);
                    missile.SetGPSTarget(new GPSTarget(midLead, "SDB2-DL", 1));
                }
            }
        }

        private Actor ScanBasketForMmwTarget(Vector3 bombPos, Vector3 bombFwd)
        {
            TargetManager tm = TargetManager.instance;
            if (tm == null || tm.allActors == null) return null;

            Actor best = null;
            float bestBasketDistSqr = float.PositiveInfinity;
            var actors = tm.allActors;
            for (int i = 0; i < actors.Count; i++)
            {
                Actor a = actors[i];
                if (a == null || !a.alive || a.team == launcherTeam) continue;
                if (!F16WeaponGuidanceLogic.IsStormBreakerSurfaceRole(a.role)) continue;

                Vector3 aPos = a.position;
                Vector3 dBasket = aPos - basketPos;
                dBasket.y = 0f;
                float bSqr = dBasket.sqrMagnitude;
                if (bSqr >= bestBasketDistSqr) continue;

                if (!F16WeaponGuidanceLogic.IsStormBreakerMmwTargetInEnvelope(
                        bombPos, bombFwd, aPos, basketPos,
                        F16WeaponGuidanceLogic.StormBreakerMmwMaxRangeMeters,
                        F16WeaponGuidanceLogic.StormBreakerMmwHalfConeDeg,
                        F16WeaponGuidanceLogic.StormBreakerMmwBasketRadiusMeters,
                        requireBasketProximity: true))
                    continue;

                if (Physics.Linecast(bombPos, aPos + Vector3.up * 2f, 1, QueryTriggerInteraction.Ignore))
                    continue;

                best = a;
                bestBasketDistSqr = bSqr;
            }
            return best;
        }

        private bool TryFindLaserOverride(Vector3 bombPos, Vector3 bombFwd, out Vector3 spotPos, out Vector3 spotVel)
        {
            spotPos = Vector3.zero;
            spotVel = Vector3.zero;
            float bestDistSqr = float.PositiveInfinity;
            bool found = false;

            Actor launcher = launcherActor ?? missile.launchedByActor;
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
                        spotPos = spot;
                        spotVel = tgp.lockedActor != null ? tgp.lockedActor.velocity : tgp.targetVelocity;
                        bestDistSqr = (spot - bombPos).sqrMagnitude;
                        found = true;
                    }
                }
            }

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
                        spotPos = spot;
                        spotVel = lp.velocity;
                        bestDistSqr = dSqr;
                        found = true;
                    }
                }
            }
            return found;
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

    [HarmonyPatch(typeof(HPEquipLaserBombRack), "OnEquip")]
    [HarmonyPriority(Priority.Last)]
    internal static class HPEquipLaserBombRack_OnEquip_StormBreaker_Patch
    {
        private static void Postfix(HPEquipLaserBombRack __instance)
        {
            try { F16WeaponGuidancePatch.OnStormBreakerEquip(__instance); }
            catch (Exception ex) { Main.LogWarn("Error initializing StormBreaker tri-mode rack: " + ex.Message); }
        }
    }

    [HarmonyPatch(typeof(HPEquipLaserBombRack), "ToggleTargetMode")]
    internal static class HPEquipLaserBombRack_ToggleTargetMode_StormBreaker_Patch
    {
        private static bool Prefix(HPEquipLaserBombRack __instance, ref string __result)
        {
            try { return F16WeaponGuidancePatch.HandleStormBreakerToggle(__instance, ref __result); }
            catch (Exception ex)
            {
                Main.LogWarn("Error toggling StormBreaker mode: " + ex.Message);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(HPEquipLaserBombRack), "HasGuidedBombTarget")]
    internal static class HPEquipLaserBombRack_HasGuidedBombTarget_StormBreaker_Patch
    {
        private static bool Prefix(HPEquipLaserBombRack __instance, ref bool __result)
        {
            try { return F16WeaponGuidancePatch.HandleStormBreakerHasTarget(__instance, ref __result); }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(HPEquipLaserBombRack), "GetImpactPoint")]
    internal static class HPEquipLaserBombRack_GetImpactPoint_StormBreaker_Patch
    {
        private static bool Prefix(HPEquipLaserBombRack __instance, ref Vector3 __result)
        {
            try { return F16WeaponGuidancePatch.HandleStormBreakerGetImpactPoint(__instance, ref __result); }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(HPEquipLaserBombRack), "CheckLaunchAuthorized")]
    internal static class HPEquipLaserBombRack_CheckLaunchAuthorized_StormBreaker_Patch
    {
        private static bool Prefix(HPEquipLaserBombRack __instance, bool requireLaserLOS, ref bool __result)
        {
            try { return F16WeaponGuidancePatch.HandleStormBreakerCheckLaunchAuthorized(__instance, requireLaserLOS, ref __result); }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(HPEquipLaserBombRack), "DropBomb")]
    internal static class HPEquipLaserBombRack_DropBomb_StormBreaker_Patch
    {
        private static bool Prefix(HPEquipLaserBombRack __instance)
        {
            try { return F16WeaponGuidancePatch.HandleStormBreakerDropBomb(__instance); }
            catch (Exception ex)
            {
                Main.LogWarn("Error releasing StormBreaker bomb: " + ex.Message);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(HPEquipLaserBombRack), "SaveEquipData")]
    internal static class HPEquipLaserBombRack_SaveEquipData_StormBreaker_Patch
    {
        private static void Postfix(HPEquipLaserBombRack __instance, ConfigNode weaponNode)
        {
            try
            {
                if (weaponNode != null && F16WeaponGuidancePatch.IsStormBreakerRack(__instance))
                    weaponNode.SetValue("gbu53Mode", F16WeaponGuidancePatch.GetStormBreakerMode(__instance));
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(HPEquipLaserBombRack), "LoadEquipData")]
    internal static class HPEquipLaserBombRack_LoadEquipData_StormBreaker_Patch
    {
        private static void Postfix(HPEquipLaserBombRack __instance, ConfigNode weaponNode)
        {
            try
            {
                if (weaponNode != null && F16WeaponGuidancePatch.IsStormBreakerRack(__instance))
                {
                    Gbu53GuidanceMode saved = Gbu53GuidanceMode.Mmw;
                    if (ConfigNodeUtils.TryParseValue<Gbu53GuidanceMode>(weaponNode, "gbu53Mode", ref saved))
                        F16WeaponGuidancePatch.SyncStormBreakerModeOnRack(__instance, saved);
                }
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(HUDGPSBombTargeter), "LateUpdate")]
    internal static class HUDGPSBombTargeter_LateUpdate_StormBreaker_Patch
    {
        private static void Postfix(HUDGPSBombTargeter __instance)
        {
            try { F16WeaponGuidancePatch.UpdateStormBreakerHudTargeter(__instance); }
            catch { }
        }
    }
}
