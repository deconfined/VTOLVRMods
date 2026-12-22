using System;
using UnityEngine;
using VTNetworking;
using VTOLVR.Multiplayer;
using Object = UnityEngine.Object;

namespace AIM260JATM
{
    internal static class JatmStore
    {
        internal const string Designation = "AIM-260A";
        // Distinct resource path so F22Mod's own "Weapons/Missiles/AIM-260A" never collides in MP.
        internal const string ResourcePath = "Weapons/Missiles/AIM-260A-JATM";

        internal static Missile CreateMissile(Transform container)
        {
            var source = Resources.Load<GameObject>("Weapons/Missiles/AIM-120D");
            if (!source) throw new InvalidOperationException("Stock AIM-120D resource unavailable");
            var go = Object.Instantiate(source, container, false);
            go.name = Designation;
            var missile = go.GetComponent<Missile>();
            if (!missile || !missile.edgeTransform || !missile.aamSearchRadar || !missile.lockingRadar ||
                !missile.dlzData || !missile.simpleDrag || !HasSync<MissileSync>(go))
                throw new InvalidOperationException("Unexpected AIM-120D game prefab");

            int visualLayer = go.layer;
            // Hide both stock high-poly and low-poly AMRAAM meshes and null LOD references
            // so Missile.SetLowPoly() never re-enables stock AMRAAM geometry at range or in MP.
            var hp = missile.highPolyModel ? missile.highPolyModel : FindChild(go.transform, "aim-120d-hp");
            var lp = missile.lowPolyModel ? missile.lowPolyModel : FindChild(go.transform, "aim-120-lowpoly");
            if (hp)
            {
                visualLayer = hp.layer;
                DisableRenderers(hp);
                hp.SetActive(false);
            }
            if (lp)
            {
                DisableRenderers(lp);
                lp.SetActive(false);
            }
            missile.highPolyModel = null;
            missile.lowPolyModel = null;

            Transform art = JatmModel.Attach(go);
            art.gameObject.layer = visualLayer;

            // Keep stock AIM-120D edgeTransform (0, +0.097, -0.664) and exhaustTransform (0, 0, -1.849)
            // because AIM-260A shares the exact 3.66 m x 178 mm AMRAAM rail & internal bay envelope.
            var capsule = go.GetComponentInChildren<CapsuleCollider>(true);
            if (capsule)
            {
                capsule.center = capsule.transform.InverseTransformPoint(go.transform.position);
                capsule.radius = 0.089f;
                capsule.height = 3.66f;
            }

            var id = go.GetComponent<UnitIDIdentifier>();
            if (id) id.unitID = id.targetName = Designation;

            missile.dlzData = Object.Instantiate(missile.dlzData);
            missile.dlzData.name = Designation;
            JatmFlight.Configure(missile);
            go.AddComponent<JatmMotor>().Initialize(source.GetComponent<Missile>());
            return missile;
        }

        internal static void ConfigureRack(GameObject go, JatmStation station, Missile missile)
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
            equip.fullName = station.Count > 1 ? "AIM-260A JATM x" + station.Count : "AIM-260A JATM";
            equip.subLabel = "JATM";
            equip.description = "Wingless dual-pulse long-range AESA radar AAM in AMRAAM dimensions. Full TWS and aircraft datalink support.";
            equip.allowedHardpoints = station.Hardpoints;
            equip.perMissileCost = 2200f;
            equip.perMissileDrag = station.Internal ? 0f : 0.00115f;
            equip.allowDatalink = true;
            equip.missileResourcePath = ResourcePath;
            equip.rml = launcher;
            launcher.missilePrefab = missile.gameObject;
            launcher.useEdgeTf = true;
            launcher.loadOnStart = true;
            dlz.missileDlzData = missile.dlzData;

            if (launcher.hardpoints == null || launcher.hardpoints.Length != station.Count)
                throw new InvalidOperationException("Unexpected rail count on " + station.Id);
            go.SetActive(true);
        }

        private static GameObject FindChild(Transform root, string name)
        {
            Transform t = root.Find(name);
            return t ? t.gameObject : null;
        }

        private static void DisableRenderers(GameObject root)
        {
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                r.enabled = false;
        }

        private static bool HasSync<T>(GameObject go) where T : VTNetSync
        {
            var entity = go.GetComponent<VTNetEntity>();
            return entity && entity.netSyncs != null && entity.netSyncs.Exists(sync => sync is T);
        }
    }
}
