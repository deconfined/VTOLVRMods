param(
    [string] $ModPath = "$PSScriptRoot\..\bin\Release\net472\IRGuidanceRealism.dll",
    [string] $Managed = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\VTOLVR_Data\Managed',
    [string] $Loader = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR Mod Loader\Managed'
)

$ErrorActionPreference = 'Stop'
$dllPath = (Resolve-Path -LiteralPath $ModPath).ProviderPath
$vtolManaged = (Resolve-Path -LiteralPath $Managed).ProviderPath
$modLoaderManaged = (Resolve-Path -LiteralPath $Loader).ProviderPath

$code = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

public static class IrGuidanceVerifier
{
    private static string _vtolDir;
    private static string _loaderDir;
    private static readonly HashSet<string> _resolving = new HashSet<string>();

    private static Assembly OnResolve(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name;
        if (name == "mscorlib" || name == "System" || name == "System.Core" || name == "netstandard")
            return null;
        if (!_resolving.Add(name))
            return null;
        try
        {
            string p1 = Path.Combine(_vtolDir, name + ".dll");
            if (File.Exists(p1)) return Assembly.LoadFrom(p1);
            string p2 = Path.Combine(_loaderDir, name + ".dll");
            if (File.Exists(p2)) return Assembly.LoadFrom(p2);
            return null;
        }
        finally
        {
            _resolving.Remove(name);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("ASSERTION FAILED: " + message);
    }

    public static void Run(string dllPath, string vtolDir, string loaderDir)
    {
        _vtolDir = vtolDir;
        _loaderDir = loaderDir;
        AppDomain.CurrentDomain.AssemblyResolve += OnResolve;

        Assembly gameAsm = Assembly.LoadFrom(Path.Combine(vtolDir, "Assembly-CSharp.dll"));
        Assembly modAsm = Assembly.LoadFrom(dllPath);

        // =====================================================================
        // 1. Harmony Mono-Safety Audit (Zero Transpilers, Zero out/ref __state)
        // =====================================================================
        int patchClasses = 0;
        foreach (Type t in modAsm.GetTypes())
        {
            object[] attrs = t.GetCustomAttributes(false);
            bool isPatch = false;
            foreach (object a in attrs)
            {
                if (a.GetType().Name == "HarmonyPatch")
                {
                    isPatch = true;
                    break;
                }
            }
            if (!isPatch) continue;
            patchClasses++;

            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                Assert(m.Name != "Transpiler", t.Name + " uses Harmony Transpiler (breaks VTOL VR Mono!)");
                foreach (ParameterInfo p in m.GetParameters())
                {
                    Assert(!(p.Name == "__state" && (p.IsOut || p.ParameterType.IsByRef)),
                        t.Name + "." + m.Name + " uses ref/out __state (breaks VTOL VR Mono!)");
                }
            }
        }
        Assert(patchClasses == 5, "Expected 5 Harmony patch classes, found " + patchClasses);
        Console.WriteLine("[PASS] Harmony Mono-safety audit (5 patch classes, 0 Transpilers, 0 ref/out __state)");

        // =====================================================================
        // 2. Verify Reflection Bindings Against Real Assembly-CSharp.dll
        // =====================================================================
        Type hsType = gameAsm.GetType("HeatSeeker");
        Assert(hsType != null, "HeatSeeker type not found");
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags anyStat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        string[] hsFields = new[]
        {
            "myTransform", "lastTargetPosition", "<targetPosition>k__BackingField",
            "<targetVelocity>k__BackingField", "<seekerLock>k__BackingField",
            "<likelyTargetActor>k__BackingField", "localSeekerDirection",
            "lastParentForward", "visibleEmitters", "visEmittersCount", "visQueued"
        };
        foreach (string f in hsFields)
        {
            Assert(hsType.GetField(f, anyInst) != null, "Missing HeatSeeker field: " + f);
        }
        FieldInfo visUpdaterField = hsType.GetField("VisUpdater", anyStat);
        Assert(visUpdaterField != null, "Missing HeatSeeker.VisUpdater");
        Assert(visUpdaterField.FieldType.GetField("seekers", anyInst) != null, "Missing VisCheckUpdater.seekers");
        Assert(hsType.GetMethod("RotateSeekerHead", anyInst, null, new[] { typeof(bool) }, null) != null,
            "Missing HeatSeeker.RotateSeekerHead(bool)");

        Type tmType = gameAsm.GetType("TargetManager");
        Assert(tmType.GetField("CLOUDS_OCCLUDE_SENSOR", anyStat) != null, "Missing TargetManager.CLOUDS_OCCLUDE_SENSOR");
        Assert(tmType.GetField("CLOUD_OCCLUDE_SAMPLES", anyStat) != null, "Missing TargetManager.CLOUD_OCCLUDE_SAMPLES");

        Type cmFlareType = gameAsm.GetType("CMFlare");
        Assert(cmFlareType != null, "CMFlare type not found");
        Assert(cmFlareType.GetMethod("OnEnable", anyInst) != null, "Missing CMFlare.OnEnable");
        Assert(cmFlareType.GetMethod("OnDisable", anyInst) != null, "Missing CMFlare.OnDisable");
        Console.WriteLine("[PASS] All HeatSeeker, TargetManager, and CMFlare reflection bindings verified");

        // =====================================================================
        // 3. Pillar 1A: Tiered Solar IR Physics
        // =====================================================================
        Type phys = modAsm.GetType("IRGuidanceRealism.IrGuidancePhysics");
        Assert(phys != null, "IrGuidancePhysics type not found");

        MethodInfo atmM = phys.GetMethod("ComputeAtmosphericTransmittance", anyStat);
        MethodInfo cloudM = phys.GetMethod("ComputeCloudTransmittance", anyStat);
        MethodInfo tieredIrradM = phys.GetMethod("ComputeTieredSolarIrradiance", anyStat);
        MethodInfo sunHeatM = phys.GetMethod("ComputeSunPerceivedHeat", anyStat);
        MethodInfo glintHeatM = phys.GetMethod("ComputeWaterGlintPerceivedHeat", anyStat);
        MethodInfo blendM = phys.GetMethod("BlendDirectionalSourceIntoCentroid", anyStat);

        // Kasten-Young atmospheric transmittance
        float tHoriz = (float)atmM.Invoke(null, new object[] { 0.001f, 0f });
        float tLow = (float)atmM.Invoke(null, new object[] { 0.05f, 0f });
        float tZenith = (float)atmM.Invoke(null, new object[] { 1.0f, 0f });
        float tHighAlt = (float)atmM.Invoke(null, new object[] { 1.0f, 12000f });
        Assert(tHoriz == 0f, "Horizon transmittance should be 0");
        Assert(tLow > 0f && tLow < 0.25f, "Low sun transmittance out of range: " + tLow);
        Assert(Math.Abs(tZenith - 1.0f) < 0.02f, "Sea-level zenith should be ~1.0, got " + tZenith);
        Assert(tHighAlt > 1.10f && tHighAlt <= 1.20f, "High-altitude boost out of range: " + tHighAlt);

        // Tiered irradiance ordering across all real VTOL VR missiles:
        // ASF-SRM-RA > AIM-9E > MANPAD/ASF-SRM > AIM-9 > AIM-9+ ~= AIM-92 > AIRS-T > AIM-9X
        float irSrmRa = (float)tieredIrradM.Invoke(null, new object[] { false, 1.00f, 4.0f });
        float ir9E    = (float)tieredIrradM.Invoke(null, new object[] { false, 1.50f, 4.0f });
        float irMan   = (float)tieredIrradM.Invoke(null, new object[] { true,  1.00f, 4.0f });
        float ir9     = (float)tieredIrradM.Invoke(null, new object[] { true,  1.50f, 4.0f });
        float ir9P    = (float)tieredIrradM.Invoke(null, new object[] { true,  1.77f, 4.0f });
        float ir92    = (float)tieredIrradM.Invoke(null, new object[] { true,  1.50f, 3.0f });
        float irAirsT = (float)tieredIrradM.Invoke(null, new object[] { true,  2.00f, 3.0f });
        float ir9X    = (float)tieredIrradM.Invoke(null, new object[] { true,  6.00f, 2.25f });

        Assert(irSrmRa > ir9E, "ASF-SRM-RA should be more sun-sensitive than AIM-9E");
        Assert(ir9E > irMan * 2.0f, "SWIR AIM-9E should be >2x more sun-sensitive than all-aspect MANPAD");
        Assert(irMan > ir9 * 2.5f, "MANPAD should be much more sun-sensitive than AIM-9");
        Assert(ir9 > ir9P && ir9 > ir92, "AIM-9 should be more sun-sensitive than AIM-9+ and AIM-92");
        Assert(ir9P > irAirsT * 1.8f, "AIM-9+ should be significantly more sun-sensitive than IIR AIRS-T");
        Assert(irAirsT > ir9X * 20.0f, "AIRS-T should be >20x more sun-sensitive than AIM-9X (ccm=6)");

        // Verify bare sun lock still exceeds minThreshold (900) for ALL missiles including AIM-9X!
        float atm35 = (float)atmM.Invoke(null, new object[] { 0.5736f, 3000f });
        float sun9E   = (float)sunHeatM.Invoke(null, new object[] { 0f, 4.0f,  6000f*6000f,  false, 1.50f, 900f, 1f, 1f, atm35 });
        float sun9    = (float)sunHeatM.Invoke(null, new object[] { 0f, 4.0f,  7000f*7000f,  true,  1.50f, 900f, 1f, 1f, atm35 });
        float sunAirs = (float)sunHeatM.Invoke(null, new object[] { 0f, 3.0f, 10000f*10000f, true,  2.00f, 900f, 1f, 1f, atm35 });
        float sun9X   = (float)sunHeatM.Invoke(null, new object[] { 0f, 2.25f,10000f*10000f, true,  6.00f, 900f, 1f, 1f, atm35 });
        Assert(sun9E > 1000000f, "AIM-9E bare sun lock too weak: " + sun9E);
        Assert(sun9 > 200000f, "AIM-9 bare sun lock too weak: " + sun9);
        Assert(sunAirs > 100000f, "AIRS-T bare sun lock too weak: " + sunAirs);
        Assert(sun9X > 5000f && sun9X < 15000f, "AIM-9X bare sun lock out of target band (5k-15k): " + sun9X);

        // Verify direct crossover d50 against rear MIL FA-26B (H_rear = 1786 * 1.25 = 2232.5)
        double hMilRear = 1786.0 * 1.25;
        double d50_9E   = Math.Sqrt(hMilRear / (ir9E * atm35));
        double d50_9    = Math.Sqrt(hMilRear / (ir9 * atm35));
        double d50_Airs = Math.Sqrt(hMilRear / (irAirsT * atm35));
        double d50_9X   = Math.Sqrt(hMilRear / (ir9X * atm35));
        Assert(d50_9E > 350 && d50_9E < 550, "AIM-9E rear MIL d50 out of expected band: " + d50_9E);
        Assert(d50_9 > 1000 && d50_9 < 1400, "AIM-9 rear MIL d50 out of expected band: " + d50_9);
        Assert(d50_Airs > 1800 && d50_Airs < 2500, "AIRS-T rear MIL d50 out of expected band: " + d50_Airs);
        Assert(d50_9X > 9000, "AIM-9X rear MIL d50 should exceed 9 km: " + d50_9X);

        // Out-of-FOV and NaN checks
        Assert((float)sunHeatM.Invoke(null, new object[] { 4.1f, 4.0f, 49e6f, true, 1.5f, 900f, 1f, 1f, 1f }) == 0f, "Outside FOV must be 0");
        Assert((float)sunHeatM.Invoke(null, new object[] { float.NaN, 4.0f, 49e6f, true, 1.5f, 900f, 1f, 1f, 1f }) == 0f, "NaN angle must be 0");

        // Lever-arm-free centroid blending
        Vector3 wPos = new Vector3(0f, 0f, 1000f) * 1000f;
        float totW = 1000f;
        object[] bArgs = new object[] { Vector3.zero, new Vector3(0.05f, 0f, 1f), 1000f, 60000f, wPos, totW };
        bool blended = (bool)blendM.Invoke(null, bArgs);
        Assert(blended, "BlendDirectionalSourceIntoCentroid should succeed");
        Vector3 finalPos = (Vector3)bArgs[4] / (float)bArgs[5];
        Assert(Math.Abs(finalPos.magnitude - 1000f) < 5f, "50/50 sun/jet blend must NOT exhibit 60 km lever arm, got range=" + finalPos.magnitude);
        Console.WriteLine(string.Format("[PASS] Pillar 1A: Tiered solar IR (rear MIL d50: 9E={0:0}m, 9={1:0}m, AIRS-T={2:0}m, 9X={3:0}m)",
            d50_9E, d50_9, d50_Airs, d50_9X));

        // =====================================================================
        // 4. Pillar 1B: Specular Water Sun-Glint
        // =====================================================================
        float atmLowSea = (float)atmM.Invoke(null, new object[] { 0.25f, 0f });
        float glint9E = (float)glintHeatM.Invoke(null, new object[] { 0f, 4.0f, 36e6f, false, 1.50f, 1300f, 1f, 0.25f, 0.85f, atmLowSea });
        float glint9X = (float)glintHeatM.Invoke(null, new object[] { 0f, 2.25f, 100e6f, true, 6.00f, 1000f, 1f, 0.25f, 0.85f, atmLowSea });
        float glintHighSun9E = (float)glintHeatM.Invoke(null, new object[] { 0f, 4.0f, 36e6f, false, 1.50f, 1300f, 1f, 0.90f, 0.85f, 1.0f });
        Assert(glint9E > 10000f, "AIM-9E should see strong low-angle ocean sun-glint, got " + glint9E);
        Assert(glint9X == 0f, "AIM-9X must completely reject water sun-glint, got " + glint9X);
        Assert(glint9E > glintHighSun9E, "Grazing low-sun Fresnel glint should exceed overhead sun glint");
        Console.WriteLine("[PASS] Pillar 1B: Specular water sun-glint Fresnel & generation rejection");

        // =====================================================================
        // 5. Pillar 2: Realistic Aspect IR & Mach Aerodynamic Skin Heating
        // =====================================================================
        MethodInfo aspectM = phys.GetMethod("ComputeStandardAircraftAspectMultiplier", anyStat);
        MethodInfo sosM    = phys.GetMethod("ComputeSpeedOfSound", anyStat);
        MethodInfo skinM   = phys.GetMethod("ComputeAeroSkinHeat", anyStat);

        float aspFront = (float)aspectM.Invoke(null, new object[] { -1.0f });
        float aspSide  = (float)aspectM.Invoke(null, new object[] {  0.0f });
        float aspRear  = (float)aspectM.Invoke(null, new object[] {  1.0f });
        Assert(Math.Abs(aspFront - 0.35f) < 1e-4f, "Front aspect must be 0.35, got " + aspFront);
        Assert(Math.Abs(aspSide  - 0.60f) < 1e-4f, "Side aspect must be 0.60, got " + aspSide);
        Assert(Math.Abs(aspRear  - 1.25f) < 1e-4f, "Rear aspect must be 1.25, got " + aspRear);

        float sosSL = (float)sosM.Invoke(null, new object[] { 0f });
        float sos11 = (float)sosM.Invoke(null, new object[] { 11000f });
        Assert(Math.Abs(sosSL - 340.3f) < 1.0f, "ISA sea-level speed of sound expected ~340.3, got " + sosSL);
        Assert(Math.Abs(sos11 - 295.1f) < 1.0f, "ISA tropopause speed of sound expected ~295.1, got " + sos11);

        float skinSub = (float)skinM.Invoke(null, new object[] { 150f, 3000f });
        float skinM09 = (float)skinM.Invoke(null, new object[] { 0.9f * 328.4f, 3000f });
        float skinM16 = (float)skinM.Invoke(null, new object[] { 1.6f * 299.5f, 10000f });
        Assert(skinSub == 0f, "Subsonic <= M 0.50 skin heating must be 0, got " + skinSub);
        Assert(skinM09 > 50f && skinM09 < 200f, "M 0.9 skin heat out of band: " + skinM09);
        Assert(skinM16 > 500f && skinM16 < 1000f, "M 1.6 skin heat out of band: " + skinM16);
        Console.WriteLine(string.Format("[PASS] Pillar 2: Aspect IR (0.35/0.60/1.25) & Mach skin heating (M0.9={0:0}, M1.6={1:0})", skinM09, skinM16));

        // =====================================================================
        // 6. Pillar 3: Continuous Cloud, Rain, Fog & Altitude IR Extinction
        // =====================================================================
        MethodInfo weatherM = phys.GetMethod("ComputeAtmosphericWeatherTransmittance", anyStat);
        MethodInfo weatherOnlyM = phys.GetMethod("ComputeWeatherOnlyTransmittance", anyStat);

        float cClear = (float)cloudM.Invoke(null, new object[] { 0f });
        float cThin  = (float)cloudM.Invoke(null, new object[] { 1.0f });
        float cThick = (float)cloudM.Invoke(null, new object[] { 2.5f });
        float cCut   = (float)cloudM.Invoke(null, new object[] { 3.2f });
        Assert(cClear == 1f, "Clear cloud trans must be 1");
        Assert(cThin > 0.35f && cThin < 0.48f, "Thin cloud trans out of band: " + cThin);
        Assert(cThick > 0.08f && cThick < 0.15f, "Thick cloud trans out of band: " + cThick);
        Assert(cCut == 0f, "Cloud >= 3.2 must be occluded (0)");

        // Clear-air altitude effect (5 km slant)
        float wSL   = (float)weatherM.Invoke(null, new object[] { 100f, 100f, 5000f, 0f, 2000f, 0.00008f, 1200f, 1000f });
        float wMid  = (float)weatherM.Invoke(null, new object[] { 2500f, 2500f, 5000f, 0f, 2000f, 0.00008f, 1200f, 1000f });
        float wHigh = (float)weatherM.Invoke(null, new object[] { 10000f, 10000f, 5000f, 0f, 2000f, 0.00008f, 1200f, 1000f });
        Assert(wSL < wMid && wMid < wHigh, "Altitude transmittance must increase SL < Mid < High");
        Assert(Math.Abs(wMid - 1.0f) < 0.01f, "Nominal 2500 m clear air should normalize to 1.0, got " + wMid);

        // Rain below cloud deck vs clear above cloud deck (4 km range, cloudTop = 1800 m)
        float wRainBelow = (float)weatherM.Invoke(null, new object[] { 800f, 800f, 4000f, 1.0f, 1800f, 0.00008f, 1200f, 1000f });
        float wRainAbove = (float)weatherM.Invoke(null, new object[] { 3000f, 3000f, 4000f, 1.0f, 1800f, 0.00008f, 1200f, 1000f });
        Assert(wRainBelow < 0.55f, "Heavy rain at 4 km should cut IR signal strongly, got " + wRainBelow);
        Assert(wRainAbove > 1.0f, "Above cloud deck must have zero rain attenuation, got " + wRainAbove);

        // OverCloud 'Foggy' preset (fogD=0.655 -> fogVisSigma=0.00115) vs 'Scattered' (0.00008)
        float wFoggy = (float)weatherOnlyM.Invoke(null, new object[] { 200f, 200f, 2500f, 0f, 500f, 0.00115f, 400f, 200f });
        float wScat  = (float)weatherOnlyM.Invoke(null, new object[] { 200f, 200f, 2500f, 0f, 500f, 0.00008f, 400f, 200f });
        Assert(wScat == 1.0f, "Scattered baseline haze must yield 1.0 weather-only transmittance");
        Assert(wFoggy < 0.45f && wFoggy > 0.25f, "Foggy preset at 2.5 km expected ~0.35 trans, got " + wFoggy);
        Console.WriteLine(string.Format("[PASS] Pillar 3: Weather extinction (rain4km={0:0.00}, fog2.5km={1:0.00}, SL={2:0.00}, High={3:0.00})",
            wRainBelow, wFoggy, wSL, wHigh));

        // =====================================================================
        // 7. Pillar 4: MTV Flare Burn Curve & Kinematic Velocity-Gate IRCCM
        // =====================================================================
        MethodInfo flareBurnM = phys.GetMethod("ComputeFlareBurnMultiplier", anyStat);
        MethodInfo kinGateM   = phys.GetMethod("ComputeKinematicIrccmDivisor", anyStat);

        float fbInit  = (float)flareBurnM.Invoke(null, new object[] { 0.00f, 7.0f });
        float fbPeak  = (float)flareBurnM.Invoke(null, new object[] { 0.15f, 7.0f });
        float fbMid   = (float)flareBurnM.Invoke(null, new object[] { 3.00f, 7.0f });
        float fbLate  = (float)flareBurnM.Invoke(null, new object[] { 6.80f, 7.0f });
        Assert(fbPeak > 1.35f && fbPeak > fbInit && fbPeak > fbMid && fbMid > fbLate,
            "Flare curve must bloom then taper smoothly");
        Assert(fbLate < 0.35f, "Late burnout flare must taper strongly, got " + fbLate);

        // Kinematic velocity gate
        float kgManpad = (float)kinGateM.Invoke(null, new object[] { true,  1.00f, 280f, 150f });
        float kg9E     = (float)kinGateM.Invoke(null, new object[] { false, 1.50f, 280f, 150f });
        float kgHover  = (float)kinGateM.Invoke(null, new object[] { true,  6.00f,  20f, 150f });
        float kgFresh  = (float)kinGateM.Invoke(null, new object[] { true,  6.00f, 280f,  15f });
        float kgAim9   = (float)kinGateM.Invoke(null, new object[] { true,  1.50f, 280f, 120f });
        float kgAirsT  = (float)kinGateM.Invoke(null, new object[] { true,  2.00f, 280f, 120f });
        float kgAim9X  = (float)kinGateM.Invoke(null, new object[] { true,  6.00f, 280f, 120f });

        Assert(kgManpad == 1f && kg9E == 1f, "MANPAD and AIM-9E must NOT have kinematic velocity gating");
        Assert(kgHover == 1f, "Hovering slow target must not trigger kinematic gate");
        Assert(kgFresh == 1f, "Fresh flare with small deltaV must pass velocity gate");
        Assert(kgAim9 > 1.8f && kgAirsT > kgAim9 && kgAim9X > kgAirsT,
            "Kinematic gate rejection must scale strictly: AIM-9 < AIRS-T < AIM-9X");
        Console.WriteLine(string.Format("[PASS] Pillar 4: Flare bloom ({0:0.00}x) & kinematic IRCCM (dv=120m/s: 9={1:0.00}x, AIRS-T={2:0.00}x, 9X={3:0.00}x)",
            fbPeak, kgAim9, kgAirsT, kgAim9X));

        // =====================================================================
        // 8. Pillar 5: Look-Down Thermal Ground Clutter vs Cold-Sky Contrast
        // =====================================================================
        MethodInfo clutterM = phys.GetMethod("ComputeBackgroundClutterMultiplier", anyStat);

        float clUp     = (float)clutterM.Invoke(null, new object[] {  0.35f, true,  0.7f, true,  1.5f });
        float clLevel  = (float)clutterM.Invoke(null, new object[] {  0.00f, true,  0.7f, true,  1.5f });
        float clDn9E   = (float)clutterM.Invoke(null, new object[] { -0.55f, true,  0.7f, false, 1.5f });
        float clDn9    = (float)clutterM.Invoke(null, new object[] { -0.55f, true,  0.7f, true,  1.5f });
        float clDnAirs = (float)clutterM.Invoke(null, new object[] { -0.55f, true,  0.7f, true,  2.0f });
        float clDn9X   = (float)clutterM.Invoke(null, new object[] { -0.55f, true,  0.7f, true,  6.0f });
        float clNight  = (float)clutterM.Invoke(null, new object[] { -0.55f, false, 0.0f, true,  1.5f });

        Assert(Math.Abs(clUp - 0.90f) < 1e-4f, "Cold-sky look-up factor should be 0.90, got " + clUp);
        Assert(clLevel == 1.0f, "Level look factor must be 1.0");
        Assert(clDn9E > clDn9 && clDn9 > clDnAirs && clDnAirs > clDn9X && clDn9X > 1.05f,
            "Look-down clutter must decrease with seeker generation: 9E > 9 > AIRS-T > 9X");
        Assert(clNight < clDn9 && clNight > 1.05f, "Nighttime look-down clutter must be milder than daytime");
        Console.WriteLine(string.Format("[PASS] Pillar 5: Background clutter (up={0:0.00}x, day-down 9E={1:0.00}x, 9={2:0.00}x, AIRS-T={3:0.00}x, 9X={4:0.00}x)",
            clUp, clDn9E, clDn9, clDnAirs, clDn9X));

        // =====================================================================
        // 9. SeekerGuidanceState Per-Emitter Transmittance Bookkeeping
        // =====================================================================
        Type stateType = modAsm.GetType("IRGuidanceRealism.IRGuidanceRealismLogic+SeekerGuidanceState");
        Assert(stateType != null, "SeekerGuidanceState type not found");
        MethodInfo forM = stateType.GetMethod("For", anyStat);
        MethodInfo relM = stateType.GetMethod("Release", anyStat);
        MethodInfo setM = stateType.GetMethod("SetEmitterCloudTrans", anyInst);
        MethodInfo getM = stateType.GetMethod("GetEmitterCloudTrans", anyInst);
        MethodInfo rstM = stateType.GetMethod("ResetEmitterCloudTrans", anyInst);

        object owner = new object();
        object st = forM.Invoke(null, new object[] { owner });
        setM.Invoke(st, new object[] { 0, 0.42f });
        setM.Invoke(st, new object[] { 3, 0.77f });
        Assert(Math.Abs((float)getM.Invoke(st, new object[] { 0 }) - 0.42f) < 1e-5f, "Index 0 trans mismatch");
        Assert(Math.Abs((float)getM.Invoke(st, new object[] { 1 }) - 1.00f) < 1e-5f, "Unset gap index should default to 1.0");
        Assert(Math.Abs((float)getM.Invoke(st, new object[] { 3 }) - 0.77f) < 1e-5f, "Index 3 trans mismatch");
        Assert(Math.Abs((float)getM.Invoke(st, new object[] { 99 }) - 1.00f) < 1e-5f, "Out-of-bounds index should default to 1.0");
        rstM.Invoke(st, null);
        Assert(Math.Abs((float)getM.Invoke(st, new object[] { 0 }) - 1.00f) < 1e-5f, "Post-reset index should default to 1.0");
        relM.Invoke(null, new object[] { owner });
        Console.WriteLine("[PASS] SeekerGuidanceState emitter transmittance cache and lifecycle cleanup");

        // =====================================================================
        // 10. Edge-Case & NaN Resilience Across All 5 Pillars
        // =====================================================================
        MethodInfo fracM = phys.GetMethod("ComputeFractionBelowAltitude", anyStat);
        Assert((float)fracM.Invoke(null, new object[] { 500f, 900f, 1500f }) == 1f, "Both below ceiling must be 1");
        Assert((float)fracM.Invoke(null, new object[] { 2000f, 3000f, 1500f }) == 0f, "Both above ceiling must be 0");
        float straddle = (float)fracM.Invoke(null, new object[] { 1000f, 2000f, 1500f });
        Assert(Math.Abs(straddle - 0.5f) < 1e-4f, "Symmetric straddle must be 0.5, got " + straddle);

        Assert(!float.IsNaN((float)aspectM.Invoke(null, new object[] { float.NaN })), "Aspect NaN guard failed");
        Assert((float)skinM.Invoke(null, new object[] { float.NaN, 1000f }) == 0f, "AeroSkin NaN guard failed");
        Assert((float)skinM.Invoke(null, new object[] { -500f, -100f }) == 0f, "AeroSkin negative guard failed");
        Assert((float)cloudM.Invoke(null, new object[] { float.NaN }) == 0f, "Cloud NaN guard failed");
        Assert((float)weatherM.Invoke(null, new object[] { float.NaN, 1000f, float.NaN, 1f, 2000f, 0.001f, 1000f, 500f }) == 1f, "Weather NaN guard failed");
        Assert((float)flareBurnM.Invoke(null, new object[] { float.NaN, 7f }) == 1f, "FlareBurn NaN guard failed");
        Assert((float)kinGateM.Invoke(null, new object[] { true, float.NaN, 300f, 150f }) == 1f, "KinGate NaN guard failed");
        Assert((float)clutterM.Invoke(null, new object[] { float.NaN, true, float.NaN, true, 1.5f }) == 1f, "Clutter NaN guard failed");
        Console.WriteLine("[PASS] All NaN/Infinity/boundary edge-case guards verified");

        Console.WriteLine("\nALL IR GUIDANCE REALISM TESTS PASSED!");
    }
}
'@

$references = @(Join-Path $vtolManaged 'UnityEngine.CoreModule.dll')
# PowerShell 7 drops its implicit framework references when given a Unity assembly.
if ($PSEdition -eq 'Core') {
    # Unity's Vector3 still names the .NET Framework mscorlib facade.
    $references += 'mscorlib.dll', 'System.Collections.dll', 'System.Console.dll', 'System.Runtime.dll', 'netstandard.dll'
}
Add-Type -TypeDefinition $code -ReferencedAssemblies $references

[void][System.Reflection.Assembly]::LoadFrom((Join-Path $vtolManaged 'UnityEngine.CoreModule.dll'))
[IrGuidanceVerifier]::Run($dllPath, $vtolManaged, $modLoaderManaged)
