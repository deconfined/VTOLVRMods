using System;
using System.Collections.Generic;
using UnityEngine;

namespace A10RealismMod
{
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
    /// Restores original prefab values cleanly on UnLoad().
    /// </summary>
    internal static class A10EnginePatch
    {
        private const float TargetMaxThrustKn = 58.0f;
        private const float TargetSpoolRate = 1.25f;
        private const float TargetRootSimpleDrag = 0.145f;

        private struct EngineBackup
        {
            public ModuleEngine Engine;
            public float MaxThrust;
            public float SpoolRate;
            public bool UseSpeedCurve;
            public SOCurve SpeedCurve;
            public bool UseAtmosCurve;
            public SOCurve AtmosCurve;
        }

        private static bool applied;
        private static SOCurve tf34SpeedCurve;
        private static SOCurve tf34AtmosCurve;
        private static readonly List<EngineBackup> EngineBackups = new List<EngineBackup>();
        private static SimpleDrag patchedRootDrag;
        private static float originalRootDrag;
        private static AutoPilot patchedAutoPilot;
        private static List<ModuleEngine> originalAutoPilotEngines;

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
            if (applied || a10 == null || a10.vehiclePrefab == null)
                return;

            GameObject prefab = a10.vehiclePrefab;
            ModuleEngine[] engines = prefab.GetComponentsInChildren<ModuleEngine>(true);
            if (engines == null || engines.Length == 0)
            {
                Main.LogWarn("A10EnginePatch: no ModuleEngine components found on A-10D prefab.");
                return;
            }

            EnsureCurvesCreated();

            EngineBackups.Clear();
            List<ModuleEngine> ownEngines = new List<ModuleEngine>();
            for (int i = 0; i < engines.Length; i++)
            {
                ModuleEngine eng = engines[i];
                if (eng == null) continue;

                EngineBackups.Add(new EngineBackup
                {
                    Engine = eng,
                    MaxThrust = eng.maxThrust,
                    SpoolRate = eng.spoolRate,
                    UseSpeedCurve = eng.useSpeedCurve,
                    SpeedCurve = eng.speedCurve,
                    UseAtmosCurve = eng.useAtmosCurve,
                    AtmosCurve = eng.atmosCurve
                });

                eng.maxThrust = TargetMaxThrustKn;
                eng.spoolRate = TargetSpoolRate;
                eng.useSpeedCurve = true;
                eng.speedCurve = tf34SpeedCurve;
                eng.useAtmosCurve = true;
                eng.atmosCurve = tf34AtmosCurve;

                ownEngines.Add(eng);
            }

            // Refine root fuselage SimpleDrag (cloned from pre-v1.13 F/A-26B at 0.150)
            SimpleDrag rootDrag = prefab.GetComponent<SimpleDrag>();
            if (rootDrag != null)
            {
                patchedRootDrag = rootDrag;
                originalRootDrag = rootDrag.area;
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
                    patchedAutoPilot = ap;
                    originalAutoPilotEngines = ap.engines != null
                        ? new List<ModuleEngine>(ap.engines)
                        : null;
                    ap.engines = new List<ModuleEngine>(ownEngines);
                    Main.Log("A10EnginePatch: repaired AutoPilot.engines (" + ownEngines.Count + " A-10D engines bound).");
                }
            }

            applied = true;
            Main.Log(
                "A10EnginePatch: applied TF34-100+ propulsion upgrade to " + ownEngines.Count +
                " engines (maxThrust=" + TargetMaxThrustKn.ToString("F1") + " kN each, spoolRate=" +
                TargetSpoolRate.ToString("F2") + ", high-bypass speedCurve, rootSimpleDrag=" +
                TargetRootSimpleDrag.ToString("F3") + ").");
        }

        public static void Cleanup()
        {
            for (int i = 0; i < EngineBackups.Count; i++)
            {
                EngineBackup b = EngineBackups[i];
                if (b.Engine == null) continue;
                b.Engine.maxThrust = b.MaxThrust;
                b.Engine.spoolRate = b.SpoolRate;
                b.Engine.useSpeedCurve = b.UseSpeedCurve;
                b.Engine.speedCurve = b.SpeedCurve;
                b.Engine.useAtmosCurve = b.UseAtmosCurve;
                b.Engine.atmosCurve = b.AtmosCurve;
            }
            EngineBackups.Clear();

            if (patchedRootDrag != null)
            {
                patchedRootDrag.area = originalRootDrag;
                patchedRootDrag = null;
            }

            if (patchedAutoPilot != null)
            {
                patchedAutoPilot.engines = originalAutoPilotEngines;
                patchedAutoPilot = null;
                originalAutoPilotEngines = null;
            }

            if (tf34SpeedCurve != null)
            {
                UnityEngine.Object.Destroy(tf34SpeedCurve);
                tf34SpeedCurve = null;
            }

            if (tf34AtmosCurve != null)
            {
                UnityEngine.Object.Destroy(tf34AtmosCurve);
                tf34AtmosCurve = null;
            }

            applied = false;
        }
    }
}
