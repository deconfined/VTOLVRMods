using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using VTNetworking;
using Object = UnityEngine.Object;

namespace AIM260JATM
{
    internal sealed class JatmCatalog : IDisposable
    {
        private static readonly FieldInfo Index = AccessTools.Field(typeof(PlayerVehicle), "equipPrefabDictionary");
        private static readonly FieldInfo Network = AccessTools.Field(typeof(VTNetworkManager), "overriddenResources");
        private static Dictionary<string, GameObject> NetworkResources =>
            (Dictionary<string, GameObject>)Network.GetValue(null);

        private readonly Dictionary<JatmStation, Mount> mounts = new Dictionary<JatmStation, Mount>();
        private readonly Dictionary<GameObject, RackUpgrade> upgrades = new Dictionary<GameObject, RackUpgrade>();
        private readonly GameObject container;
        private Missile missile;

        // Tracks in-place upgrades to F-22A's native/external JATM racks so UnLoad restores them cleanly.
        private sealed class RackUpgrade
        {
            internal HPEquipRadarML Equip;
            internal RadarMissileLauncher Launcher;
            internal DynamicLaunchZone Dlz;
            internal GameObject OrigMissilePrefab;
            internal MissileDLZData OrigDlzData;
            internal string OrigResourcePath, OrigShortName, OrigFullName, OrigSubLabel, OrigDescription;
            internal bool OrigAllowDatalink, OrigUseEdgeTf, OrigLocalize;
            internal float OrigCost, OrigDrag;

            internal void Restore()
            {
                if (!Equip) return;
                Equip.localize = OrigLocalize;
                Equip.shortName = OrigShortName;
                Equip.fullName = OrigFullName;
                Equip.subLabel = OrigSubLabel;
                Equip.description = OrigDescription;
                Equip.allowDatalink = OrigAllowDatalink;
                Equip.missileResourcePath = OrigResourcePath;
                Equip.perMissileCost = OrigCost;
                Equip.perMissileDrag = OrigDrag;
                if (Launcher)
                {
                    Launcher.missilePrefab = OrigMissilePrefab;
                    Launcher.useEdgeTf = OrigUseEdgeTf;
                }
                if (Dlz) Dlz.missileDlzData = OrigDlzData;
            }
        }

        private sealed class Mount
        {
            internal PlayerVehicle Owner;
            internal GameObject Donor, Rack;
            internal List<GameObject> List;
            internal string Path;

            internal void Remove()
            {
                List.Remove(Rack);
                if (Owner)
                {
                    if (Owner.allEquipPrefabs != List) Owner.allEquipPrefabs?.Remove(Rack);
                    var index = Index.GetValue(Owner) as Dictionary<string, GameObject>;
                    if (index != null && index.TryGetValue(Rack.name, out var entry) && entry == Rack)
                        index.Remove(Rack.name);
                }
                Unpublish(Path, Rack);
                Object.Destroy(Rack);
            }
        }

        internal JatmCatalog()
        {
            container = new GameObject("AIM260JATM_Prefabs");
            container.SetActive(false);
            Object.DontDestroyOnLoad(container);
            try
            {
                missile = JatmStore.CreateMissile(container.transform);
                Publish(JatmStore.ResourcePath, missile.gameObject);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static void Publish(string path, GameObject prefab)
        {
            if (VTResources.Load<GameObject>(path) || NetworkResources.ContainsKey(path))
                throw new InvalidOperationException("Resource already registered: " + path);
            VTResources.RegisterOverriddenResource(path, prefab);
            VTNetworkManager.RegisterOverrideResource(path, prefab);
        }

        private static void Unpublish(string path, GameObject prefab)
        {
            if (VTResources.Load<GameObject>(path) == prefab)
                VTResources.ResetOverriddenResource(path);
            if (NetworkResources.TryGetValue(path, out var net) && net == prefab)
                VTNetworkManager.UnregisterOverrideResource(path);
        }

        private static GameObject Find(List<GameObject> list, string name)
        {
            foreach (var entry in list)
                if (entry && entry.name == name) return entry;
            return null;
        }

        internal void Register(PlayerVehicle vehicle)
        {
            if (!vehicle || !vehicle.vehiclePrefab || vehicle.allEquipPrefabs == null ||
                string.IsNullOrEmpty(vehicle.equipsResourcePath)) return;
            var list = vehicle.allEquipPrefabs;

            if (vehicle.vehicleName == "F-22A")
            {
                UpgradeF22Racks(list);
                return;
            }
            foreach (var station in JatmStations.All)
            {
                if (station.Vehicle != vehicle.vehicleName) continue;
                var donor = Find(list, station.Donor);
                if (mounts.TryGetValue(station, out var existing))
                {
                    if (existing.Owner == vehicle && existing.List == list && existing.Donor == donor &&
                        list.Contains(existing.Rack)) continue;
                    existing.Remove();
                    mounts.Remove(station);
                }
                if (!donor || Find(list, station.Id)) continue;

                var mount = new Mount
                {
                    Owner = vehicle,
                    List = list,
                    Donor = donor,
                    Path = vehicle.equipsResourcePath + "/" + station.Id,
                    Rack = Object.Instantiate(donor, container.transform, false)
                };
                try
                {
                    JatmStore.ConfigureRack(mount.Rack, station, missile);
                    Publish(mount.Path, mount.Rack);
                    list.Add(mount.Rack);
                    var index = Index.GetValue(vehicle) as Dictionary<string, GameObject>;
                    index?.Add(station.Id, mount.Rack);
                    mounts.Add(station, mount);
                    Debug.Log("[AIM260JATM] " + vehicle.vehicleName + " HP " + station.Hardpoints + ": " + station.Id);
                }
                catch (Exception ex)
                {
                    mount.Remove();
                    Debug.LogError("[AIM260JATM] Could not register " + station.Id + ": " + ex);
                }
            }
        }

        private void UpgradeF22Racks(List<GameObject> list)
        {
            foreach (string rackName in JatmStations.F22UpgradeRacks)
            {
                GameObject rackGo = Find(list, rackName);
                if (!rackGo || upgrades.ContainsKey(rackGo)) continue;

                var equip = rackGo.GetComponent<HPEquipRadarML>();
                var dlz = rackGo.GetComponent<DynamicLaunchZone>();
                if (!equip || !(equip.ml is RadarMissileLauncher launcher) || !dlz) continue;

                var rec = new RackUpgrade
                {
                    Equip = equip,
                    Launcher = launcher,
                    Dlz = dlz,
                    OrigMissilePrefab = launcher.missilePrefab,
                    OrigDlzData = dlz.missileDlzData,
                    OrigResourcePath = equip.missileResourcePath,
                    OrigShortName = equip.shortName,
                    OrigFullName = equip.fullName,
                    OrigSubLabel = equip.subLabel,
                    OrigDescription = equip.description,
                    OrigAllowDatalink = equip.allowDatalink,
                    OrigUseEdgeTf = launcher.useEdgeTf,
                    OrigLocalize = equip.localize,
                    OrigCost = equip.perMissileCost,
                    OrigDrag = equip.perMissileDrag,
                };

                bool isExternal = rackName.IndexOf("_ext_", StringComparison.OrdinalIgnoreCase) >= 0;
                int count = launcher.hardpoints != null && launcher.hardpoints.Length > 0 ? launcher.hardpoints.Length : 1;
                equip.localize = false;
                equip.shortName = JatmStore.Designation;
                equip.fullName = count > 1 ? "AIM-260A JATM x" + count : "AIM-260A JATM";
                equip.subLabel = "JATM";
                equip.description = "Wingless dual-pulse long-range AESA radar AAM in AMRAAM dimensions. Full TWS and aircraft datalink support.";
                equip.perMissileCost = 2200f;
                equip.perMissileDrag = isExternal ? 0.00115f : 0f;
                equip.allowDatalink = true;
                equip.missileResourcePath = JatmStore.ResourcePath;
                equip.rml = launcher;
                launcher.missilePrefab = missile.gameObject;
                launcher.useEdgeTf = true;
                dlz.missileDlzData = missile.dlzData;

                upgrades.Add(rackGo, rec);
                Debug.Log("[AIM260JATM] Upgraded F-22A rack in-place: " + rackName + " (x" + count + ")");
            }
        }

        internal void SetChoices(PlayerVehicle vehicle, List<string> available, bool multiplayer)
        {
            if (!vehicle || available == null) return;
            foreach (var station in mounts.Keys)
            {
                if (station.Vehicle != vehicle.vehicleName) continue;
                JatmStations.ApplyAvailability(station, available, multiplayer);
            }
        }

        public void Dispose()
        {
            foreach (RackUpgrade up in upgrades.Values) up.Restore();
            upgrades.Clear();
            foreach (Mount mount in mounts.Values) mount.Remove();
            mounts.Clear();
            if (missile)
            {
                Unpublish(JatmStore.ResourcePath, missile.gameObject);
                Object.Destroy(missile.dlzData);
            }
            Object.Destroy(container);
            JatmModel.Cleanup();
        }
    }
}
