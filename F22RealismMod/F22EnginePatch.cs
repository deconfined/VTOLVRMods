using System;
using System.Collections.Generic;
using UnityEngine;

namespace F22RealismMod
{
    // Unity remaps these component references when it clones the prefab, including
    // inactive aircraft. Each engine keeps its own originals even if reordered.
    internal sealed class F22EngineState : MonoBehaviour
    {
        public F22EnginePatch.EngineBackup[] Engines;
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
    /// Authentic Pratt &amp; Whitney F119-PW-100 supercruise propulsion upgrade for the F-22A Raptor mod (3496539010):
    /// - Fixes the stock mod's MIL/AB thrust split (was 154.2 kN with abThrustMult=1.0096 and AB detent at 0.74,
    ///   starving MIL power to 114 kN per engine while giving &lt;1% AB boost at 3x fuel burn):
    ///   sets maxThrust=175.0 kN and abThrustMult=1.12 (SL static MIL=259 kN / AB=392 kN, 1.51x AB/MIL ratio vs
    ///   real F119's 1.50x).
    /// - Refines area-ruled internal-bay fuselage SimpleDrag from pre-v1.13 0.140 to 0.092 (sleeker than v1.13
    ///   F/A-26B's 0.110; external drop tanks still add full equipDrag and realistically limit low/mid-alt supercruise).
    /// - Replaces the generic TurbofanVelocityCurve / TurbofanAtmosCurve with F119-PW-100 supersonic inlet curves:
    ///   clean MIL supercruise (Mach 1.56 @ 20k ft, Mach 1.74 @ 30k ft, Mach 1.87-1.91 @ 40k ft, Mach 1.78-1.90 @ 50k ft)
    ///   with realistic high-Mach inlet/thermal roll-off capping Full AB right around Mach 2.22-2.27.
    /// - Upgrades FADEC spool responsiveness (spoolRate 0.60 -> 1.15) and repairs the prefab's dangling
    ///   AutoPilot.engines references (leftover AV-42C Kes engines -> F-22A F119 engines).
    /// Restores owned values on the prefab and its instances on replacement or unload.
    /// </summary>
    internal static class F22EnginePatch
    {
        private const float TargetMaxThrustKn = 175.0f;
        private const float TargetAbThrustMult = 1.12f;
        private const float TargetSpoolRate = 1.15f;
        private const float TargetRootSimpleDrag = 0.092f;

        [Serializable]
        internal struct EngineBackup
        {
            public ModuleEngine Engine;
            public float MaxThrust;
            public float AbThrustMult;
            public float SpoolRate;
            public bool UseSpeedCurve;
            public SOCurve SpeedCurve;
            public bool UseAtmosCurve;
            public SOCurve AtmosCurve;
        }

        private static GameObject patchedPrefab;
        private static SOCurve f119SpeedCurve;
        private static SOCurve f119AtmosCurve;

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
            if (f119SpeedCurve == null)
            {
                f119SpeedCurve = ScriptableObject.CreateInstance<SOCurve>();
                f119SpeedCurve.name = "F22_F119_SupercruiseSpeedCurve";
                f119SpeedCurve.hideFlags = HideFlags.HideAndDontSave;
                // x = airspeed (m/s): strong transonic punch (340-455 m/s) to break VTOL VR's M 1.43 wave-drag wall dry,
                // tapering cleanly past 535-690 m/s to cap MIL ~M 1.75-1.90 and Full AB ~M 2.25.
                f119SpeedCurve.curve = BuildLinearCurve(
                    new float[] { 0f, 200f, 340f, 455f, 535f, 630f, 690f, 800f },
                    new float[] { 1.00f, 1.12f, 1.46f, 1.62f, 1.32f, 1.16f, 0.72f, 0.05f });
            }

            if (f119AtmosCurve == null)
            {
                f119AtmosCurve = ScriptableObject.CreateInstance<SOCurve>();
                f119AtmosCurve.name = "F22_F119_SupercruiseAtmosCurve";
                f119AtmosCurve.hideFlags = HideFlags.HideAndDontSave;
                // Enables sustained 40,000-50,000 ft supercruise sanctuary.
                f119AtmosCurve.curve = BuildLinearCurve(
                    new float[] { 0.00f, 0.12f, 0.23f, 0.58f, 1.00f },
                    new float[] { 0.00f, 0.30f, 0.45f, 0.79f, 1.00f });
            }
        }

        public static void EnsureApplied(PlayerVehicle f22)
        {
            if (f22 == null || f22.vehiclePrefab == null || f22.vehiclePrefab == patchedPrefab)
                return;

            Cleanup();
            GameObject prefab = f22.vehiclePrefab;
            ModuleEngine[] engines = prefab.GetComponentsInChildren<ModuleEngine>(true);
            if (engines == null || engines.Length == 0)
            {
                Main.LogWarn("F22EnginePatch: no ModuleEngine components found on F-22A prefab.");
                return;
            }

            EnsureCurvesCreated();

            F22EngineState state = prefab.AddComponent<F22EngineState>();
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
                    AbThrustMult = eng.abThrustMult,
                    SpoolRate = eng.spoolRate,
                    UseSpeedCurve = eng.useSpeedCurve,
                    SpeedCurve = eng.speedCurve,
                    UseAtmosCurve = eng.useAtmosCurve,
                    AtmosCurve = eng.atmosCurve
                };

                eng.maxThrust = TargetMaxThrustKn;
                eng.abThrustMult = TargetAbThrustMult;
                eng.spoolRate = TargetSpoolRate;
                eng.useSpeedCurve = true;
                eng.speedCurve = f119SpeedCurve;
                eng.useAtmosCurve = true;
                eng.atmosCurve = f119AtmosCurve;

                ownEngines.Add(eng);
            }
            if (ownEngines.Count != state.Engines.Length)
                Array.Resize(ref state.Engines, ownEngines.Count);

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
                    Main.Log("F22EnginePatch: repaired AutoPilot.engines (" + ownEngines.Count + " F-22A F119 engines bound).");
                }
            }

            patchedPrefab = prefab;
            Main.Log(
                "F22EnginePatch: applied F119-PW-100 supercruise upgrade to " + ownEngines.Count +
                " engines (maxThrust=" + TargetMaxThrustKn.ToString("F1") + " kN, abMult=" +
                TargetAbThrustMult.ToString("F2") + ", spoolRate=" + TargetSpoolRate.ToString("F2") +
                ", rootSimpleDrag=" + TargetRootSimpleDrag.ToString("F3") + ").");
        }

        private static bool StillOwnsAutoPilotEngines(F22EngineState state)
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

        private static void Restore(F22EngineState state)
        {
            foreach (EngineBackup b in state.Engines)
            {
                ModuleEngine eng = b.Engine;
                if (eng == null) continue;
                if (eng.maxThrust == TargetMaxThrustKn) eng.maxThrust = b.MaxThrust;
                if (eng.abThrustMult == TargetAbThrustMult) eng.abThrustMult = b.AbThrustMult;
                if (eng.spoolRate == TargetSpoolRate) eng.spoolRate = b.SpoolRate;
                if (f119SpeedCurve != null && eng.speedCurve == f119SpeedCurve)
                {
                    eng.speedCurve = b.SpeedCurve;
                    if (eng.useSpeedCurve) eng.useSpeedCurve = b.UseSpeedCurve;
                }
                if (f119AtmosCurve != null && eng.atmosCurve == f119AtmosCurve)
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
            if (ReferenceEquals(patchedPrefab, null) && f119SpeedCurve == null && f119AtmosCurve == null)
                return;

            foreach (F22EngineState state in Resources.FindObjectsOfTypeAll<F22EngineState>())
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
            ReleaseCurve(f119SpeedCurve, engines);
            ReleaseCurve(f119AtmosCurve, engines);
            f119SpeedCurve = null;
            f119AtmosCurve = null;
        }
    }
}
