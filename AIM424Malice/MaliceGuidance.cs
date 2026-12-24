using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using TSC = TacticalSituationController;

namespace AIM424Malice
{
    // The TSC can display Known for 30 seconds. That is not the age of a
    // usable range fix. A forwarded bearing is still a bearing.
    [Serializable]
    internal struct MaliceTrack
    {
        [SerializeField] private int index;
        [SerializeField] private bool measured;
        [SerializeField] internal bool Degraded;

        // True means coast the last measured solution instead of accepting a
        // poorer replacement. Never coast one assignment onto another.
        internal bool Observe(int track, TSC.TargetStates state, TSC.DataSources source, float age, float confidence)
        {
            if (track != index || state == TSC.TargetStates.Lost) measured = false;
            index = track;
            bool ranged = source == TSC.DataSources.Radar || source == TSC.DataSources.Optical ||
                          source == TSC.DataSources.GPS;
            Degraded = !(ranged && state == TSC.TargetStates.Known && age <= 3f && confidence >= .65f);
            if (!Degraded) measured = true;
            return measured && Degraded;
        }
    }

    [HarmonyPatch(typeof(Missile), "UpdateTargetData")]
    internal static class MaliceGuidance
    {
        private static readonly MethodInfo Acquire = AccessTools.DeclaredMethod(typeof(Missile), "TryReacquireRadarTarget");
        private static readonly object[] AssignedSearch = { false };
        private static readonly AccessTools.FieldRef<Missile, Vector3> EstimateVelocity =
            AccessTools.FieldRefAccess<Missile, Vector3>("<estTargetVel>k__BackingField");

        private static bool Prefix(Missile __instance, TSC ___datalinkTSC, bool ___allowReacquire,
            bool ___initiatedHojTravelDir, ref Vector3 ____etp, ref Vector3 ___estTargetAccel, ref float ___lastTargetDistance)
        {
            var m = __instance;
            var motor = MaliceMotor.LocalFlight(m);
            if (!motor) return true;
            if (m.radarLock != null || m.fireMaddog || m.hojDog || ___initiatedHojTravelDir)
            {
                motor.Track = default;
                MaliceFlight.SetSearch(m, false);
                return true;
            }
            if (!___datalinkTSC) return true; // Native INS, including a disconnected link.

            var info = ___datalinkTSC.GetActorInfo(m.datalinkTscIdx);
            var state = info == null ? TSC.TargetStates.Lost : ___datalinkTSC.GetTargetState(info);
            bool coast = motor.Track.Observe(m.datalinkTscIdx, state, info?.bestSource ?? TSC.DataSources.RWR,
                info?.dataAge ?? float.PositiveInfinity, info?.confidence ?? 0f);
            MaliceFlight.SetSearch(m, motor.Track.Degraded);
            if (!coast) return true;

            // Only replace the native datalink copy. A weak update must not zero
            // the previous velocity or pull the missile onto an invented range.
            // The native estimate moves with floating-origin shifts and quickloads.
            ____etp += m.estTargetVel * Time.fixedDeltaTime;
            ___estTargetAccel = Vector3.zero;
            ___lastTargetDistance = Vector3.Distance(m.transform.position, ____etp);
            var search = m.aamSearchRadar;
            if (___allowReacquire && search.radarEnabled && Time.time - m.timeFired > .2f &&
                ___lastTargetDistance < m.pitbullRange)
            {
                search.rotationRange = search.sweepFov = m.pitbullFov;
                // Invoke the same patched entry point as stock, including optional
                // correlation, clutter rejection, GetLock and recorder hooks.
                Acquire.Invoke(m, AssignedSearch);
            }
            return false;
        }

        // SteerToTarget reads the navigation mode immediately after this method,
        // so the final approach takes precedence over any FixedUpdate loft tuning.
        [HarmonyPriority(Priority.Last)]
        [HarmonyAfter("deconfined.radarguidancerealism")]
        private static void Postfix(Missile __instance, bool ___initiatedHojTravelDir,
            ref Vector3 ____etp, ref Vector3 ___estTargetAccel, ref float ___lastTargetDistance)
        {
            var m = __instance;
            var motor = MaliceMotor.LocalFlight(m);
            if (!motor) return;
            bool locked = m.isPitbull && m.radarLock != null && m.radarLock.locked;
            if (locked && m.navMode != Missile.NavModes.Proportional)
            {
                // Acquisition occurs *after* the native datalink update. Use the
                // accepted radar measurement, not the stale cue, on this tick too.
                ____etp = m.radarLock.position;
                EstimateVelocity(m) = m.radarLock.velocity;
                ___estTargetAccel = Vector3.zero;
                ___lastTargetDistance = Vector3.Distance(m.transform.position, ____etp);
                motor.Track = default;
                MaliceFlight.SetSearch(m, false);
            }
            bool passive = m.hojDog || ___initiatedHojTravelDir || m.fireMaddog;
            MaliceFlight.Approach(m, ___lastTargetDistance, locked, !passive && (locked || m.hasTarget));
        }
    }

    // The wider distance tolerance is for range uncertainty, not maddog. Both
    // stock and Radar Guidance Realism call this filter before requesting a lock.
    [HarmonyPatch(typeof(Missile), "FilterRadarReacquire")]
    internal static class MaliceReturnGate
    {
        private static void Postfix(Missile __instance, Actor t, ref bool __result)
        {
            var m = __instance;
            if (!__result || m.fireMaddog || m.hojDog) return;
            var motor = MaliceMotor.LocalFlight(m);
            if (!motor || !motor.Track.Degraded) return;
            var search = m.aamSearchRadar;
            __result = search.detectedUnits.TryGetValue(t, out var unit) && unit.age <= search.detectionPersistanceTime &&
                MaliceFlight.Correlates(m.transform.position, m.estTargetPos, m.estTargetVel,
                    unit.estimatedPosition, unit.detectedVelocity, m.lockingRadar.maxRange);
        }
    }

    // Native TargetInProxyRange only intersects two predictions. Use the game's
    // actor grid strictly as a veto here, never as a guidance or seeker input.
    [HarmonyPatch(typeof(Missile), "TargetInProxyRange")]
    internal static class MaliceProximity
    {
        private static readonly List<Actor> Nearby = new List<Actor>(8);

        private static void Postfix(Missile __instance, ref bool __result)
        {
            if (!__result || !MaliceMotor.LocalFlight(__instance)) return;
            var m = __instance;
            var origin = m.transform.position;
            var velocity = m.rb.velocity;
            float radius = m.proxyDetonateRange;
            // Match the stock four-radius broad phase, then require an actual
            // close pass during this physics step, on either team.
            Actor.GetActorsInRadius(origin, 4f * radius, m.actor.team, TeamOptions.BothTeams, Nearby, true, true);
            __result = false;
            foreach (var actor in Nearby)
            {
                if (actor == m.actor || actor == m.launchedByActor || actor.parentActor ||
                    (actor.role != Actor.Roles.Air && actor.role != Actor.Roles.Missile)) continue;
                if (!MaliceFlight.ClosePass(actor.position - origin, actor.velocity - velocity, Time.fixedDeltaTime, radius)) continue;
                __result = true;
                break;
            }
            Nearby.Clear();
        }
    }
}
