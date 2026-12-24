using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using VTOLVR.DLC.Rotorcraft;

namespace RadarGuidanceRealism
{
    /// <summary>
    /// Cached per-actor lookups and per-tracker coast-memory timers.
    /// Avoids per-frame GetComponent/Raycast allocations and clears cleanly on UnLoad.
    /// </summary>
    internal static class RadarGuidanceState
    {
        private struct ActorComponentCache
        {
            public bool CheckedRotor;
            public HelicopterRotor Rotor;
            public float LastGroundProbeTime;
            public bool HasGroundAlt;
            public float GroundAltMeters;
        }

        private const float GroundProbeCacheSeconds = 0.35f;
        private const int MaxCacheEntries = 256;

        private static readonly Dictionary<int, ActorComponentCache> s_actorCache =
            new Dictionary<int, ActorComponentCache>(64);

        // Key: tracker instance ID (LockingRadar) or composite (Radar ID + TWS slot).
        private static readonly Dictionary<long, float> s_coastTimers =
            new Dictionary<long, float>(64);

        private static readonly System.Reflection.FieldInfo s_rotorVelField =
            AccessTools.Field(typeof(HelicopterRotor), "rotationVelocity");

        internal static readonly AccessTools.FieldRef<Missile, RadarLockData> MissileRadarLockRef =
            AccessTools.FieldRefAccess<Missile, RadarLockData>("<radarLock>k__BackingField");
        internal static readonly AccessTools.FieldRef<Missile, bool> MissileActiveRef =
            AccessTools.FieldRefAccess<Missile, bool>("active");
        internal static readonly AccessTools.FieldRef<Missile, bool> MissileStartedRadarLookRef =
            AccessTools.FieldRefAccess<Missile, bool>("startedRadarLook");
        internal static readonly AccessTools.FieldRef<Missile, TacticalSituationController> MissileDatalinkTscRef =
            AccessTools.FieldRefAccess<Missile, TacticalSituationController>("datalinkTSC");
        internal static readonly System.Reflection.MethodInfo MissileFilterReacquireMethod =
            AccessTools.Method(typeof(Missile), "FilterRadarReacquire", new[] { typeof(Actor) });

        public static void Cleanup()
        {
            s_actorCache.Clear();
            s_coastTimers.Clear();
            HojSearch.Cleanup();
        }

        public static bool IsAirToAirRadar(Radar radar)
        {
            // Ground-capable radars (e.g., AH-94 FCR, surface search) explicitly set detectGround = true.
            // Anti-ship radar seekers set detectShips = true and detectAircraft = false.
            return radar != null && radar.detectAircraft && !radar.detectGround;
        }

        public static bool IsAirToAirLockingRadar(LockingRadar lr)
        {
            if (lr == null)
                return false;

            if (lr.radar != null)
                return IsAirToAirRadar(lr.radar);

            // Standalone locking radar without linked search radar: treat as A/A (we only ever
            // evaluate Actor.Roles.Air targets, so anti-ship/ground locks are never touched).
            return true;
        }

        public static bool IsAirToAirRadarMissile(Missile missile)
        {
            if (missile == null || missile.guidanceMode != Missile.GuidanceModes.Radar)
                return false;

            if (missile.aamSearchRadar != null)
                return missile.aamSearchRadar.detectAircraft &&
                       !missile.aamSearchRadar.detectGround &&
                       !missile.aamSearchRadar.detectShips;

            return true;
        }

        public static bool IsActiveRadarAam(Missile missile)
        {
            return IsAirToAirRadarMissile(missile) &&
                   missile.aamSearchRadar != null &&
                   missile.lockingRadar != null;
        }

        internal static void ReportFriendlyLock(Missile missile, Actor target, string mode)
        {
            if (target && missile.actor && target.team == missile.actor.team)
                Main.LogWarn("BLUE-ON-BLUE active seeker lock: " + missile.gameObject.name +
                             " locked friendly " + target.DebugName() + " (" + mode + ")");
        }

        public static bool IsAesaOrActiveSeekerLock(LockingRadar lr)
        {
            if (lr == null || !IsAirToAirLockingRadar(lr))
                return false;

            if (lr.isMissile)
                return true;

            return lr.radar != null && lr.radar.freqHop;
        }

        public static float ComputeLockedTargetRadialSpeed(LockingRadar lr)
        {
            if (lr == null || lr.currentLock == null || lr.currentLock.actor == null)
                return 0.0f;

            Vector3 radarPos = lr.referenceTransform != null
                ? lr.referenceTransform.position
                : lr.transform.position;
            Vector3 los = lr.currentLock.position - radarPos;
            float mag = los.magnitude;
            if (mag <= 1e-3f)
                return 0.0f;

            return Mathf.Abs(Vector3.Dot(los / mag, lr.currentLock.actor.velocity));
        }

        public static ClutterEvaluation EvaluateAirActor(
            Vector3 radarPosition,
            Actor target,
            bool isMissileSeeker)
        {
            ClutterEvaluation pass = default(ClutterEvaluation);
            if (target == null || target.role != Actor.Roles.Air)
                return pass;

            FlightInfo fi = target.flightInfo;
            bool hasFlightInfo = fi != null;
            bool isLanded = hasFlightInfo && fi.isLanded;
            Vector3 worldVel = target.velocity;
            Vector3 surfaceVel = hasFlightInfo ? fi.surfaceVelocity : Vector3.zero;
            Vector3 relVel = hasFlightInfo ? (worldVel - surfaceVel) : worldVel;

            float rotorRpm = GetActorRotorRpm(target);

            // Fast-path: airborne, non-landed aircraft whose radial speed already clears the
            // maximum possible clutter notch needs zero physics raycasts.
            Vector3 targetPos = target.position;
            Vector3 los = targetPos - radarPosition;
            float losMag = los.magnitude;
            float radialSpeed = losMag > 1e-3f ? Mathf.Abs(Vector3.Dot(los / losMag, relVel)) : 0.0f;
            float surfSpeed = relVel.magnitude;

            if (!isLanded &&
                surfSpeed >= PulseDopplerPhysics.ParkedSurfaceSpeedMps &&
                radialSpeed >= PulseDopplerPhysics.FastPassRadialSpeedMps)
            {
                return pass;
            }

            bool hasHeightAgl = false;
            float heightAgl = 9999.0f;

            if (hasFlightInfo)
            {
                hasHeightAgl = true;
                heightAgl = fi.radarAltitude;
            }
            else if (surfSpeed < PulseDopplerPhysics.ParkedSurfaceSpeedMps &&
                     rotorRpm < PulseDopplerPhysics.HermAirborneMinRpm)
            {
                hasHeightAgl = TryGetCachedGroundAlt(target, targetPos, out heightAgl);
            }

            bool effectiveGrounded = PulseDopplerPhysics.IsEffectivelyGrounded(
                hasFlightInfo,
                isLanded,
                surfSpeed,
                hasHeightAgl,
                heightAgl,
                rotorRpm);

            bool inGroundClutter = effectiveGrounded;
            float groundDist = effectiveGrounded ? 0.0f : -1.0f;

            if (!effectiveGrounded &&
                !PulseDopplerPhysics.HasHermRotorBreakout(false, rotorRpm) &&
                radialSpeed < PulseDopplerPhysics.AirborneNotchBaseRadarMps)
            {
                inGroundClutter = ProbeLookDownGroundClutter(radarPosition, targetPos, out groundDist);
            }

            AirTargetKinematicSample sample = new AirTargetKinematicSample
            {
                RadarPosition = radarPosition,
                TargetPosition = targetPos,
                TargetWorldVelocity = worldVel,
                SurfaceVelocity = surfaceVel,
                HasFlightInfo = hasFlightInfo,
                IsLanded = isLanded,
                HeightAglMeters = heightAgl,
                HasHeightAgl = hasHeightAgl,
                RotorRpm = rotorRpm,
                InGroundClutter = inGroundClutter,
                GroundClutterDistMeters = groundDist,
                IsMissileSeeker = isMissileSeeker
            };

            return PulseDopplerPhysics.EvaluateAirTarget(sample);
        }

        public static bool IsBlockedForAamDatalink(Actor target)
        {
            if (target == null || target.role != Actor.Roles.Air)
                return false;

            FlightInfo fi = target.flightInfo;
            bool hasFlightInfo = fi != null;
            bool isLanded = hasFlightInfo && fi.isLanded;
            Vector3 worldVel = target.velocity;
            Vector3 surfaceVel = hasFlightInfo ? fi.surfaceVelocity : Vector3.zero;
            float surfSpeed = (hasFlightInfo ? (worldVel - surfaceVel) : worldVel).magnitude;

            if (!isLanded && surfSpeed >= PulseDopplerPhysics.ParkedSurfaceSpeedMps)
                return false;

            float rotorRpm = GetActorRotorRpm(target);
            bool hasHeightAgl = false;
            float heightAgl = 9999.0f;

            if (hasFlightInfo)
            {
                hasHeightAgl = true;
                heightAgl = fi.radarAltitude;
            }
            else if (surfSpeed < PulseDopplerPhysics.ParkedSurfaceSpeedMps &&
                     rotorRpm < PulseDopplerPhysics.HermAirborneMinRpm)
            {
                hasHeightAgl = TryGetCachedGroundAlt(target, target.position, out heightAgl);
            }

            return PulseDopplerPhysics.IsBlockedForAamDatalinkLaunch(
                hasFlightInfo,
                isLanded,
                worldVel,
                surfaceVel,
                hasHeightAgl,
                heightAgl,
                rotorRpm);
        }

        public static bool ShouldRouteUninstrumentedAirActorToGroundRadar(
            Actor target,
            bool radarDetectsGround)
        {
            if (target == null || target.role != Actor.Roles.Air)
                return false;

            if (target.flightInfo != null)
                return false;

            float surfSpeed = target.velocity.magnitude;
            if (surfSpeed >= PulseDopplerPhysics.ParkedSurfaceSpeedMps)
                return false;

            float rotorRpm = GetActorRotorRpm(target);
            if (!radarDetectsGround && rotorRpm >= PulseDopplerPhysics.HermAirborneMinRpm)
                return false;

            float heightAgl;
            bool hasHeightAgl = TryGetCachedGroundAlt(target, target.position, out heightAgl);

            return PulseDopplerPhysics.ShouldRouteUninstrumentedAirActorToGroundRadar(
                false,
                radarDetectsGround,
                surfSpeed,
                hasHeightAgl,
                heightAgl,
                rotorRpm);
        }

        public static bool UpdateCoastAndShouldDrop(long trackerKey, ClutterEvaluation eval)
        {
            if (!eval.Rejected)
            {
                s_coastTimers.Remove(trackerKey);
                return false;
            }

            if (s_coastTimers.Count > MaxCacheEntries)
                s_coastTimers.Clear();

            float entryTime;
            if (!s_coastTimers.TryGetValue(trackerKey, out entryTime))
                entryTime = -1.0f;

            bool shouldDrop = PulseDopplerPhysics.ShouldDropHeldTrack(eval, Time.time, ref entryTime);
            if (shouldDrop)
            {
                s_coastTimers.Remove(trackerKey);
            }
            else if (entryTime >= 0.0f)
            {
                s_coastTimers[trackerKey] = entryTime;
            }

            return shouldDrop;
        }

        public static void ClearCoast(long trackerKey)
        {
            s_coastTimers.Remove(trackerKey);
        }

        public static long MakeLockingRadarKey(LockingRadar lr)
        {
            return ((long)lr.GetInstanceID() << 8) | 1L;
        }

        public static long MakeTwsKey(Radar radar, int twsIdx)
        {
            return ((long)radar.GetInstanceID() << 8) | (long)((twsIdx & 0x3F) + 64);
        }

        private static float GetActorRotorRpm(Actor target)
        {
            if (s_actorCache.Count > MaxCacheEntries)
                s_actorCache.Clear();

            int id = target.GetInstanceID();
            ActorComponentCache entry;
            s_actorCache.TryGetValue(id, out entry);

            if (!entry.CheckedRotor)
            {
                entry.CheckedRotor = true;
                entry.Rotor = target.GetComponentInChildren<HelicopterRotor>(true);
                s_actorCache[id] = entry;
            }

            if (entry.Rotor == null)
                return 0.0f;

            if (entry.Rotor.inputShaft != null)
                return Mathf.Abs(entry.Rotor.inputShaft.outputRPM);

            if (s_rotorVelField != null)
            {
                object val = s_rotorVelField.GetValue(entry.Rotor);
                if (val is float degPerSec)
                    return PulseDopplerPhysics.RotorDegPerSecToRpm(degPerSec);
            }

            return 0.0f;
        }

        private static bool TryGetCachedGroundAlt(Actor target, Vector3 targetPos, out float heightAgl)
        {
            if (s_actorCache.Count > MaxCacheEntries)
                s_actorCache.Clear();

            int id = target.GetInstanceID();
            ActorComponentCache entry;
            s_actorCache.TryGetValue(id, out entry);

            float now = Time.time;
            if (entry.LastGroundProbeTime > 0.0f && (now - entry.LastGroundProbeTime) < GroundProbeCacheSeconds)
            {
                heightAgl = entry.GroundAltMeters;
                return entry.HasGroundAlt;
            }

            entry.LastGroundProbeTime = now;
            float bestAlt = float.MaxValue;
            bool found = false;

            // Downward raycast onto terrain/runways/carrier decks (layer 0 = Default, mask 1).
            RaycastHit hit;
            if (Physics.Raycast(targetPos + Vector3.up * 2.0f, Vector3.down, out hit, 60.0f, 1))
            {
                bestAlt = Mathf.Max(0.0f, hit.distance - 2.0f);
                found = true;
            }

            if (WaterPhysics.instance != null)
            {
                float waterAlt = WaterPhysics.GetAltitude(targetPos);
                if (waterAlt >= -5.0f && waterAlt < bestAlt)
                {
                    bestAlt = Mathf.Max(0.0f, waterAlt);
                    found = true;
                }
            }

            entry.HasGroundAlt = found;
            entry.GroundAltMeters = found ? bestAlt : 9999.0f;
            s_actorCache[id] = entry;

            heightAgl = entry.GroundAltMeters;
            return found;
        }

        private static bool ProbeLookDownGroundClutter(Vector3 radarPos, Vector3 targetPos, out float groundDist)
        {
            groundDist = -1.0f;
            Vector3 los = targetPos - radarPos;
            float losMag = los.magnitude;
            if (losMag <= 1e-3f)
                return false;

            Vector3 dir = los / losMag;
            float maxDist = PulseDopplerPhysics.StrongClutterFadeMaxDistM;
            float bestDist = maxDist;
            bool hitAny = false;

            Ray ray = new Ray(targetPos, dir);
            RaycastHit hit;
            if (Physics.Raycast(ray, out hit, maxDist, 1))
            {
                bestDist = hit.distance;
                hitAny = true;
            }

            if (WaterPhysics.instance != null)
            {
                float waterDist;
                if (WaterPhysics.instance.waterPlane.Raycast(ray, out waterDist) &&
                    waterDist > 0.0f &&
                    waterDist < bestDist)
                {
                    bestDist = waterDist;
                    hitAny = true;
                }
            }

            if (hitAny)
            {
                groundDist = bestDist;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Extends stock Radar.RoleFilterTarget's FlightInfo.isLanded ground-radar routing to static
    /// or uninstrumented parked aircraft (flightInfo == null) sitting on ramps/airbases so they
    /// appear cleanly as lockable GND SAR targets while staying masked on A/A search radars.
    /// </summary>
    [HarmonyPatch(typeof(Radar), "RoleFilterTarget")]
    internal static class Patch_Radar_RoleFilterTarget
    {
        static void Postfix(
            Radar __instance,
            Actor a,
            Actor.Roles role,
            ref bool isGroundTarget,
            ref bool __result)
        {
            if (Main.Instance == null || __instance == null || a == null || isGroundTarget || role != Actor.Roles.Air)
                return;

            if (RadarGuidanceState.ShouldRouteUninstrumentedAirActorToGroundRadar(a, __instance.detectGround))
            {
                isGroundTarget = true;
                __result = __instance.detectGround;
            }
        }
    }

    /// <summary>
    /// Prevents A/A search radars and active AAM search seekers from adding parked or
    /// deep-clutter-notched aircraft to their detected contacts.
    /// Ground-capable radars (detectGround == true) are completely unaffected.
    /// </summary>
    [HarmonyPatch(typeof(Radar), "DetectActor")]
    internal static class Patch_Radar_DetectActor
    {
        static bool Prefix(Radar __instance, Actor a)
        {
            if (Main.Instance == null || a == null || a.role != Actor.Roles.Air)
                return true;

            if (!RadarGuidanceState.IsAirToAirRadar(__instance))
                return true;

            Vector3 radarPos = __instance.radarTransform != null
                ? __instance.radarTransform.position
                : __instance.transform.position;

            ClutterEvaluation eval = RadarGuidanceState.EvaluateAirActor(radarPos, a, __instance.isMissile);
            return !eval.Rejected;
        }
    }

    /// <summary>
    /// Drops A/A TWS tracks when a tracked aircraft lands and stops or holds a sustained
    /// look-down zero-Doppler notch against terrain.
    /// </summary>
    [HarmonyPatch(typeof(Radar), "FinalizeTWSDUpdate")]
    internal static class Patch_Radar_FinalizeTWSDUpdate
    {
        static bool Prefix(Radar __instance, int twsIdx)
        {
            if (Main.Instance == null || __instance == null || !RadarGuidanceState.IsAirToAirRadar(__instance))
                return true;

            if (__instance.twsTracks == null || twsIdx < 0 || twsIdx >= __instance.twsTracks.Length)
                return true;

            Radar.DetectedUnit du = __instance.twsTracks[twsIdx];
            if (du.actor == null || du.actor.role != Actor.Roles.Air)
                return true;

            Vector3 radarPos = __instance.radarTransform != null
                ? __instance.radarTransform.position
                : __instance.transform.position;

            ClutterEvaluation eval = RadarGuidanceState.EvaluateAirActor(radarPos, du.actor, __instance.isMissile);
            long key = RadarGuidanceState.MakeTwsKey(__instance, twsIdx);
            if (RadarGuidanceState.UpdateCoastAndShouldDrop(key, eval))
            {
                __instance.RemoveTWSTarget(twsIdx);
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Rejects initial STT or active-AAM seeker lock acquisition on parked/taxiing or
    /// deep-clutter-notched aircraft.
    /// </summary>
    [HarmonyPatch(typeof(LockingRadar), nameof(LockingRadar.GetLock), new[] { typeof(Radar.DetectedUnit) })]
    internal static class Patch_LockingRadar_GetLock_DetectedUnit
    {
        static bool Prefix(LockingRadar __instance, Radar.DetectedUnit du, ref bool __result)
        {
            if (Main.Instance == null || du.actor == null || du.actor.role != Actor.Roles.Air)
                return true;

            if (!RadarGuidanceState.IsAirToAirLockingRadar(__instance))
                return true;

            Vector3 radarPos = __instance.referenceTransform != null
                ? __instance.referenceTransform.position
                : __instance.transform.position;

            ClutterEvaluation eval = RadarGuidanceState.EvaluateAirActor(radarPos, du.actor, __instance.isMissile);
            if (eval.Rejected)
            {
                __result = false;
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Rejects STT/SARH/AAM lock handoff onto parked/taxiing or deep-clutter-notched aircraft.
    /// </summary>
    [HarmonyPatch(typeof(LockingRadar), nameof(LockingRadar.TransferLock))]
    internal static class Patch_LockingRadar_TransferLock
    {
        static bool Prefix(LockingRadar __instance, RadarLockData lockData, ref bool __result)
        {
            if (Main.Instance == null || lockData == null || lockData.actor == null || lockData.actor.role != Actor.Roles.Air)
                return true;

            if (!RadarGuidanceState.IsAirToAirLockingRadar(__instance))
                return true;

            Vector3 radarPos = __instance.referenceTransform != null
                ? __instance.referenceTransform.position
                : __instance.transform.position;

            ClutterEvaluation eval = RadarGuidanceState.EvaluateAirActor(radarPos, lockData.actor, __instance.isMissile);
            if (eval.Rejected)
            {
                __result = false;
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Breaks held A/A STT and active-AAM seeker locks once a target lands and slows below MDV
    /// or holds a sustained look-down zero-Doppler notch against terrain.
    /// </summary>
    [HarmonyPatch(typeof(LockingRadar), "UpdateCurrentLockData")]
    internal static class Patch_LockingRadar_UpdateCurrentLockData
    {
        static void Postfix(LockingRadar __instance, bool initialAcquire, ref bool __result)
        {
            if (Main.Instance == null || !__result || __instance == null)
                return;

            RadarLockData curr = __instance.currentLock;
            if (curr == null || curr.actor == null || curr.actor.role != Actor.Roles.Air)
                return;

            if (!RadarGuidanceState.IsAirToAirLockingRadar(__instance))
                return;

            Vector3 radarPos = __instance.referenceTransform != null
                ? __instance.referenceTransform.position
                : __instance.transform.position;

            ClutterEvaluation eval = RadarGuidanceState.EvaluateAirActor(radarPos, curr.actor, __instance.isMissile);
            long key = RadarGuidanceState.MakeLockingRadarKey(__instance);

            if (initialAcquire)
            {
                if (eval.Rejected)
                {
                    RadarGuidanceState.ClearCoast(key);
                    __instance.Unlock(false);
                    __result = false;
                }
                else
                {
                    RadarGuidanceState.ClearCoast(key);
                }
                return;
            }

            if (RadarGuidanceState.UpdateCoastAndShouldDrop(key, eval))
            {
                __instance.Unlock(false);
                __result = false;
            }
        }
    }

    /// <summary>
    /// Configures active-radar AAMs on launch with true no-IFF active seekers:
    /// detects both teams (Radar.DetectionTeams.Both) and disables stock team-only IFF
    /// (RadarReacquireModes.ClosestAny). Safe deconfliction relies on the shooter's
    /// mid-course 4D range-Doppler gate rather than a fictional missile IFF interrogator.
    /// </summary>
    [HarmonyPatch(typeof(Missile), nameof(Missile.Fire))]
    internal static class Patch_Missile_Fire
    {
        static void Postfix(Missile __instance)
        {
            if (Main.Instance == null || __instance == null || !__instance.isLocal)
                return;

            if (!RadarGuidanceState.IsActiveRadarAam(__instance))
                return;

            __instance.aamSearchRadar.teamsToDetect = Radar.DetectionTeams.Both;
            __instance.radarReacquireMode = Missile.RadarReacquireModes.ClosestAny;
            ModernBvrDatalink.AttachOnFire(__instance);
        }
    }

    [HarmonyPatch(typeof(Missile), nameof(Missile.QL_ResumeMissile))]
    internal static class Patch_Malice_Resume
    {
        private static void Postfix(Missile __instance)
        {
            if (Main.Instance != null && __instance.isLocal && __instance.fired &&
                PulseDopplerPhysics.ClassifyModernBvrAam(__instance.name) == ModernAamClass.Aim424)
                ModernBvrDatalink.AttachOnFire(__instance);
        }
    }

    /// <summary>
    /// Attaches unified collimated HUD two-way datalink telemetry to HUDWeaponInfo across all
    /// aircraft (tracks airborne AIM-120D, AIM-260A, and AIM-424 flights together).
    /// </summary>
    [HarmonyPatch(typeof(HUDWeaponInfo), "Awake")]
    internal static class Patch_HUDWeaponInfo_Awake
    {
        static void Postfix(HUDWeaponInfo __instance)
        {
            if (Main.Instance == null || __instance == null)
                return;

            if (__instance.GetComponent<ModernBvrHudTelemetry>() == null)
                __instance.gameObject.AddComponent<ModernBvrHudTelemetry>();
        }
    }

    /// <summary>
    /// Replaces stock 3D-only pitbull/reacquire target selection on active-radar AAMs with a
    /// 4D range + radial-Doppler + 3D-velocity correlation gate (or strongest radar return in
    /// maddog mode) without team IFF filtering. Invokes FilterRadarReacquire and LockingRadar.GetLock
    /// cleanly so clutter filters and observational flight recorders continue working identically.
    /// </summary>
    [HarmonyPatch(typeof(Missile), "TryReacquireRadarTarget", new[] { typeof(bool) })]
    internal static class Patch_Missile_TryReacquireRadarTarget
    {
        static bool Prefix(Missile __instance, bool maddog)
        {
            if (Main.Instance == null || __instance == null || !__instance.isLocal)
                return true;

            if (!RadarGuidanceState.IsActiveRadarAam(__instance))
                return true;

            Radar search = __instance.aamSearchRadar;
            LockingRadar locking = __instance.lockingRadar;
            if (search == null || !search.radarEnabled || !search.enabled || locking == null)
                return false;

            Vector3 seekerPos = __instance.transform.position;
            Vector3 estPos = __instance.estTargetPos;
            Vector3 estVel = __instance.estTargetVel;

            Vector3 forward = Vector3.RotateTowards(
                __instance.transform.forward,
                estPos - seekerPos,
                Mathf.Deg2Rad * __instance.aamSearchFov * 0.5f,
                0.0f);
            if (forward.sqrMagnitude > 1e-6f)
                search.transform.rotation = Quaternion.LookRotation(forward);

            bool hasDatalink = RadarGuidanceState.MissileDatalinkTscRef(__instance) != null;
            float bestScore = float.MaxValue;
            Actor bestActor = null;
            Radar.DetectedUnit bestUnit = default(Radar.DetectedUnit);
            bool hasBestUnit = false;

            List<Actor> detected = search.detectedActors;
            var flight = !maddog && detected.Count != 0 ? __instance.GetComponent<ModernBvrFlight>() : null;
            bool measured = flight && flight.IsMalice;
            for (int i = 0; i < detected.Count; i++)
            {
                Actor cand = detected[i];
                if (cand == null)
                    continue;

                bool passedFilter = (bool)RadarGuidanceState.MissileFilterReacquireMethod.Invoke(
                    __instance,
                    new object[] { cand });
                if (!passedFilter)
                    continue;

                if (!search.detectedUnits.TryGetValue(cand, out Radar.DetectedUnit du))
                    continue;

                // The Malice's uncertain-range filter and this scorer must use
                // the same radar return, including any measurement error.
                Vector3 candVel = measured || du.detectedVelocity.sqrMagnitude > 1e-3f ? du.detectedVelocity : cand.velocity;
                float score;
                if (!PulseDopplerPhysics.ScoreActiveSeekerCandidate(
                        seekerPos,
                        estPos,
                        estVel,
                        __instance.aamSearchMaxError,
                        maddog,
                        hasDatalink,
                        measured ? du.estimatedPosition : cand.position,
                        candVel,
                        du.returnSignal,
                        out score))
                {
                    continue;
                }

                if (score < bestScore)
                {
                    bestScore = score;
                    bestActor = cand;
                    bestUnit = du;
                    hasBestUnit = true;
                }
            }

            if (hasBestUnit && bestActor != null && locking.GetLock(bestUnit))
            {
                RadarLockData currentLock = locking.currentLock;
                Debug.Log(__instance.gameObject.name + " acquired radar target: " + bestActor.DebugName());
                RadarGuidanceState.ReportFriendlyLock(__instance, bestActor, maddog ? "maddog" : "in 4D gate");

                __instance.fireMaddog = false;
                RadarGuidanceState.MissileRadarLockRef(__instance) = currentLock;
                RadarGuidanceState.MissileActiveRef(__instance) = true;
                RadarGuidanceState.MissileStartedRadarLookRef(__instance) = false;
                if (RadarGuidanceState.MissileDatalinkTscRef(__instance) != null)
                {
                    Debug.Log(" - Disabling datalink");
                    RadarGuidanceState.MissileDatalinkTscRef(__instance) = null;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Prevents active/pitbull/maddog radar AAMs from snapping onto themselves, their launching
    /// jet during rail separation, parked aircraft on airfields/carrier decks, or targets deep
    /// inside look-down clutter.
    /// </summary>
    [HarmonyPatch(typeof(Missile), "FilterRadarReacquire")]
    internal static class Patch_Missile_FilterRadarReacquire
    {
        static void Postfix(Missile __instance, Actor t, ref bool __result)
        {
            if (Main.Instance == null || !__result || t == null)
                return;

            if (!RadarGuidanceState.IsAirToAirRadarMissile(__instance))
                return;

            if (t == __instance.actor)
            {
                __result = false;
                return;
            }

            if (t == __instance.launchedByActor &&
                (Time.time - __instance.timeFired) < PulseDopplerPhysics.SeekerRailSafetySeconds)
            {
                __result = false;
                return;
            }

            if (t.role != Actor.Roles.Air)
                return;

            ClutterEvaluation eval = RadarGuidanceState.EvaluateAirActor(
                __instance.transform.position,
                t,
                true);

            if (eval.Rejected)
                __result = false;
        }
    }

    /// <summary>
    /// Tightens STT range gate on modern AESA (freqHop) radars and active-radar AAM seekers
    /// when tracking high-radial-speed targets, rejecting zero-Doppler chaff clouds outside the notch.
    /// </summary>
    [HarmonyPatch(typeof(LockingRadar), "get_rangeGate")]
    internal static class Patch_LockingRadar_RangeGate
    {
        static void Postfix(LockingRadar __instance, ref float __result)
        {
            if (Main.Instance == null || __instance == null)
                return;

            if (!RadarGuidanceState.IsAesaOrActiveSeekerLock(__instance))
                return;

            float radial = RadarGuidanceState.ComputeLockedTargetRadialSpeed(__instance);
            __result *= PulseDopplerPhysics.ComputeAesaGateScale(true, radial, false);
        }
    }

    /// <summary>
    /// Tightens STT Doppler velocity gate on modern AESA (freqHop) radars and active-radar AAM
    /// seekers against high-radial-speed targets so straight-line chaff spam fails while genuine
    /// beaming/notching + chaff remains effective.
    /// </summary>
    [HarmonyPatch(typeof(LockingRadar), "get_currSpeedGate")]
    internal static class Patch_LockingRadar_CurrSpeedGate
    {
        static void Postfix(LockingRadar __instance, ref float __result)
        {
            if (Main.Instance == null || __instance == null)
                return;

            if (!RadarGuidanceState.IsAesaOrActiveSeekerLock(__instance))
                return;

            float radial = RadarGuidanceState.ComputeLockedTargetRadialSpeed(__instance);
            __result *= PulseDopplerPhysics.ComputeAesaGateScale(true, radial, true);
        }
    }

    /// <summary>
    /// Prevents radar-guided AAM launchers (AIM-120, AIM-7, AIM-54, AIM-260) from gaining
    /// TSD/Link-16 datalink launch authority against parked or taxiing aircraft on the ground.
    /// </summary>
    [HarmonyPatch(typeof(HPEquipRadarML), "IsTSCTargetValid")]
    internal static class Patch_HPEquipRadarML_IsTSCTargetValid
    {
        static void Postfix(HPEquipRadarML __instance, ref bool __result)
        {
            if (Main.Instance == null || !__result || __instance == null)
                return;

            WeaponManager wm = __instance.weaponManager;
            if (wm == null || wm.tsc == null)
                return;

            Actor sel = wm.tsc.GetCurrentSelectionActor();
            if (sel == null || sel.role != Actor.Roles.Air)
                return;

            if (RadarGuidanceState.IsBlockedForAamDatalink(sel))
                __result = false;
        }
    }
}
