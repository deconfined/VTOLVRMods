using System;
using System.Collections.Generic;
using UnityEngine;

namespace A10RealismMod
{
    // Unity remaps these component references when it clones the prefab, including
    // inactive aircraft. Each engine keeps its own originals even if reordered.
    internal sealed class A10EngineState : MonoBehaviour
    {
        public A10EnginePatch.EngineBackup[] Engines;
        public SimpleDrag RootDrag;
        public float OriginalRootDrag;
        public AutoPilot PatchedAutoPilot;
        public bool OriginalEnginesWereNull;
        public List<ModuleEngine> OriginalAutoPilotEngines;
        [NonSerialized] public List<ModuleEngine> InstalledAutoPilotEngines;

        private void Awake()
        {
            if (PatchedAutoPilot != null && InstalledAutoPilotEngines == null)
                InstalledAutoPilotEngines = PatchedAutoPilot.engines;
        }
    }

    /// <summary>
    /// VTOL-scaled TF34-GE-100+ propulsion upgrade for the A-10D Warthog (3421380376):
    /// - Scales twin TF34 static thrust from raw 40.32 kN to 58.0 kN per engine (116.0 kN total, ~1.44x VTOL VR norm)
    ///   while replacing the stock supersonic fighter TurbofanVelocityCurve with an authentic high-bypass (6.2:1)
    ///   subsonic TF34 thrust roll-off curve (strong 0-290 kt grunt, clean top-end taper capping clean SL Vmax ~398 kt
    ///   and heavy CAS loadout ~341 kt, well below Vne 450 kt).
    /// - Cuts exponential throttle spool lag (spoolRate 0.60 -> 1.25, 0->90% ~3.8 s -> ~1.8 s) for crisp CAS
    ///   go-arounds, valley pullouts, and GAU-8 recoil recovery.
    /// - Slightly refines root fuselage SimpleDrag (0.150 -> 0.145) and medium-altitude atmosCurve.
    /// - Repairs the A-10 prefab's dangling AutoPilot.engines references (leftover AV-42C Kes engines -> A-10 engines).
    /// Restores owned values on the prefab and its instances on replacement or unload.
    /// </summary>
    internal static class A10EnginePatch
    {
        private const float TargetMaxThrustKn = 58.0f;
        private const float TargetSpoolRate = 1.25f;
        private const float TargetRootSimpleDrag = 0.145f;

        [Serializable]
        internal struct EngineBackup
        {
            public ModuleEngine Engine;
            public float MaxThrust;
            public float SpoolRate;
            public bool UseSpeedCurve;
            public SOCurve SpeedCurve;
            public bool UseAtmosCurve;
            public SOCurve AtmosCurve;
        }

        private static GameObject patchedPrefab;
        private static SOCurve tf34SpeedCurve;
        private static SOCurve tf34AtmosCurve;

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

        private static void EnsureCurvesCreated()
        {
            if (tf34SpeedCurve == null)
            {
                tf34SpeedCurve = ScriptableObject.CreateInstance<SOCurve>();
                tf34SpeedCurve.name = "A10_TF34_HighBypassSpeedCurve";
                tf34SpeedCurve.hideFlags = HideFlags.HideAndDontSave;
                // x = airspeed (m/s): 0, 155 kt, 253 kt, 330 kt, 398 kt, 457 kt (near Vne), 544 kt
                tf34SpeedCurve.curve = BuildLinearCurve(
                    new float[] { 0f, 80f, 130f, 170f, 205f, 235f, 280f },
                    new float[] { 1.00f, 0.98f, 0.94f, 0.85f, 0.68f, 0.40f, 0.05f });
            }

            if (tf34AtmosCurve == null)
            {
                tf34AtmosCurve = ScriptableObject.CreateInstance<SOCurve>();
                tf34AtmosCurve.name = "A10_TF34_AtmosCurve";
                tf34AtmosCurve.hideFlags = HideFlags.HideAndDontSave;
                tf34AtmosCurve.curve = BuildLinearCurve(
                    new float[] { 0.0f, 0.2f, 0.6f, 1.0f },
                    new float[] { 0.00f, 0.42f, 0.82f, 1.00f });
            }
        }

        public static void EnsureApplied(PlayerVehicle a10)
        {
            if (a10 == null || a10.vehiclePrefab == null || a10.vehiclePrefab == patchedPrefab)
                return;

            Cleanup();
            GameObject prefab = a10.vehiclePrefab;
            ModuleEngine[] engines = prefab.GetComponentsInChildren<ModuleEngine>(true);
            if (engines == null || engines.Length == 0)
            {
                Main.LogWarn("A10EnginePatch: no ModuleEngine components found on A-10D prefab.");
                return;
            }

            EnsureCurvesCreated();

            A10EngineState state = prefab.AddComponent<A10EngineState>();
            state.Engines = new EngineBackup[engines.Length];
            List<ModuleEngine> ownEngines = new List<ModuleEngine>(engines.Length);
            for (int i = 0; i < engines.Length; i++)
            {
                ModuleEngine eng = engines[i];
                if (eng == null) continue;

                state.Engines[ownEngines.Count] = new EngineBackup
                {
                    Engine = eng,
                    MaxThrust = eng.maxThrust,
                    SpoolRate = eng.spoolRate,
                    UseSpeedCurve = eng.useSpeedCurve,
                    SpeedCurve = eng.speedCurve,
                    UseAtmosCurve = eng.useAtmosCurve,
                    AtmosCurve = eng.atmosCurve
                };

                eng.maxThrust = TargetMaxThrustKn;
                eng.spoolRate = TargetSpoolRate;
                eng.useSpeedCurve = true;
                eng.speedCurve = tf34SpeedCurve;
                eng.useAtmosCurve = true;
                eng.atmosCurve = tf34AtmosCurve;

                ownEngines.Add(eng);
            }
            if (ownEngines.Count != state.Engines.Length)
                Array.Resize(ref state.Engines, ownEngines.Count);

            // Refine root fuselage SimpleDrag (cloned from pre-v1.13 F/A-26B at 0.150)
            SimpleDrag rootDrag = prefab.GetComponent<SimpleDrag>();
            if (rootDrag != null)
            {
                state.RootDrag = rootDrag;
                state.OriginalRootDrag = rootDrag.area;
                rootDrag.area = TargetRootSimpleDrag;
            }

            // Repair AutoPilot.engines pointing to leftover AV-42C Kes engines outside this prefab
            AutoPilot ap = prefab.GetComponent<AutoPilot>();
            if (ap != null && ownEngines.Count > 0)
            {
                bool hasForeignOrNull = ap.engines == null || ap.engines.Count != ownEngines.Count;
                if (!hasForeignOrNull)
                {
                    for (int i = 0; i < ap.engines.Count; i++)
                    {
                        ModuleEngine e = ap.engines[i];
                        if (e == null || e.transform.root != prefab.transform)
                        {
                            hasForeignOrNull = true;
                            break;
                        }
                    }
                }

                if (hasForeignOrNull)
                {
                    state.PatchedAutoPilot = ap;
                    state.OriginalEnginesWereNull = ap.engines == null;
                    state.OriginalAutoPilotEngines = ap.engines;
                    state.InstalledAutoPilotEngines = ownEngines;
                    ap.engines = ownEngines;
                    Main.Log("A10EnginePatch: repaired AutoPilot.engines (" + ownEngines.Count + " A-10D engines bound).");
                }
            }

            patchedPrefab = prefab;
            Main.Log(
                "A10EnginePatch: applied TF34-100+ propulsion upgrade to " + ownEngines.Count +
                " engines (maxThrust=" + TargetMaxThrustKn.ToString("F1") + " kN each, spoolRate=" +
                TargetSpoolRate.ToString("F2") + ", high-bypass speedCurve, rootSimpleDrag=" +
                TargetRootSimpleDrag.ToString("F3") + ").");
        }

        private static bool StillOwnsAutoPilotEngines(A10EngineState state)
        {
            if (state.PatchedAutoPilot == null) return false;
            List<ModuleEngine> current = state.PatchedAutoPilot.engines;
            if (current == null || current.Count != state.Engines.Length) return false;
            // An inactive clone may not have run Awake yet. Check the contents too,
            // since another mod can edit the installed list in place.
            if (state.InstalledAutoPilotEngines != null && current != state.InstalledAutoPilotEngines)
                return false;
            for (int i = 0; i < current.Count; i++)
                if (current[i] != state.Engines[i].Engine) return false;
            return true;
        }

        private static void Restore(A10EngineState state)
        {
            foreach (EngineBackup b in state.Engines)
            {
                ModuleEngine eng = b.Engine;
                if (eng == null) continue;
                if (eng.maxThrust == TargetMaxThrustKn) eng.maxThrust = b.MaxThrust;
                if (eng.spoolRate == TargetSpoolRate) eng.spoolRate = b.SpoolRate;
                if (tf34SpeedCurve != null && eng.speedCurve == tf34SpeedCurve)
                {
                    eng.speedCurve = b.SpeedCurve;
                    if (eng.useSpeedCurve) eng.useSpeedCurve = b.UseSpeedCurve;
                }
                if (tf34AtmosCurve != null && eng.atmosCurve == tf34AtmosCurve)
                {
                    eng.atmosCurve = b.AtmosCurve;
                    if (eng.useAtmosCurve) eng.useAtmosCurve = b.UseAtmosCurve;
                }
            }

            if (state.RootDrag != null && state.RootDrag.area == TargetRootSimpleDrag)
                state.RootDrag.area = state.OriginalRootDrag;
            if (StillOwnsAutoPilotEngines(state))
                state.PatchedAutoPilot.engines = state.OriginalEnginesWereNull ? null : state.OriginalAutoPilotEngines;
        }

        private static void ReleaseCurve(SOCurve curve, ModuleEngine[] engines)
        {
            if (curve == null) return;
            foreach (ModuleEngine eng in engines)
            {
                if (eng != null && (eng.speedCurve == curve || eng.atmosCurve == curve))
                {
                    // A separately cloned child or another consumer still uses it.
                    // Let Unity reclaim it once the last reference goes away.
                    curve.hideFlags &= ~HideFlags.DontUnloadUnusedAsset;
                    return;
                }
            }
            UnityEngine.Object.Destroy(curve);
        }

        public static void Cleanup()
        {
            if (ReferenceEquals(patchedPrefab, null) && tf34SpeedCurve == null && tf34AtmosCurve == null)
                return;

            foreach (A10EngineState state in Resources.FindObjectsOfTypeAll<A10EngineState>())
            {
                if (state == null || state.Engines == null) continue;
                Restore(state);
                // Destroy is deferred. Don't pass rollback data on to a same-frame clone.
                state.Engines = null;
                state.RootDrag = null;
                state.PatchedAutoPilot = null;
                state.OriginalAutoPilotEngines = null;
                UnityEngine.Object.Destroy(state);
            }
            patchedPrefab = null;

            ModuleEngine[] engines = Resources.FindObjectsOfTypeAll<ModuleEngine>();
            ReleaseCurve(tf34SpeedCurve, engines);
            ReleaseCurve(tf34AtmosCurve, engines);
            tf34SpeedCurve = null;
            tf34AtmosCurve = null;
        }
    }
}
