using System;
using UnityEngine;
using VTNetworking;
using VTOLVR.Multiplayer;
using Object = UnityEngine.Object;

namespace AIM424Malice
{
    // Kept on the cloned rack, not the aircraft: the same projectile is used for every station.
    internal sealed class MaliceBay : MonoBehaviour
    {
        public float StowedScale;
    }

    internal sealed class MaliceBody : MonoBehaviour
    {
        public Transform Visual;

        private void Awake() => ApplyFit();
        private void OnTransformParentChanged() => ApplyFit();

        // SP instantiates on the rack; MP spawns first, then parents. Both detach on release.
        private void ApplyFit()
        {
            if (!Visual) return;
            var bay = transform.parent != null ? GetComponentInParent<MaliceBay>(true) : null;
            Visual.localScale = bay ? Vector3.one * bay.StowedScale : Vector3.one;
        }
    }

    internal static class MaliceStore
    {
        internal const string Designation = "AIM-424";
        internal const string ResourcePath = "Weapons/Missiles/AIM-424";
        private const float MountHeight = 0.18f;

        internal static Missile CreateMissile(Transform container)
        {
            // Use the installed game's radar/launcher components, including their sync layout.
            // The mod distributes only its own visual model. Never edit the Resources asset.
            var source = Resources.Load<GameObject>("Weapons/Missiles/AIM-54");
            if (!source) throw new InvalidOperationException("Stock AIM-54 resource unavailable");
            var go = Object.Instantiate(source, container, false);
            go.name = Designation;
            var missile = go.GetComponent<Missile>();
            var mesh = go.transform.Find("aim54");
            if (!missile || !missile.edgeTransform || !missile.aamSearchRadar || !missile.lockingRadar ||
                !missile.dlzData || !missile.simpleDrag ||
                !mesh || !mesh.GetComponent<MeshRenderer>() || !HasSync<MissileSync>(go))
                throw new InvalidOperationException("Unexpected AIM-54 game prefab");

            mesh.GetComponent<MeshRenderer>().enabled = false;
            Transform art = MaliceModel.Attach(go);
            art.gameObject.layer = mesh.gameObject.layer;
            go.AddComponent<MaliceBody>().Visual = art;
            missile.edgeTransform.localPosition = Vector3.up * MountHeight;
            missile.exhaustTransform.localPosition = Vector3.back * 2.055f;
            var capsule = go.GetComponentInChildren<CapsuleCollider>(true);
            if (capsule)
            {
                capsule.center = capsule.transform.InverseTransformPoint(go.transform.position);
                capsule.radius = 0.17f;
                capsule.height = 4.11f;
            }
            var id = go.GetComponent<UnitIDIdentifier>();
            id.unitID = id.targetName = Designation;
            missile.canRadarTWS = true;
            missile.canCommandGuidance = true;

            missile.dlzData = Object.Instantiate(missile.dlzData);
            missile.dlzData.name = Designation;
            MaliceFlight.Configure(missile);
            go.AddComponent<MaliceMotor>().Initialize(source.GetComponent<Missile>());
            return missile;
        }

        internal static void ConfigureRack(GameObject go, Station station, Missile missile)
        {
            var equip = go.GetComponent<HPEquipRadarML>();
            var dlz = go.GetComponent<DynamicLaunchZone>();
            if (!equip || !(equip.ml is RadarMissileLauncher launcher) || !dlz ||
                !launcher.transform.IsChildOf(go.transform) || !HasSync<MissileLauncherSync>(go))
                throw new InvalidOperationException("Incompatible radar rack: " + station.Donor);

            go.name = station.Id;
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            equip.localize = false;
            equip.shortName = Designation;
            equip.fullName = "AIM-424 Malice";
            equip.subLabel = "LRAAM";
            equip.description = "Heavy dual-pulse radar AAM. Boost, coast and delayed relight. TWS and aircraft datalink support.";
            equip.allowedHardpoints = station.Hardpoints;
            equip.perMissileCost = 3500f;
            equip.perMissileDrag = station.Internal ? 0f : 0.0045f;
            equip.allowDatalink = true;
            equip.missileResourcePath = ResourcePath;
            equip.rml = launcher;
            launcher.missilePrefab = missile.gameObject;
            launcher.useEdgeTf = true;
            launcher.loadOnStart = true;
            dlz.missileDlzData = missile.dlzData;

            if (station.Internal) FitBay(go.transform, launcher, station);
            if (launcher.hardpoints.Length != 1 || !launcher.hardpoints[0])
                throw new InvalidOperationException("Expected one active rail: " + station.Id);
            go.SetActive(true);
        }

        private static void FitBay(Transform root, RadarMissileLauncher launcher, Station station)
        {
            Transform rail = launcher.hardpoints[0];
            Transform mount = rail;
            while (mount.parent != root) mount = mount.parent;
            if (station.Vehicle == "F-45A")
            {
                // The two stock rails occupy the same bay. Keep a single, centered ejector.
                launcher.hardpoints[1].parent.gameObject.SetActive(false);
                launcher.hardpoints = new[] { rail };
                Vector3 p = mount.localPosition;
                p.x = 0f;
                mount.localPosition = p;
            }
            // Translate the rack above the animation hierarchy. Preserve the measured center
            // of the store while bringing the shoe down to the smaller stowed visual.
            float lift = MountHeight * (1f - station.StowedScale);
            mount.localPosition += new Vector3(station.OffsetX, station.OffsetY - lift, station.OffsetZ);
            rail.position += root.up * lift;
            launcher.openAndCloseBayOnLaunch = true;
            root.gameObject.AddComponent<MaliceBay>().StowedScale = station.StowedScale;
        }

        private static bool HasSync<T>(GameObject go) where T : VTNetSync
        {
            var entity = go.GetComponent<VTNetEntity>();
            return entity && entity.netSyncs != null && entity.netSyncs.Exists(sync => sync is T);
        }
    }
}
