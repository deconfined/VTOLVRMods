using System;
using UnityEngine;

namespace IRGuidanceRealism
{
    /// <summary>
    /// Pure mathematical physics engine for IRGuidanceRealism:
    ///   1. Seeker-generation tiered solar IR locking, sun-spoofing, and specular water sun-glint.
    ///   2. Realistic airframe engine aspect masking and Mach aerodynamic stagnation skin heating.
    ///   3. Continuous cloud, rain, fog, and altitude water-vapor IR extinction.
    ///   4. MTV countermeasure flare burn-phase curves and kinematic velocity-gate IRCCM.
    ///   5. Look-down thermal background clutter versus cold-sky contrast.
    ///
    /// Kept strictly free of Unity native ECalls and Harmony types so every formula can be
    /// verified deterministically by the offline regression suite.
    /// </summary>
    internal static class IrGuidancePhysics
    {
        // --- Pillar 1: Solar IR & Water Sun-Glint ---

        /// <summary>
        /// Virtual sun distance in meters, matching VTOL VR's SunView.LateUpdate ray distance.
        /// </summary>
        internal const float SunRayDistance = 60000f;

        /// <summary>
        /// Minimum sin(elevation) (~0.29 deg) below which the solar disc is set/extinguished.
        /// </summary>
        internal const float MinSunElevationSin = 0.005f;

        /// <summary>
        /// Minimum sin(sun elevation) (~2.9 deg) for ocean specular sun-glint evaluation.
        /// </summary>
        internal const float MinGlintSunElevationSin = 0.05f;

        /// <summary>
        /// Maximum slant range (m) to the water surface for specular solar glint.
        /// </summary>
        internal const float MaxGlintRayDistance = 45000f;

        /// <summary>
        /// Base cooled MWIR (3-5 um) top-of-troposphere solar irradiance in VTOL VR heat/m^2
        /// units (for an 8 deg FOV, ccm=1.0 all-aspect seeker).
        /// </summary>
        internal const float SunBaseMwirIrradiance = 0.0045f;

        /// <summary>
        /// Uncooled SWIR (1-3 um) solar multiplier for legacy rear-aspect seekers (!allAspect,
        /// e.g. AIM-9E, ASF-SRM-RA) where the 5800 K solar spectrum dominates jet plume emission.
        /// </summary>
        internal const float SwirSolarMultiplier = 2.8f;

        /// <summary>
        /// Angular half-width (deg) of the solar disc core (~0.267 deg true radius).
        /// </summary>
        internal const float SolarDiscHalfAngleDeg = 0.30f;

        /// <summary>
        /// Half-angle (deg) of the atmospheric forward-scattered solar aureole/glare halo.
        /// </summary>
        internal const float SolarAureoleHalfDeg = 1.50f;

        /// <summary>
        /// Angular core and Cox-Munk rough-sea glitter cone half-angles (deg) for water sun-glint.
        /// </summary>
        internal const float GlintCoreHalfAngleDeg = 1.00f;
        internal const float GlintAureoleHalfDeg = 3.50f;

        private const double MwirVerticalOpticalDepth = 0.18;
        private const double AtmosphereScaleHeightMeters = 8500.0;
        private const float MaxHighAltitudeBoost = 1.20f;

        // --- Pillar 2: Aspect IR & Mach Aerodynamic Skin Heating ---

        /// <summary>
        /// Realistic standard fighter engine aspect multipliers (replacing vanilla's flat
        /// 1.00 / 0.75 / 1.25 StdAircraftAspectHeat while never overwriting custom AspectHeat
        /// assets such as F22A_2DNozzleAspectHeat or F45LiftFanHeat).
        /// </summary>
        internal const float StandardAircraftFrontAspect = 0.35f;
        internal const float StandardAircraftSideAspect = 0.60f;
        internal const float StandardAircraftRearAspect = 1.25f;

        /// <summary>
        /// Mach onset above which aerodynamic stagnation heating produces meaningful MWIR skin
        /// emission for cooled all-aspect seekers.
        /// </summary>
        internal const float AeroSkinMachOnset = 0.50f;
        internal const float AeroSkinHeatScale = 650f;

        // --- Pillar 3: Continuous Cloud, Rain, Fog & Altitude IR Extinction ---

        /// <summary>
        /// OverCloud volumetric cloud optical depth hard cutoff, matching HeatSeeker.VisCheck.
        /// </summary>
        internal const float CloudHardCutoff = 3.2f;

        /// <summary>
        /// Beer-Lambert MWIR cloud optical extinction coefficient.
        /// </summary>
        internal const float CloudExtinctionCoeff = 0.90f;

        /// <summary>
        /// Transmittance floor below which cloud-attenuated energy is treated as occluded.
        /// </summary>
        internal const float CloudMinTransmittance = 0.02f;

        /// <summary>
        /// Heavy rain (precipitation = 1.0) MWIR extinction per meter (0.18 / km).
        /// </summary>
        internal const float RainExtinctionPerMeter = 0.00018f;

        /// <summary>
        /// OverCloud clear-sky ('Scattered') baseline fogDensity^16 visual extinction per meter.
        /// Only fog denser than this baseline causes additional fog IR extinction.
        /// </summary>
        internal const float BaselineFogVisSigma = 0.00008f;

        /// <summary>
        /// Ratio of MWIR (3-5 um) extinction to visible extinction in water-droplet fog.
        /// </summary>
        internal const float FogMwirToVisRatio = 0.35f;

        /// <summary>
        /// Sea-level clear-air H2O/CO2 MWIR extinction per meter (0.045 / km), normalized to
        /// nominal 2500 m combat altitude so vanilla mid-alt balance is preserved while low humid
        /// air slightly reduces range and cold dry high-altitude air increases range.
        /// </summary>
        internal const float ClearAirSeaLevelExtinction = 0.000045f;
        internal const float ClearAirWaterVaporScaleHeight = 4500f;
        internal const float ClearAirReferenceAltitude = 2500f;

        // --- Pillar 4: Flare Burn Curve & Kinematic Velocity-Gate IRCCM ---

        internal const float KinematicGateMinCcm = 1.05f;
        internal const float KinematicGateCcmSpan = 1.45f;
        internal const float KinematicGateMinTrackedSpeed = 45f;
        internal const float KinematicGateDeltaVOnset = 25f;
        internal const float KinematicGateStrength = 3.5f;
        internal const float KinematicGateMaxDivisor = 25f;

        // --- Pillar 5: Look-Down Background Clutter vs Cold-Sky Contrast ---

        internal const float ColdSkyMinThresholdFactor = 0.90f;
        internal const float LookDownMaxClutterGain = 0.85f;

        // =====================================================================
        // Pillar 1: Tiered Solar IR & Specular Water Sun-Glint
        // =====================================================================

        /// <summary>
        /// Clear-sky MWIR atmospheric transmittance using the Kasten-Young (1989) optical airmass
        /// formula scaled by altitude pressure. Normalized to 1.0 at sea-level zenith.
        /// </summary>
        internal static float ComputeAtmosphericTransmittance(float sinElevation, float altitudeMeters)
        {
            if (IsBadFloat(sinElevation) || sinElevation <= MinSunElevationSin)
                return 0f;

            double sinClamped = sinElevation > 1f ? 1.0 : sinElevation;
            double elevDeg = Math.Asin(sinClamped) * (180.0 / Math.PI);
            double denom = sinClamped + 0.50572 * Math.Pow(elevDeg + 6.07995, -1.6364);
            if (denom <= 1e-6)
                return 0f;

            double airmassSeaLevel = 1.0 / denom;
            double clampedAlt = (IsBadFloat(altitudeMeters) || altitudeMeters < 0f) ? 0.0 : altitudeMeters;
            double pressureScale = Math.Exp(-clampedAlt / AtmosphereScaleHeightMeters);
            double effectiveAirmass = airmassSeaLevel * pressureScale;

            double transmittance = Math.Exp(-MwirVerticalOpticalDepth * (effectiveAirmass - 1.0));
            if (transmittance <= 0.0 || double.IsNaN(transmittance) || double.IsInfinity(transmittance))
                return 0f;
            if (transmittance > MaxHighAltitudeBoost)
                return MaxHighAltitudeBoost;

            return (float)transmittance;
        }

        /// <summary>
        /// Effective tiered solar irradiance (heat/m^2 before sens^2 and off-axis response) derived
        /// purely from physical seeker characteristics (allAspect, ccm, seekerFOV):
        ///   - Legacy rear-aspect SWIR (!allAspect): high solar sensitivity, weak solar CCM.
        ///   - All-aspect cooled MWIR -> modern IIR: steep ccm^2.6 + narrow-IFOV rejection.
        /// </summary>
        internal static float ComputeTieredSolarIrradiance(bool allAspect, float ccm, float halfFovDeg)
        {
            if (IsBadFloat(ccm) || IsBadFloat(halfFovDeg) || halfFovDeg <= 0f)
                return 0f;

            double c = ccm > 1f ? ccm : 1.0;
            if (!allAspect)
            {
                return (float)(SunBaseMwirIrradiance * SwirSolarMultiplier / Math.Sqrt(c));
            }

            double fullFov = halfFovDeg * 2.0;
            double fovRatio = fullFov / 8.0;
            if (fovRatio < 0.35) fovRatio = 0.35;
            if (fovRatio > 1.0) fovRatio = 1.0;

            double fovFactor = Math.Pow(fovRatio, 1.5);
            double ccmReject = Math.Pow(c, 2.6);
            return (float)(SunBaseMwirIrradiance * fovFactor / ccmReject);
        }

        /// <summary>
        /// Computes the sun's perceived heat weight in HeatSeeker.TrackHeat() units.
        /// Returns 0 if outside seeker FOV, occluded, or below effectiveMinThreshold.
        /// </summary>
        internal static float ComputeSunPerceivedHeat(
            float angleDeg,
            float halfFovDeg,
            float sensSq,
            bool allAspect,
            float ccm,
            float effectiveMinThreshold,
            float effectiveSunIntensity,
            float cloudTransmittance,
            float atmTransmittance)
        {
            if (IsBadFloat(angleDeg) || angleDeg < 0f || angleDeg >= halfFovDeg)
                return 0f;
            if (IsBadFloat(halfFovDeg) || halfFovDeg <= 0f || IsBadFloat(sensSq) || sensSq <= 0f)
                return 0f;

            float envFactor = effectiveSunIntensity * cloudTransmittance * atmTransmittance;
            if (IsBadFloat(envFactor) || envFactor <= 0f)
                return 0f;

            float tieredIrrad = ComputeTieredSolarIrradiance(allAspect, ccm, halfFovDeg);
            if (tieredIrrad <= 0f)
                return 0f;

            float perceived = tieredIrrad * envFactor * sensSq;
            perceived /= ComputeVanillaOffAxisDivisor(angleDeg, halfFovDeg);

            if (angleDeg > SolarDiscHalfAngleDeg)
            {
                float excess = (angleDeg - SolarDiscHalfAngleDeg) / SolarAureoleHalfDeg;
                perceived /= (1f + excess * excess);
            }

            if (IsBadFloat(perceived) || perceived < effectiveMinThreshold)
                return 0f;

            return perceived;
        }

        /// <summary>
        /// Computes perceived IR weight of specular solar reflection (glint) off open water.
        /// Uses Fresnel grazing-angle boost and a wider Cox-Munk sea-surface glitter cone.
        /// Strongly suppressed on modern IIR seekers while affecting older SWIR/early MWIR seekers
        /// looking down over sunlit ocean near low sun angles.
        /// </summary>
        internal static float ComputeWaterGlintPerceivedHeat(
            float angleDeg,
            float halfFovDeg,
            float sensSq,
            bool allAspect,
            float ccm,
            float effectiveMinThreshold,
            float effectiveSunIntensity,
            float sunElevSin,
            float glintPathTransmittance,
            float atmTransmittance)
        {
            if (IsBadFloat(angleDeg) || angleDeg < 0f || angleDeg >= halfFovDeg)
                return 0f;
            if (IsBadFloat(halfFovDeg) || halfFovDeg <= 0f || IsBadFloat(sensSq) || sensSq <= 0f)
                return 0f;
            if (IsBadFloat(sunElevSin) || sunElevSin <= MinGlintSunElevationSin)
                return 0f;

            float envFactor = effectiveSunIntensity * glintPathTransmittance * atmTransmittance;
            if (IsBadFloat(envFactor) || envFactor <= 0f)
                return 0f;

            // Fresnel grazing boost: overhead ~4%, 30 deg ~8%, 10 deg sunset ~14% of direct sun.
            double elevClamped = sunElevSin > 1f ? 1.0 : sunElevSin;
            double grazing = 1.0 - elevClamped;
            float fresnel = (float)(0.04 + 0.14 * grazing * grazing * grazing);

            float tieredIrrad = ComputeTieredSolarIrradiance(allAspect, ccm, halfFovDeg);
            if (tieredIrrad <= 0f)
                return 0f;

            // Extended surface clutter is rejected even more strongly by modern all-aspect/IIR seekers.
            if (allAspect && ccm > 1f)
            {
                tieredIrrad /= (float)Math.Pow(ccm, 0.8);
            }

            float perceived = tieredIrrad * fresnel * envFactor * sensSq;
            perceived /= ComputeVanillaOffAxisDivisor(angleDeg, halfFovDeg);

            if (angleDeg > GlintCoreHalfAngleDeg)
            {
                float excess = (angleDeg - GlintCoreHalfAngleDeg) / GlintAureoleHalfDeg;
                perceived /= (1f + excess * excess);
            }

            if (IsBadFloat(perceived) || perceived < effectiveMinThreshold)
                return 0f;

            return perceived;
        }

        /// <summary>
        /// Blends a distant directional source (the sun or a distant water glint point) into
        /// HeatSeeker.TrackHeat()'s weighted centroid without introducing a huge Cartesian
        /// lever-arm distortion against nearby aircraft emitters.
        /// </summary>
        internal static bool BlendDirectionalSourceIntoCentroid(
            Vector3 seekerPos,
            Vector3 sourceDir,
            float sourceWeight,
            float sourceRange,
            ref Vector3 weightedPos,
            ref float totalWeight)
        {
            if (IsBadFloat(sourceWeight) || sourceWeight <= 0f)
                return false;

            float dirSqr = sourceDir.sqrMagnitude;
            if (IsBadFloat(dirSqr) || dirSqr < 1e-6f)
                return false;

            Vector3 sourceUnit = sourceDir / (float)Math.Sqrt(dirSqr);
            float safeRange = (IsBadFloat(sourceRange) || sourceRange <= 100f) ? SunRayDistance : sourceRange;

            if (IsBadFloat(totalWeight) || totalWeight <= 0f)
            {
                weightedPos = (seekerPos + sourceUnit * safeRange) * sourceWeight;
                totalWeight = sourceWeight;
                return true;
            }

            Vector3 emitterCentroid = weightedPos / totalWeight;
            Vector3 toEmitter = emitterCentroid - seekerPos;
            float emitterDistSqr = toEmitter.sqrMagnitude;
            if (IsBadFloat(emitterDistSqr) || emitterDistSqr <= 1e-6f)
            {
                weightedPos = (seekerPos + sourceUnit * safeRange) * sourceWeight;
                totalWeight = sourceWeight;
                return true;
            }

            float emitterDist = (float)Math.Sqrt(emitterDistSqr);
            Vector3 emitterUnit = toEmitter / emitterDist;

            float newTotal = totalWeight + sourceWeight;
            float sourceFrac = sourceWeight / newTotal;

            // Energy-weighted angular centroid (pure unit vectors -> zero distance lever arm).
            Vector3 blendedDir = emitterUnit * (1f - sourceFrac) + sourceUnit * sourceFrac;
            float blendedSqr = blendedDir.sqrMagnitude;
            Vector3 finalUnit = blendedSqr > 1e-8f
                ? blendedDir / (float)Math.Sqrt(blendedSqr)
                : (sourceFrac >= 0.5f ? sourceUnit : emitterUnit);

            // Preserve aircraft range while aircraft dominates; smoothly extend once source takes over.
            float effectiveRange;
            if (sourceFrac <= 0.5f)
            {
                effectiveRange = emitterDist;
            }
            else
            {
                float t = (sourceFrac - 0.5f) * 2f;
                effectiveRange = emitterDist + (safeRange - emitterDist) * (t * t);
            }

            Vector3 finalPos = seekerPos + finalUnit * effectiveRange;
            weightedPos = finalPos * newTotal;
            totalWeight = newTotal;
            return true;
        }

        // =====================================================================
        // Pillar 2: Realistic Airframe Aspect IR & Mach Aerodynamic Skin Heating
        // =====================================================================

        /// <summary>
        /// Computes realistic standard aircraft engine aspect multiplier matching VTOL VR's
        /// AspectHeat.GetAspectMultiplier quadratic interpolation topology:
        ///   dot = Dot(aircraftForward, dirFromSeekerToTarget)
        ///   +1 (rear tailpipe) -> 1.25 | 0 (beam) -> 0.60 | -1 (head-on nose) -> 0.35
        /// </summary>
        internal static float ComputeStandardAircraftAspectMultiplier(float forwardDotObserveDir)
        {
            if (IsBadFloat(forwardDotObserveDir))
                return StandardAircraftSideAspect;

            float frontWeight = Clamp01(-forwardDotObserveDir);
            float rearWeight = Clamp01(forwardDotObserveDir);

            float frontBlended = Lerp(StandardAircraftSideAspect, StandardAircraftFrontAspect, frontWeight * frontWeight);
            return Lerp(frontBlended, StandardAircraftRearAspect, rearWeight * rearWeight);
        }

        /// <summary>
        /// Standard ISA speed of sound (m/s) at the given geometric altitude (m).
        /// </summary>
        internal static float ComputeSpeedOfSound(float altitudeMeters)
        {
            double alt = (IsBadFloat(altitudeMeters) || altitudeMeters < 0f) ? 0.0 : altitudeMeters;
            double tempK = 288.15 - 0.0065 * alt;
            if (tempK < 216.65)
                tempK = 216.65;
            return (float)Math.Sqrt(1.4 * 287.05 * tempK);
        }

        /// <summary>
        /// Computes all-aspect MWIR aerodynamic stagnation skin heating for a moving aircraft.
        /// Negligible at low subsonic speeds (<= Mach 0.50); grows quadratically with Mach above
        /// onset so supersonic head-on fighters stay lockable at medium range by all-aspect seekers.
        /// </summary>
        internal static float ComputeAeroSkinHeat(float trueAirspeedMps, float altitudeMeters)
        {
            if (IsBadFloat(trueAirspeedMps) || trueAirspeedMps <= 0f)
                return 0f;

            float speedOfSound = ComputeSpeedOfSound(altitudeMeters);
            float mach = trueAirspeedMps / speedOfSound;
            if (mach <= AeroSkinMachOnset)
                return 0f;

            double excess = mach - AeroSkinMachOnset;
            if (excess > 3.0)
                excess = 3.0;

            double alt = (IsBadFloat(altitudeMeters) || altitudeMeters < 0f) ? 0.0 : altitudeMeters;
            double altFactor = 0.65 + 0.35 * Math.Exp(-alt / 12000.0);
            return (float)(AeroSkinHeatScale * excess * excess * altFactor);
        }

        // =====================================================================
        // Pillar 3: Continuous Cloud, Rain, Fog & Altitude IR Extinction
        // =====================================================================

        /// <summary>
        /// Converts OverCloud's CloudVisibility optical depth into continuous Beer-Lambert MWIR
        /// transmittance, preserving VTOL VR's native 3.2 hard occlusion cutoff.
        /// </summary>
        internal static float ComputeCloudTransmittance(float opticalDepth)
        {
            if (IsBadFloat(opticalDepth) || opticalDepth >= CloudHardCutoff)
                return 0f;
            if (opticalDepth <= 0f)
                return 1f;

            float trans = (float)Math.Exp(-opticalDepth * CloudExtinctionCoeff);
            return trans < CloudMinTransmittance ? 0f : trans;
        }

        /// <summary>
        /// Computes the fraction [0..1] of a vertical segment [y0, y1] that lies below ceilingY.
        /// </summary>
        internal static float ComputeFractionBelowAltitude(float y0, float y1, float ceilingY)
        {
            if (IsBadFloat(y0) || IsBadFloat(y1) || IsBadFloat(ceilingY))
                return 0f;

            float low = y0 < y1 ? y0 : y1;
            float high = y0 < y1 ? y1 : y0;
            if (high <= ceilingY)
                return 1f;
            if (low >= ceilingY)
                return 0f;

            float span = high - low;
            if (span <= 1e-4f)
                return low <= ceilingY ? 1f : 0f;

            return Clamp01((ceilingY - low) / span);
        }

        /// <summary>
        /// Computes continuous atmospheric, precipitation, and fog MWIR transmittance along a
        /// finite slant path between seeker and target.
        /// </summary>
        internal static float ComputeAtmosphericWeatherTransmittance(
            float seekerAltMeters,
            float targetAltMeters,
            float distanceMeters,
            float precipitation,
            float cloudTopAltMeters,
            float fogVisSigma,
            float fogTopAltMeters,
            float fogFalloffMeters)
        {
            if (IsBadFloat(distanceMeters) || distanceMeters <= 0f)
                return 1f;

            double totalOpticalDepth = 0.0;

            // 1. Clear-air H2O/CO2 extinction relative to nominal 2500 m combat altitude.
            double sAlt = (IsBadFloat(seekerAltMeters) || seekerAltMeters < 0f) ? 0.0 : seekerAltMeters;
            double tAlt = (IsBadFloat(targetAltMeters) || targetAltMeters < 0f) ? 0.0 : targetAltMeters;
            double avgAlt = 0.5 * (sAlt + tAlt);
            double clampedDist = distanceMeters > 15000f ? 15000.0 : distanceMeters;

            double refSigma = ClearAirSeaLevelExtinction * Math.Exp(-ClearAirReferenceAltitude / ClearAirWaterVaporScaleHeight);
            double localSigma = ClearAirSeaLevelExtinction * Math.Exp(-avgAlt / ClearAirWaterVaporScaleHeight);
            totalOpticalDepth += (localSigma - refSigma) * clampedDist;

            // 2. Precipitation (rain) + fog extinction.
            totalOpticalDepth += ComputeWeatherOpticalDepth(
                seekerAltMeters,
                targetAltMeters,
                distanceMeters,
                precipitation,
                cloudTopAltMeters,
                fogVisSigma,
                fogTopAltMeters,
                fogFalloffMeters);

            double trans = Math.Exp(-totalOpticalDepth);
            if (double.IsNaN(trans) || double.IsInfinity(trans))
                return 1f;
            if (trans < 0.03)
                return 0.03f;
            if (trans > 1.25)
                return 1.25f;

            return (float)trans;
        }

        /// <summary>
        /// Computes precipitation (rain) and OverCloud fog MWIR transmittance without clear-air
        /// altitude differential (used on solar/glint paths where Kasten-Young airmass already
        /// models clear-air extinction).
        /// </summary>
        internal static float ComputeWeatherOnlyTransmittance(
            float seekerAltMeters,
            float targetAltMeters,
            float distanceMeters,
            float precipitation,
            float cloudTopAltMeters,
            float fogVisSigma,
            float fogTopAltMeters,
            float fogFalloffMeters)
        {
            if (IsBadFloat(distanceMeters) || distanceMeters <= 0f)
                return 1f;

            double weatherDepth = ComputeWeatherOpticalDepth(
                seekerAltMeters,
                targetAltMeters,
                distanceMeters,
                precipitation,
                cloudTopAltMeters,
                fogVisSigma,
                fogTopAltMeters,
                fogFalloffMeters);

            if (weatherDepth <= 0.0)
                return 1f;

            double trans = Math.Exp(-weatherDepth);
            if (double.IsNaN(trans) || double.IsInfinity(trans))
                return 1f;
            return trans < 0.03 ? 0.03f : (float)trans;
        }

        private static double ComputeWeatherOpticalDepth(
            float seekerAltMeters,
            float targetAltMeters,
            float distanceMeters,
            float precipitation,
            float cloudTopAltMeters,
            float fogVisSigma,
            float fogTopAltMeters,
            float fogFalloffMeters)
        {
            double depth = 0.0;

            if (!IsBadFloat(precipitation) && precipitation > 0.01f)
            {
                float pClamped = Clamp01(precipitation);
                float rainFrac = ComputeFractionBelowAltitude(seekerAltMeters, targetAltMeters, cloudTopAltMeters);
                if (rainFrac > 0f)
                {
                    depth += pClamped * RainExtinctionPerMeter * distanceMeters * rainFrac;
                }
            }

            if (!IsBadFloat(fogVisSigma) && fogVisSigma > BaselineFogVisSigma)
            {
                double excessVis = fogVisSigma - BaselineFogVisSigma;
                double fogIrSigma = excessVis * FogMwirToVisRatio;

                float falloff = (!IsBadFloat(fogFalloffMeters) && fogFalloffMeters > 200f) ? fogFalloffMeters : 200f;
                float w0 = ComputeFogAltitudeWeight(seekerAltMeters, fogTopAltMeters, falloff);
                float w1 = ComputeFogAltitudeWeight(targetAltMeters, fogTopAltMeters, falloff);
                float wMid = ComputeFogAltitudeWeight(0.5f * (seekerAltMeters + targetAltMeters), fogTopAltMeters, falloff);
                double fogWeight = (w0 + 2.0 * wMid + w1) * 0.25;

                if (fogWeight > 0.001)
                {
                    depth += fogIrSigma * distanceMeters * fogWeight;
                }
            }

            return depth;
        }

        private static float ComputeFogAltitudeWeight(float altMeters, float fogTopMeters, float falloffMeters)
        {
            if (IsBadFloat(altMeters) || IsBadFloat(fogTopMeters))
                return 0f;
            if (altMeters <= fogTopMeters)
                return 1f;

            double above = altMeters - fogTopMeters;
            return (float)Math.Exp(-above / falloffMeters);
        }

        // =====================================================================
        // Pillar 4: Flare Burn Curve & Kinematic Velocity-Gate IRCCM
        // =====================================================================

        /// <summary>
        /// Realistic MTV pyrotechnic flare intensity multiplier over its burn lifetime:
        /// rapid bright ignition bloom (0..0.75s) -> sustained burn -> smooth burnout tail-off.
        /// </summary>
        internal static float ComputeFlareBurnMultiplier(float ageSeconds, float flareLifeSeconds)
        {
            if (IsBadFloat(ageSeconds) || ageSeconds < 0f)
                return 1f;

            float life = (!IsBadFloat(flareLifeSeconds) && flareLifeSeconds > 1.5f) ? flareLifeSeconds : 7.0f;
            if (ageSeconds < 0.15f)
            {
                return 0.75f + (ageSeconds / 0.15f) * 0.65f;
            }
            if (ageSeconds < 0.75f)
            {
                return 1.40f - ((ageSeconds - 0.15f) / 0.60f) * 0.25f;
            }

            float taperStart = life * 0.65f;
            if (taperStart < 1.0f)
                taperStart = 1.0f;

            if (ageSeconds < taperStart)
            {
                return 1.15f - ((ageSeconds - 0.75f) / (taperStart - 0.75f)) * 0.30f;
            }
            if (ageSeconds < life)
            {
                float remain = life - taperStart;
                return remain > 0.05f
                    ? 0.85f - ((ageSeconds - taperStart) / remain) * 0.60f
                    : 0.25f;
            }

            return 0.25f;
        }

        /// <summary>
        /// Kinematic velocity-gate IRCCM suppression divisor applied to countermeasures when a
        /// modern all-aspect seeker (ccm > 1.05) is actively tracking a moving aircraft (> 45 m/s).
        /// Fresh flares still near aircraft velocity pass the gate; rapidly decelerating flares
        /// are progressively rejected, rewarding throttle-cut + jink + timely pre-flaring.
        /// </summary>
        internal static float ComputeKinematicIrccmDivisor(
            bool allAspect,
            float ccm,
            float trackedTargetSpeedMps,
            float deltaVMps)
        {
            if (!allAspect || IsBadFloat(ccm) || ccm <= KinematicGateMinCcm)
                return 1f;
            if (IsBadFloat(trackedTargetSpeedMps) || trackedTargetSpeedMps <= KinematicGateMinTrackedSpeed)
                return 1f;
            if (IsBadFloat(deltaVMps) || deltaVMps <= KinematicGateDeltaVOnset)
                return 1f;

            double genStrength = (ccm - KinematicGateMinCcm) / KinematicGateCcmSpan;
            if (genStrength > 1.0)
                genStrength = 1.0;

            double excessDv = (deltaVMps - KinematicGateDeltaVOnset) / 100.0;
            double divisor = 1.0 + genStrength * KinematicGateStrength * Math.Pow(excessDv, 1.4);
            if (double.IsNaN(divisor) || double.IsInfinity(divisor))
                return 1f;
            if (divisor > KinematicGateMaxDivisor)
                return KinematicGateMaxDivisor;

            return (float)divisor;
        }

        // =====================================================================
        // Pillar 5: Look-Down Thermal Clutter vs Cold-Sky Contrast
        // =====================================================================

        /// <summary>
        /// Multiplies HeatSeeker.minThreshold based on look elevation backdrop:
        ///   - Looking upward into cold sky: subtle contrast improvement (down to 0.90x).
        ///   - Looking downward against sunlit warm terrain/sea: elevated background clutter floor,
        ///     strongest on older SWIR/early MWIR seekers and heavily subtracted on modern IIR.
        /// </summary>
        internal static float ComputeBackgroundClutterMultiplier(
            float lookDirY,
            bool sunActive,
            float sunElevSin,
            bool allAspect,
            float ccm)
        {
            if (IsBadFloat(lookDirY))
                return 1f;

            // Cold-sky look-up contrast improvement (level -> +15 deg elevation).
            if (lookDirY > 0.02f)
            {
                float upFrac = Clamp01((lookDirY - 0.02f) / 0.24f);
                return Lerp(1f, ColdSkyMinThresholdFactor, upFrac);
            }

            // Look-down thermal terrain/surface clutter (below -1 deg -> full at -30 deg).
            if (lookDirY < -0.02f)
            {
                float downFrac = Clamp01((-lookDirY - 0.02f) / 0.48f);
                float safeSunSin = (sunActive && !IsBadFloat(sunElevSin)) ? Clamp01(sunElevSin) : 0f;
                float surfaceWarmth = sunActive ? (0.45f + 0.55f * safeSunSin) : 0.30f;

                double genClutter;
                if (!allAspect)
                {
                    genClutter = 1.0;
                }
                else
                {
                    double c = (!IsBadFloat(ccm) && ccm > 1f) ? ccm : 1.0;
                    genClutter = 1.0 / Math.Pow(c, 0.9);
                }

                return (float)(1.0 + LookDownMaxClutterGain * surfaceWarmth * genClutter * downFrac);
            }

            return 1f;
        }

        // =====================================================================
        // Shared Math Helpers
        // =====================================================================

        internal static float ComputeVanillaOffAxisDivisor(float angleDeg, float halfFovDeg)
        {
            float raw = 4f * angleDeg / halfFovDeg;
            if (raw < 0.25f) return 0.25f;
            if (raw > 4f) return 4f;
            return raw;
        }

        private static bool IsBadFloat(float v)
        {
            return float.IsNaN(v) || float.IsInfinity(v);
        }

        private static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            if (v > 1f) return 1f;
            return v;
        }

        private static float Lerp(float a, float b, float t)
        {
            return a + (b - a) * t;
        }
    }
}
