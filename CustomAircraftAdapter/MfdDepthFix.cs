using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace CustomAircraftAdapter
{
    /// <summary>
    /// Fixes RADAR MFD / IRST / TSD symbology flickering caused by:
    /// 1. Stray positive +Z offsets (+0.0046 to +0.1000) in VTOL VR's stock MFDRadarDisplay
    ///    prefab (cloned into F-22A and F-16, and also present on vanilla F/A-26B / T-55),
    ///    which push B-Scope gridlines, PPI range/bound lines, scan/hardlock lines, and
    ///    elevation/FOV/lock text behind the z = 0 MFD canvas plane toward the opaque 3D backing.
    /// 2. Tight/tilted opaque 3D MFD housing meshes behind MFDMask on custom aircraft
    ///    (F-16 L_MFD/R_MFD tilted down to +0.18 mm clearance at the bottom edge; F-22A
    ///    L_MFD/C_MFD at +0.95 mm vs vanilla F/A-26B's +1.90 mm).
    /// 3. Stray positive +Z offsets on F-22A's TSDPage (up to +0.50 mm behind MFDMask).
    /// </summary>
    internal static class MfdDepthFix
    {
        private const float MfdMaskForwardNudgeMeters = 0.0015f; // 1.5 mm toward pilot (well inside 7-12 mm bezels)
        private static readonly HashSet<int> RepairedVehicleIds = new HashSet<int>();
        private static readonly HashSet<int> FlattenedRadarUiIds = new HashSet<int>();

        /// <summary>
        /// Repairs MFD screen clearance and flattens stray +Z offsets on an external aircraft prefab.
        /// Idempotent per prefab instance ID.
        /// </summary>
        public static void RepairExternalVehicleMfds(GameObject vehicleRoot, string vehicleName)
        {
            if (vehicleRoot == null)
                return;

            int rootId = vehicleRoot.GetInstanceID();
            if (!RepairedVehicleIds.Add(rootId))
                return;

            int nudgedMasks = 0;
            int flattenedNodes = 0;

            try
            {
                // 1. Nudge main MFD masks cleanly away from custom opaque 3D backing meshes
                //    (F-16's tilted L_MFD/R_MFD and F-22A's tight L_MFD/C_MFD/R_MFD).
                MFD[] mfds = vehicleRoot.GetComponentsInChildren<MFD>(true);
                for (int i = 0; i < mfds.Length; i++)
                {
                    MFD mfd = mfds[i];
                    if (mfd == null) continue;

                    string mfdName = mfd.gameObject.name ?? string.Empty;
                    if (mfdName.IndexOf("mini", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;

                    Transform maskTf = mfd.transform.Find("MFDMask");
                    if (maskTf == null) continue;

                    // In MFDMask local space, +Z points INTO the screen (away from pilot).
                    // Moving along -(maskTf.localRotation * Vector3.forward) pulls it cleanly
                    // toward the pilot regardless of parent rotation/scale.
                    Vector3 outDirInMfd = -(maskTf.localRotation * Vector3.forward);
                    float metersPerLocalUnit = mfd.transform.TransformVector(outDirInMfd).magnitude;
                    if (metersPerLocalUnit > 1e-4f)
                    {
                        float localDelta = MfdMaskForwardNudgeMeters / metersPerLocalUnit;
                        maskTf.localPosition += outDirInMfd * localDelta;
                        nudgedMasks++;
                    }
                }

                // 2. Flatten stray positive +Z offsets on radar, IRST, and TSD MFD pages.
                MFDPage[] pages = vehicleRoot.GetComponentsInChildren<MFDPage>(true);
                for (int i = 0; i < pages.Length; i++)
                {
                    MFDPage page = pages[i];
                    if (page == null) continue;

                    string pn = page.pageName ?? string.Empty;
                    if (string.Equals(pn, "radar", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(pn, "irst", StringComparison.OrdinalIgnoreCase))
                    {
                        flattenedNodes += FlattenPositiveZHierarchy(page.transform);
                    }
                    else if (string.Equals(pn, "tsdPage", StringComparison.OrdinalIgnoreCase))
                    {
                        flattenedNodes += FlattenPositiveZHierarchy(page.transform);
                        RepairTsdOverlayOffsets(page.transform);
                    }
                }

                if (nudgedMasks > 0 || flattenedNodes > 0)
                {
                    Main.Log("Applied MFD depth/Z-fighting fix on " + vehicleName +
                             " (nudgedMasks=" + nudgedMasks + ", flattenedPosZ=" + flattenedNodes + ").");
                }
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error applying MFD depth fix on " + vehicleName + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Flattens positive localPosition.z values (&gt; 0.0001) on UI descendants whose Z axis
        /// aligns with the screen normal, preventing radar/TSD symbology from being pushed behind
        /// the z = 0 MFD canvas plane.
        /// </summary>
        internal static int FlattenPositiveZHierarchy(Transform root)
        {
            if (root == null) return 0;

            int count = 0;
            FlattenRecursive(root, true, ref count);
            return count;
        }

        private static void FlattenRecursive(Transform tf, bool isRoot, ref int count)
        {
            if (tf == null) return;

            if (!isRoot)
            {
                // Skip children whose parent is rotated off-plane (e.g. 90-deg 3D gauges)
                Vector3 lp = tf.localPosition;
                if (lp.z > 0.0001f)
                {
                    lp.z = 0f;
                    tf.localPosition = lp;
                    count++;
                }
            }

            for (int i = 0; i < tf.childCount; i++)
            {
                Transform child = tf.GetChild(i);
                if (child == null) continue;

                // Only recurse into children whose local Z axis stays aligned with the MFD plane
                Vector3 fwd = child.localRotation * Vector3.forward;
                if (Mathf.Abs(fwd.z) < 0.9f)
                    continue;

                FlattenRecursive(child, false, ref count);
            }
        }

        /// <summary>
        /// Keeps F-22A TSD overlay option containers (HudOptions / RadarOptions) flush with the
        /// TSD plane once their inner +0.60 panes are flattened, and keeps the nested TSD Canvas
        /// cleanly aligned.
        /// </summary>
        private static void RepairTsdOverlayOffsets(Transform tsdPageRoot)
        {
            Transform tsd = tsdPageRoot.Find("TacticalSituationDisplay");
            if (tsd == null) return;

            // Give the nested TSD Canvas clean separation from MFDMask's z = 0 plane
            Vector3 tsdLp = tsd.localPosition;
            if (tsdLp.z > -0.05f)
            {
                tsdLp.z = -0.05f;
                tsd.localPosition = tsdLp;
            }

            Transform tempMask = tsd.Find("tempMask");
            if (tempMask == null) return;

            string[] overlayNames = new string[] { "HudOptions", "RadarOptions" };
            for (int i = 0; i < overlayNames.Length; i++)
            {
                Transform ov = tempMask.Find(overlayNames[i]);
                if (ov != null)
                {
                    Vector3 lp = ov.localPosition;
                    if (lp.z < -0.1f)
                    {
                        lp.z = -0.02f;
                        ov.localPosition = lp;
                    }
                }
            }
        }

        /// <summary>
        /// Clears cached instance IDs when CustomAircraftAdapter unloads.
        /// </summary>
        internal static void Cleanup()
        {
            RepairedVehicleIds.Clear();
            FlattenedRadarUiIds.Clear();
        }

        /// <summary>
        /// Also flattens stray positive +Z offsets on any MFDRadarUI instance at Awake time
        /// (covers vanilla F/A-26B, T-55, F-45A, EF-24G as well as all custom aircraft).
        /// Flattens both the MFDRadarUI controller hierarchy and its linked mfdPage display hierarchy.
        /// </summary>
        internal static void FlattenRadarUIInstance(MFDRadarUI radarUi)
        {
            if (radarUi == null) return;

            int id = radarUi.GetInstanceID();
            if (!FlattenedRadarUiIds.Add(id))
                return;

            int count = FlattenPositiveZHierarchy(radarUi.transform);
            if (radarUi.mfdPage != null && radarUi.mfdPage.transform != radarUi.transform)
            {
                count += FlattenPositiveZHierarchy(radarUi.mfdPage.transform);
            }

            if (count > 0)
            {
                Main.Log("Flattened " + count + " positive-+Z symbology element(s) on MFDRadarUI '" +
                         radarUi.gameObject.name + "'.");
            }
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "Awake")]
    internal static class Patch_MFDRadarUI_Awake_DepthFix
    {
        private static void Postfix(MFDRadarUI __instance)
        {
            try
            {
                MfdDepthFix.FlattenRadarUIInstance(__instance);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error in MFDRadarUI Awake depth fix: " + ex.Message);
            }
        }
    }
}
