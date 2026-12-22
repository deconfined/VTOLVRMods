using System.Collections.Generic;

namespace AIM260JATM
{
    internal sealed class JatmStation
    {
        internal readonly string Vehicle, Id, Donor, Hardpoints;
        internal readonly bool Internal;
        internal readonly int Count;

        internal JatmStation(string vehicle, string id, string donor, string hardpoints, int count = 1, bool isInternal = false)
        {
            Vehicle = vehicle;
            Id = id;
            Donor = donor;
            Hardpoints = hardpoints;
            Count = count;
            Internal = isInternal;
        }
    }

    // Verified stock and workshop AMRAAM donor racks across F/A-26B, F-45A, EF-24G, and F-16,
    // plus reversible in-place upgrade targets for F-22A's existing internal & external JATM racks
    // (verified bit-for-bit identical edgeTransform (0, +0.097, -0.664) in f22.cal).
    internal static class JatmStations
    {
        internal static readonly string[] F22UpgradeRacks =
        {
            "f22_aim260x1",
            "f22_aim260x2_L",
            "f22_aim260x2_R",
            "f22_ext_aim260x1",
            "f22_ext_aim260x2",
        };

        internal static void ApplyAvailability(JatmStation station, List<string> available, bool multiplayer)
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

        internal static readonly JatmStation[] All =
        {
            // F/A-26B (F/A-18E/F & F-15EX analogue): conformal belly + single/dual wing rails
            new JatmStation("F/A-26B", "aim260_fa26_conformal", "af_amraam", "4,5,6,7", count: 1),
            new JatmStation("F/A-26B", "aim260_fa26_rail", "af_amraamRail", "1,2,3,8,9,10,11,12", count: 1),
            new JatmStation("F/A-26B", "aim260_fa26_railx2", "af_amraamRailx2", "1,10,11,12", count: 2),

            // F-45A (F-35B/C analogue): 4x internal weapons bays + external wing rails
            new JatmStation("F-45A", "aim260_f45_bayx2", "f45_amraamInternal", "2,3", count: 2, isInternal: true),
            new JatmStation("F-45A", "aim260_f45_rail", "f45_amraamRail", "5,6,7,8,9,10", count: 1),

            // EF-24G (EA-18G Growler / fleet strike analogue): under-fuselage + wing/shoulder rails
            new JatmStation("EF-24G", "aim260_ef24_under", "ef24_amraamUnder", "1,2,3,4", count: 1),
            new JatmStation("EF-24G", "aim260_ef24_rail", "ef24_amraamRail", "5,6,7,8,9,10", count: 1),

            // F-16 (F-16V Block 70/72): wingtip/outboard + mid-wing AMRAAM rails
            new JatmStation("F-16", "aim260_f16_rail", "viper_amraamRail", "1,2,10,11", count: 1),
            new JatmStation("F-16", "aim260_f16_mid", "viper_amraamRail_hp3_9", "3,9", count: 1),
        };
    }
}
