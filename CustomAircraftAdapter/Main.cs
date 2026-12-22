using System;
using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;

namespace CustomAircraftAdapter
{
    [ItemId("deconfined.customaircraftadapter")]
    public class Main : VtolMod
    {
        public static Main Instance { get; private set; }

        internal static void Log(string message)
        {
            Debug.Log("[CustomAircraftAdapter] " + message);
        }

        internal static void LogWarn(string message)
        {
            Debug.LogWarning("[CustomAircraftAdapter] " + message);
        }

        internal static void LogError(string message)
        {
            Debug.LogError("[CustomAircraftAdapter] " + message);
        }

        public void Awake()
        {
            Instance = this;
            Log("Awake - v1.13 DLZ/Map/Carrier Catapult fixes + SP/MP Workshop campaign adapter (F-22A, F-16, A-10D) active.");

            try
            {
                LegacyAircraftFix.RepairAllLoadedExternalVehicles();
                DlzFix.Initialize();
                WorkshopCampaignAdapter.RegisterAdaptedWorkshopCampaigns(repairVehicles: false);
            }
            catch (Exception ex)
            {
                LogError("Error during initialization: " + ex);
            }
        }

        public override void UnLoad()
        {
            Log("Unloading CustomAircraftAdapter.");
            Instance = null;
            MultiplayerSlotAdapter.Cleanup();
            WorkshopCampaignAdapter.Cleanup();
            LegacyAircraftFix.Cleanup();
            MfdDepthFix.Cleanup();
            DlzFix.Cleanup();
        }
    }
}
