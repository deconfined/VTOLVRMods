using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using VTNetworking;
using Object = UnityEngine.Object;

namespace AIM424Malice
{
    // PlayerVehicle owns the hangar list and a lazy name index. Flight and multiplayer
    // resolve the corresponding equipment and projectile paths in separate registries.
    internal sealed class MaliceCatalog : IDisposable
    {
        private static readonly FieldInfo Index = AccessTools.Field(typeof(PlayerVehicle), "equipPrefabDictionary");
        private static readonly FieldInfo Network = AccessTools.Field(typeof(VTNetworkManager), "overriddenResources");
        private static Dictionary<string, GameObject> NetworkResources =>
            (Dictionary<string, GameObject>)Network.GetValue(null);

        private readonly Dictionary<Station, Mount> mounts = new Dictionary<Station, Mount>();
        private readonly GameObject container;
        private Missile missile;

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

        internal MaliceCatalog()
        {
            container = new GameObject("AIM424Malice_Prefabs");
            container.SetActive(false);
            Object.DontDestroyOnLoad(container);
            try
            {
                missile = MaliceStore.CreateMissile(container.transform);
                Publish(MaliceStore.ResourcePath, missile.gameObject);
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
            foreach (var station in MaliceStations.All)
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
                    Owner = vehicle, List = list, Donor = donor,
                    Path = vehicle.equipsResourcePath + "/" + station.Id,
                    Rack = Object.Instantiate(donor, container.transform, false)
                };
                try
                {
                    MaliceStore.ConfigureRack(mount.Rack, station, missile);
                    Publish(mount.Path, mount.Rack);
                    list.Add(mount.Rack);
                    // If the game hasn't built this yet, it will pick up our entry from the list.
                    var index = Index.GetValue(vehicle) as Dictionary<string, GameObject>;
                    index?.Add(station.Id, mount.Rack);
                    mounts.Add(station, mount);
                    Debug.Log("[AIM424Malice] " + vehicle.vehicleName + " HP " + station.Hardpoints + ": " + station.Id);
                }
                catch (Exception ex)
                {
                    mount.Remove();
                    Debug.LogError("[AIM424Malice] Could not register " + station.Id + ": " + ex);
                }
            }
        }

        internal void SetChoices(PlayerVehicle vehicle, List<string> available, bool multiplayer)
        {
            if (!vehicle || available == null) return;
            foreach (var station in mounts.Keys)
            {
                if (station.Vehicle != vehicle.vehicleName) continue;
                MaliceStations.ApplyAvailability(station, available, multiplayer);
            }
        }

        public void Dispose()
        {
            foreach (Mount mount in mounts.Values) mount.Remove();
            mounts.Clear();
            if (missile)
            {
                Unpublish(MaliceStore.ResourcePath, missile.gameObject);
                Object.Destroy(missile.dlzData);
            }
            Object.Destroy(container);
            MaliceModel.Cleanup();
        }
    }
}
