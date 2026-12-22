using System.Collections.Generic;
namespace AIM424Malice
{
    internal sealed class Station
    {
        internal readonly string Vehicle, Id, Donor, Hardpoints;
        internal readonly bool Internal;

        // Equip-local displacement after centering the donor rail. Only the stowed visual scales.
        internal readonly float OffsetX, OffsetY, OffsetZ, StowedScale;

        internal Station(string vehicle, string id, string donor, string hardpoints,
            bool isInternal = false, float offsetX = 0f,
            float offsetY = 0f, float offsetZ = 0f, float stowedScale = 1f)
        {
            Vehicle = vehicle;
            Id = id;
            Donor = donor;
            Hardpoints = hardpoints;
            Internal = isInternal;
            OffsetX = offsetX;
            OffsetY = offsetY;
            OffsetZ = offsetZ;
            StowedScale = stowedScale;
        }
    }

    internal static class MaliceStations
    {
        // SP passes an allow-list; MP has already subtracted the host's exclusions.
        // A banned Phoenix/AMRAAM rail must not be bypassed via the new store.
        internal static void ApplyAvailability(Station station, List<string> available, bool multiplayer)
        {
            if (multiplayer)
            {
                if (!available.Contains(station.Donor)) available.Remove(station.Id);
            }
            else if (available.Contains(station.Donor) && !available.Contains(station.Id))
            {
                available.Add(station.Id);
            }
        }
        internal static readonly Station[] All =
        {
            // Wing stations shared by the single AMRAAM rail and the heavy AGM-161.
            new Station("F/A-26B", "aim424_fa26_wing", "af_amraamRail", "1,10,11,12"),

            // The two main bays each take one centered rail from the stock twin launcher.
            new Station("F-45A", "aim424_f45_bay", "f45_amraamInternal", "2,3",
                isInternal: true, offsetY: 0.026f, offsetZ: 0.583f, stowedScale: 0.91f),

            new Station("EF-24G", "aim424_ef24_under", "ef24_phoenixUnder", "1,2,3,4"),
            new Station("EF-24G", "aim424_ef24_side", "ef24_phoenixSide", "7,10"),
            new Station("F-16", "aim424_f16_wing", "viper_amraamRail_hp3_9", "3,9"),

            // Move the single animated ejector to the larger paired-rack slots. The lateral
            // offsets follow the native single GBU-32 mounts, leaving HP2 and HP5 clear.
            new Station("F-22A", "aim424_f22_bay_l", "f22_aim120x1", "3",
                isInternal: true, offsetX: 0.16f, offsetY: 0.126f, offsetZ: 0.095f, stowedScale: 0.75f),
            new Station("F-22A", "aim424_f22_bay_r", "f22_aim120x1", "4",
                isInternal: true, offsetX: -0.16f, offsetY: 0.126f, offsetZ: 0.095f, stowedScale: 0.75f),
            // This single rail exists only while F22RealismMod owns the four wing stations.
            new Station("F-22A", "aim424_f22_wing", "f22_ext_aim120dx1", "7,8,9,10")
        };
    }
}
