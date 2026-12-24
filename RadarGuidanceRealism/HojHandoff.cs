using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace RadarGuidanceRealism
{
    internal sealed class HojSearch
    {
        // A shot can enter HOJ after launch or resume there on quickload. Cache eligibility
        // on first use, without holding destroyed missiles or requiring either weapon mod.
        private static ConditionalWeakTable<Missile, HojSearch> flights;

        // The game's passive proximity check arms at three seconds. HOJ's synthetic point
        // is always 1 km ahead, so it is not a range measurement or a pitbull trigger.
        private const float SeparationSeconds = 3f;
        private float nextScan;
        internal bool Scanning => nextScan > 0f;

        internal bool Step(float age, float interval, bool hasBearing, bool lost, float signal)
        {
            if (!hasBearing || lost || !(signal > 0f) || age < SeparationSeconds)
            {
                nextScan = 0f;
                return false;
            }
            if (age < nextScan) return false;
            nextScan = age + interval;
            return true;
        }

        internal static HojSearch For(Missile m)
        {
            if (!m || !m.hojDog || !m.isLocal || !m.fired || m.missed || m.hasDetonated ||
                Main.Instance == null || !m.hojAntenna)
                return null;

            if (flights == null) flights = new ConditionalWeakTable<Missile, HojSearch>();
            if (!flights.TryGetValue(m, out var search))
            {
                search = RadarGuidanceState.IsActiveRadarAam(m) && PulseDopplerPhysics.SupportsEnhancedHoj(m.name)
                    ? new HojSearch() : null;
                flights.Add(m, search);
            }
            return search;
        }

        internal void Reset() => nextScan = 0f;
        internal static void Cleanup() => flights = null;
    }

    // BPU_FixedUpdate normally turns search off on every passive tick. Power cycling
    // clears the game's detected contacts and restarts its detection coroutine.
    [HarmonyPatch(typeof(Radar), "set_radarEnabled")]
    internal static class HojSearchPower
    {
        private static void Prefix(Radar __instance, ref bool value)
        {
            if (value || !__instance.isMissile || !__instance.radarEnabled || !__instance.myActor) return;
            var m = __instance.myActor.GetMissile();
            var search = HojSearch.For(m);
            if (search != null && search.Scanning && m.aamSearchRadar == __instance && !m.isPitbull &&
                m.radarLock == null && !m.lockingRadar.IsLocked() && m.isActiveAndEnabled &&
                __instance.isActiveAndEnabled && !__instance.destroyed && m.hojAntenna.avgHojSignal > 0f)
                value = true;
        }
    }

    [HarmonyPatch(typeof(Missile), "UpdateTargetData")]
    internal static class HojHandoff
    {
        private static readonly MethodInfo Acquire = AccessTools.DeclaredMethod(typeof(Missile), "TryRadarAcquireHOJTarget");

        private static void Prefix(Missile __instance, bool ___initiatedHojTravelDir, bool ___lostHOJ,
            ref float ___lostHojTimer, TacticalSituationController ___datalinkTSC)
        {
            var m = __instance;
            if (!m.hojDog || m.isPitbull || m.radarLock != null || m.fireMaddog || ___datalinkTSC) return;
            var search = HojSearch.For(m);
            if (search == null) return;

            var radar = m.aamSearchRadar;
            var antenna = m.hojAntenna;
            float signal = antenna && antenna.homingOnJam ? antenna.avgHojSignal : 0f;
            // The stock timer accumulates separate dropouts even after the signal returns.
            if (!___lostHOJ && signal > 0f) ___lostHojTimer = 0f;
            if (!radar || !radar.isActiveAndEnabled || radar.destroyed || m.lockingRadar.IsLocked()) return;
            if (!search.Step(Time.time - m.timeFired, radar.detectionDeltaTime,
                    ___initiatedHojTravelDir, ___lostHOJ, signal)) return;

            // Leave actual signal loss to the stock reacquisition branch. While receiving,
            // use its bearing filter and GetLock, never an actor lookup or a forced lock.
            if (!radar.radarEnabled) radar.radarEnabled = true;
            Acquire.Invoke(m, null);
        }

        private static void Postfix(Missile __instance, ref bool ___initiatedHojTravelDir, ref bool ___lostHOJ,
            ref float ___lostHojTimer, ref float ___autoHOJFailTimer)
        {
            var m = __instance;
            if (!m.hojDog || !m.isPitbull || m.radarLock == null || !m.radarLock.locked) return;
            var search = HojSearch.For(m);
            if (search == null) return;

            // A successful stock HOJ lock can leave passive steering and proximity checks
            // latched, and the lost-signal path can immediately restart the receiver.
            RadarGuidanceState.ReportFriendlyLock(m, m.radarLock.actor, "HOJ");
            search.Reset();
            m.hojDog = false;
            ___initiatedHojTravelDir = ___lostHOJ = false;
            ___lostHojTimer = ___autoHOJFailTimer = 0f;
            if (m.hojAntenna && m.hojAntenna.homingOnJam) m.hojAntenna.StopHOJProgram();
        }
    }
}
