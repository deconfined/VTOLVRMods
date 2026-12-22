using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace F22RealismMod
{
    /// <summary>
    /// Corrects the base F-22A Raptor mod's misaligned internal M61A2 Vulcan gun boresight.
    ///
    /// Verified from f22.cal (3496539010):
    /// - F-22A/F-22_Exterior/Fuselage/InternalBays/GunDoor is rolled -20.22 deg around Z to match
    ///   the right wing-root chine slope (the door animation rotates sibling GunDoorTf, not GunDoor).
    /// - Child HPGun (hardpointTransforms[0]) has a +5.00 deg local X pitch-up and -0.46 deg local Y
    ///   yaw inside that rolled frame, yielding a net aircraft-space boresight of +4.97 deg UP and
    ///   +1.11 deg RIGHT.
    /// - Combined with the F-22A's lowered HUD Heading indicator (HeadingBox at +3.79 deg, HeadingTape
    ///   at +5.77 deg vs F/A-26B's +7.55 / +8.96 deg), the gun reticle sits right between the heading
    ///   box and heading tape and skewed off-center to the right.
    ///
    /// Fix:
    /// - Aligns gun.fireTransforms (f22_gun/gunFireTf and f22_gun_no_tracers/gunFireTf) on equipped
    ///   F-22A internal guns (HP0) to exact 0.0 deg FRL/waterline boresight (0.0 deg pitch, 0.0 deg
    ///   yaw, 0.0 deg roll relative to the aircraft root), matching Lockheed Martin's flush wing-root
    ///   M61A2 alignment, the F-22A's HP1-HP6, and vanilla VTOL VR jets (F/A-26B / AV-42C).
    /// - Leaves sibling f22_gun/model untouched so the recessed 3D cannon mesh inside GunDoor never
    ///   clips, while bullets, tracers, muzzle flash, HUDGunDirectorSight, and HUDGunFunnel all share
    ///   the exact aligned fireTransform.
    /// - Restores modified localRotations cleanly on unload.
    /// </summary>
    internal static class GunBoresightPatch
    {
        // Real-world flush wing-root FRL boresight (0.0 deg pitch, 0.0 deg yaw relative to aircraft).
        internal const float TargetPitchUpDeg = 0.0f;
        private const float AlignmentEpsilonDeg = 0.05f;

        private struct RotationBackup
        {
            public Quaternion Original;
            public Quaternion Applied;
        }

        private static readonly Dictionary<Transform, RotationBackup> Backups =
            new Dictionary<Transform, RotationBackup>();
        private static bool watchingScenes;

        /// <summary>
        /// Computes the localRotation for a fireTransform child under <paramref name="parentWorldRot"/>
        /// so that its world orientation aligns to <paramref name="aircraftWorldRot"/> pitched up by
        /// <paramref name="pitchUpDeg"/> with zero yaw and zero roll relative to the airframe.
        /// Pure quaternion math (invariant under arbitrary aircraft pitch/bank/heading).
        /// </summary>
        internal static Quaternion ComputeAlignedLocalRotation(
            Quaternion parentWorldRot,
            Quaternion aircraftWorldRot,
            float pitchUpDeg)
        {
            float pSq = parentWorldRot.x * parentWorldRot.x +
                        parentWorldRot.y * parentWorldRot.y +
                        parentWorldRot.z * parentWorldRot.z +
                        parentWorldRot.w * parentWorldRot.w;
            Quaternion invParent = pSq > 1e-12f
                ? new Quaternion(
                    -parentWorldRot.x / pSq,
                    -parentWorldRot.y / pSq,
                    -parentWorldRot.z / pSq,
                    parentWorldRot.w / pSq)
                : Quaternion.identity;

            Quaternion targetWorldRot = aircraftWorldRot;
            if (pitchUpDeg != 0f)
            {
                // Unity left-handed coordinates: negative X rotation pitches +Z (forward) toward +Y (up).
                float halfRad = -pitchUpDeg * (float)(Math.PI / 360.0);
                Quaternion pitchQ = new Quaternion((float)Math.Sin(halfRad), 0f, 0f, (float)Math.Cos(halfRad));
                targetWorldRot = aircraftWorldRot * pitchQ;
            }

            return invParent * targetWorldRot;
        }

        private static void EnsureSceneWatcher()
        {
            if (watchingScenes) return;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
            watchingScenes = true;
        }

        private static void OnSceneUnloaded(Scene scene)
        {
            List<Transform> stale = null;
            foreach (Transform tf in Backups.Keys)
            {
                if (tf != null && tf.gameObject.scene != scene) continue;
                if (stale == null) stale = new List<Transform>();
                stale.Add(tf);
            }
            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                    Backups.Remove(stale[i]);
            }
        }

        internal static void AlignEquippedGun(HPEquipGun hpGun)
        {
            if (Main.Instance == null || hpGun == null || hpGun.gun == null)
                return;

            // Strictly scope to the F-22A internal gun bay (HP0).
            if (hpGun.hardpointIdx != 0)
                return;

            WeaponManager wm = hpGun.weaponManager;
            if (wm == null)
                return;

            GameObject f22Root = wm.gameObject;
            if (!TsdPrecisionTargeting.IsF22GameObject(f22Root))
                return;

            Transform[] fireTransforms = hpGun.gun.fireTransforms;
            if (fireTransforms == null || fireTransforms.Length == 0)
                return;

            Transform rootTf = f22Root.transform;
            Quaternion aircraftRot = rootTf.rotation;
            int aligned = 0;

            for (int i = 0; i < fireTransforms.Length; i++)
            {
                Transform fireTf = fireTransforms[i];
                if (fireTf == null || fireTf.parent == null)
                    continue;

                Quaternion desiredLocal = ComputeAlignedLocalRotation(
                    fireTf.parent.rotation,
                    aircraftRot,
                    TargetPitchUpDeg);

                if (!Backups.TryGetValue(fireTf, out RotationBackup backup))
                {
                    if (Quaternion.Angle(fireTf.localRotation, desiredLocal) <= AlignmentEpsilonDeg)
                        continue;

                    backup.Original = fireTf.localRotation;
                }

                backup.Applied = desiredLocal;
                Backups[fireTf] = backup;
                fireTf.localRotation = desiredLocal;
                EnsureSceneWatcher();
                aligned++;
            }

            if (aligned > 0)
            {
                Main.Log("Aligned F-22A internal M61A2 boresight on '" + hpGun.gameObject.name +
                         "' to " + TargetPitchUpDeg.ToString("0.0") + " deg pitch / 0.0 deg yaw (" +
                         aligned + " fireTransform(s), corrected base +4.97 deg up / +1.11 deg right offset).");
            }
        }

        internal static void ApplyToExistingInstances()
        {
            HPEquipGun[] guns = UnityEngine.Object.FindObjectsOfType<HPEquipGun>();
            if (guns == null) return;
            for (int i = 0; i < guns.Length; i++)
                AlignEquippedGun(guns[i]);
        }

        internal static void Cleanup()
        {
            if (watchingScenes)
            {
                SceneManager.sceneUnloaded -= OnSceneUnloaded;
                watchingScenes = false;
            }

            foreach (var entry in Backups)
            {
                Transform fireTf = entry.Key;
                if (fireTf == null) continue;
                RotationBackup backup = entry.Value;
                if (Quaternion.Angle(fireTf.localRotation, backup.Applied) <= AlignmentEpsilonDeg)
                {
                    fireTf.localRotation = backup.Original;
                }
            }

            Backups.Clear();
        }
    }

    [HarmonyPatch(typeof(HPEquipGun), "OnEquip")]
    internal static class HPEquipGun_OnEquip_F22Boresight_Patch
    {
        private static void Postfix(HPEquipGun __instance)
        {
            try
            {
                GunBoresightPatch.AlignEquippedGun(__instance);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error aligning F-22A gun boresight in HPEquipGun.OnEquip: " + ex.Message);
            }
        }
    }
}
