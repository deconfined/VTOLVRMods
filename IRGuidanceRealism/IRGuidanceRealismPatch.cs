using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using OC;
using UnityEngine;

namespace IRGuidanceRealism
{
    /// <summary>
    /// Integrates all five IR Guidance Realism pillars directly into VTOL VR's HeatSeeker:
    ///   1. Seeker-generation tiered solar IR locking/spoofing and specular ocean water sun-glint.
    ///   2. Realistic standard aircraft aspect IR masking (0.35 / 0.60 / 1.25) and supersonic Mach
    ///      aerodynamic stagnation skin heating, while never overwriting custom AspectHeat assets
    ///      (e.g. F22RealismMod's F22A_2DNozzleAspectHeat or vanilla F45LiftFanHeat).
    ///   3. Continuous OverCloud cloud, rain, fog, and altitude water-vapor IR attenuation on all
    ///      targets, flares, and solar paths (replacing vanilla's binary 3.2 cloud cutoff).
    ///   4. MTV pyrotechnic flare burn-phase curves and kinematic velocity-gate IRCCM on modern
    ///      all-aspect seekers.
    ///   5. Look-down sunlit terrain background clutter versus cold-sky contrast improvement.
    ///
    /// Strictly uses Mono-safe Harmony Prefix/Postfix patches (zero Transpilers, zero out/ref
    /// __state parameters) and zero per-frame heap allocations for VR performance.
    /// </summary>
    internal static class IRGuidanceRealismLogic
    {
        private const int MaxVisCacheAgeFrames = 15;
        private const float MaxVisCacheMoveSqrMeters = 250f * 250f;
        private const float LegacyMinSunIntensity = 0.35f;

        private static bool loggedTrackError;
        private static bool loggedVisError;
        private static bool loggedFirstSunResolve;

        private static class Fields
        {
            internal static readonly AccessTools.FieldRef<HeatSeeker, Transform> MyTransform;
            internal static readonly AccessTools.FieldRef<HeatSeeker, Vector3> LastTargetPosition;
            internal static readonly AccessTools.FieldRef<HeatSeeker, Vector3> TargetPositionBacking;
            internal static readonly AccessTools.FieldRef<HeatSeeker, Vector3> TargetVelocityBacking;
            internal static readonly AccessTools.FieldRef<HeatSeeker, float> SeekerLockBacking;
            internal static readonly AccessTools.FieldRef<HeatSeeker, Actor> LikelyTargetActorBacking;
            internal static readonly AccessTools.FieldRef<HeatSeeker, Vector3> LocalSeekerDirection;
            internal static readonly AccessTools.FieldRef<HeatSeeker, Vector3> LastParentForward;
            internal static readonly AccessTools.FieldRef<HeatSeeker, List<HeatEmitter>> VisibleEmitters;
            internal static readonly AccessTools.FieldRef<HeatSeeker, int> VisEmittersCount;
            internal static readonly AccessTools.FieldRef<HeatSeeker, bool> VisQueued;
            internal static readonly FieldInfo VisUpdaterField;
            internal static readonly FieldInfo VisUpdaterSeekersField;
            internal static readonly Action<HeatSeeker, bool> RotateSeekerHead;
            internal static readonly FieldInfo CloudsOccludeSensorField;
            internal static readonly FieldInfo CloudOccludeSamplesField;
            internal static readonly bool Available;

            static Fields()
            {
                try
                {
                    MyTransform = Bind<Transform>("myTransform");
                    LastTargetPosition = Bind<Vector3>("lastTargetPosition");
                    TargetPositionBacking = Bind<Vector3>("<targetPosition>k__BackingField");
                    TargetVelocityBacking = Bind<Vector3>("<targetVelocity>k__BackingField");
                    SeekerLockBacking = Bind<float>("<seekerLock>k__BackingField");
                    LikelyTargetActorBacking = Bind<Actor>("<likelyTargetActor>k__BackingField");
                    LocalSeekerDirection = Bind<Vector3>("localSeekerDirection");
                    LastParentForward = Bind<Vector3>("lastParentForward");
                    VisibleEmitters = Bind<List<HeatEmitter>>("visibleEmitters");
                    VisEmittersCount = Bind<int>("visEmittersCount");
                    VisQueued = Bind<bool>("visQueued");

                    const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    const BindingFlags anyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                    VisUpdaterField = typeof(HeatSeeker).GetField("VisUpdater", anyStatic)
                        ?? throw new MissingFieldException(typeof(HeatSeeker).FullName, "VisUpdater");

                    Type visUpdaterType = VisUpdaterField.FieldType;
                    VisUpdaterSeekersField = visUpdaterType.GetField("seekers", anyInstance)
                        ?? throw new MissingFieldException(visUpdaterType.FullName, "seekers");

                    MethodInfo rotateMethod = typeof(HeatSeeker).GetMethod(
                        "RotateSeekerHead",
                        anyInstance,
                        null,
                        new[] { typeof(bool) },
                        null) ?? throw new MissingMethodException(typeof(HeatSeeker).FullName, "RotateSeekerHead");

                    RotateSeekerHead = (Action<HeatSeeker, bool>)Delegate.CreateDelegate(
                        typeof(Action<HeatSeeker, bool>),
                        rotateMethod);

                    CloudsOccludeSensorField = AccessTools.Field(typeof(TargetManager), "CLOUDS_OCCLUDE_SENSOR");
                    CloudOccludeSamplesField = AccessTools.Field(typeof(TargetManager), "CLOUD_OCCLUDE_SAMPLES");
                    Available = true;
                }
                catch (Exception ex)
                {
                    Main.LogWarn("Patch disabled: could not bind HeatSeeker members. " + ex);
                }
            }

            private static AccessTools.FieldRef<HeatSeeker, T> Bind<T>(string name)
            {
                return AccessTools.FieldRefAccess<HeatSeeker, T>(name)
                    ?? throw new MissingFieldException(typeof(HeatSeeker).FullName, name);
            }

            internal static bool GetCloudsOccludeSensor()
            {
                if (CloudsOccludeSensorField == null)
                    return true;
                try
                {
                    object val = CloudsOccludeSensorField.GetValue(null);
                    return val is bool b ? b : true;
                }
                catch
                {
                    return true;
                }
            }

            internal static int GetCloudOccludeSamples()
            {
                if (CloudOccludeSamplesField == null)
                    return 8;
                try
                {
                    object val = CloudOccludeSamplesField.GetValue(null);
                    if (val is int n && n > 0)
                        return n;
                }
                catch
                {
                }
                return 8;
            }
        }

        internal sealed class SeekerGuidanceState
        {
            private static ConditionalWeakTable<object, SeekerGuidanceState> states =
                new ConditionalWeakTable<object, SeekerGuidanceState>();

            internal static SeekerGuidanceState For(object owner)
            {
                if (!states.TryGetValue(owner, out SeekerGuidanceState state))
                {
                    state = new SeekerGuidanceState();
                    states.Add(owner, state);
                }
                return state;
            }

            internal static void Release(object owner)
            {
                states.Remove(owner);
            }

            internal static void Clear()
            {
                states = new ConditionalWeakTable<object, SeekerGuidanceState>();
            }

            // Per-visible-emitter continuous cloud transmittance, parallel to HeatSeeker.visibleEmitters.
            private readonly List<float> emitterCloudTrans = new List<float>(16);
            public int EmitterCloudTransCount;

            // Sun visibility cache.
            public bool HasSunVis;
            public float SunCloudAndTerrainTrans;
            public int LastSunVisFrame;
            public Vector3 LastSunVisPos;

            // Specular water glint visibility cache.
            public bool HasGlintVis;
            public float GlintCloudAndTerrainTrans;
            public int LastGlintVisFrame;
            public Vector3 LastGlintVisPos;

            public void ResetEmitterCloudTrans()
            {
                EmitterCloudTransCount = 0;
            }

            public void SetEmitterCloudTrans(int index, float transmittance)
            {
                if (index < emitterCloudTrans.Count)
                {
                    emitterCloudTrans[index] = transmittance;
                }
                else
                {
                    while (emitterCloudTrans.Count < index)
                        emitterCloudTrans.Add(1f);
                    emitterCloudTrans.Add(transmittance);
                }
                if (index + 1 > EmitterCloudTransCount)
                    EmitterCloudTransCount = index + 1;
            }

            public float GetEmitterCloudTrans(int index)
            {
                return (index >= 0 && index < EmitterCloudTransCount && index < emitterCloudTrans.Count)
                    ? emitterCloudTrans[index]
                    : 1f;
            }
        }

        private struct EnvironmentSnapshot
        {
            public bool SunActive;
            public Vector3 DirectionToSun;
            public float EffectiveSunIntensity;

            public bool UseOverCloud;
            public bool CloudsOcclude;
            public int CloudSamples;
            public float Precipitation;
            public float CloudTopAlt;
            public float FogVisSigma;
            public float FogTopAlt;
            public float FogFalloff;

            public bool HasWater;
            public float WaterHeight;

            public AspectHeat StdAircraftAspectHeat;
        }

        // O(1) active CMFlare map (distinguishes pyrotechnic flares from static VehicleFires).
        private static readonly Dictionary<HeatEmitter, CMFlare> ActiveFlares =
            new Dictionary<HeatEmitter, CMFlare>(64);

        private static int cachedEnvFrame = -1;
        private static EnvironmentSnapshot cachedEnv;

        internal static void Cleanup()
        {
            SeekerGuidanceState.Clear();
            ActiveFlares.Clear();
            cachedEnvFrame = -1;
            cachedEnv = default(EnvironmentSnapshot);
            loggedTrackError = false;
            loggedVisError = false;
            loggedFirstSunResolve = false;
        }

        internal static void RegisterFlare(CMFlare flare)
        {
            if (Main.Instance == null || flare == null)
                return;

            HeatEmitter emitter = flare.heatEmitter;
            if (emitter != null)
            {
                ActiveFlares[emitter] = flare;
            }
        }

        internal static void UnregisterFlare(CMFlare flare)
        {
            if (flare == null)
                return;

            HeatEmitter emitter = flare.heatEmitter;
            if (emitter != null)
            {
                ActiveFlares.Remove(emitter);
            }
        }

        private static EnvironmentSnapshot GetEnvironmentSnapshot()
        {
            int frame = Time.frameCount;
            if (frame == cachedEnvFrame)
                return cachedEnv;

            cachedEnvFrame = frame;
            cachedEnv = ResolveEnvironmentUncached();
            return cachedEnv;
        }

        private static EnvironmentSnapshot ResolveEnvironmentUncached()
        {
            EnvironmentSnapshot env = default(EnvironmentSnapshot);

            bool hasWater = WaterPhysics.instance != null;
            float waterHeight = hasWater ? WaterPhysics.waterHeight : 0f;
            env.HasWater = hasWater;
            env.WaterHeight = waterHeight;
            env.StdAircraftAspectHeat = HeatHelper.GetStandardAircraftAspectHeat();
            env.CloudsOcclude = Fields.GetCloudsOccludeSensor();
            env.CloudSamples = Fields.GetCloudOccludeSamples();

            bool useOc = VTResources.useOverCloud && OverCloud.instance != null && OverCloud.current != null;
            env.UseOverCloud = useOc;

            if (useOc)
            {
                WeatherPreset preset = OverCloud.current;
                float cloudPlaneWorldY = OverCloud.adjustedCloudPlaneAltitude;
                env.Precipitation = Mathf.Clamp01(preset.precipitation);
                env.CloudTopAlt = (cloudPlaneWorldY + 0.5f * preset.cloudPlaneHeight) - waterHeight;

                float fogD = Mathf.Clamp01(preset.fogDensity);
                env.FogVisSigma = fogD > 0.01f ? (float)Math.Pow(fogD, 16.0) : 0f;
                env.FogTopAlt = (preset.fogHeight * cloudPlaneWorldY) - waterHeight;
                env.FogFalloff = preset.fogFalloff;
            }

            ResolveSun(ref env);
            return env;
        }

        private static void ResolveSun(ref EnvironmentSnapshot env)
        {
            // 1. OverCloud dynamic orbital sun + solar eclipse support.
            if (VTResources.useOverCloud)
            {
                OverCloud oc = OverCloud.instance;
                if (oc != null)
                {
                    OverCloud.Components comps = OverCloud.components;
                    Light sunLight = comps != null ? comps.sun : null;
                    if (TryExtractSun(sunLight, 0.01f, 0.01f, out Vector3 dir, out float brightness))
                    {
                        float eclipseFactor = 1f - Mathf.Clamp01(OverCloud.solarEclipse);
                        float effective = brightness * eclipseFactor;
                        if (effective > 0.01f)
                        {
                            LogFirstSun("OverCloud", dir, effective);
                            env.SunActive = true;
                            env.DirectionToSun = dir;
                            env.EffectiveSunIntensity = effective;
                        }
                    }
                    return;
                }
            }

            // 2. Legacy cubemap EnvironmentManager (Morning / Day / Night).
            EnvironmentManager envMgr = EnvironmentManager.instance;
            if (envMgr != null)
            {
                EnvironmentManager.EnvironmentSetting setting = envMgr.GetCurrentEnvironment();
                if (setting != null && setting.sun != null)
                {
                    if (!string.IsNullOrEmpty(setting.name) &&
                        setting.name.IndexOf("night", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return;
                    }

                    if (TryExtractSun(setting.sun, LegacyMinSunIntensity, 0.10f, out Vector3 dir, out float brightness))
                    {
                        LogFirstSun("EnvironmentManager:" + setting.name, dir, brightness);
                        env.SunActive = true;
                        env.DirectionToSun = dir;
                        env.EffectiveSunIntensity = brightness;
                    }
                    return;
                }
            }

            // 3. Fallback for custom scenes without OverCloud or EnvironmentManager.
            if (TryExtractSun(RenderSettings.sun, LegacyMinSunIntensity, 0.10f, out Vector3 fbDir, out float fbBrightness))
            {
                LogFirstSun("RenderSettings.sun", fbDir, fbBrightness);
                env.SunActive = true;
                env.DirectionToSun = fbDir;
                env.EffectiveSunIntensity = fbBrightness;
            }
        }

        private static void LogFirstSun(string source, Vector3 dir, float intensity)
        {
            if (loggedFirstSunResolve)
                return;

            loggedFirstSunResolve = true;
            float elevDeg = Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg;
            Main.Log(string.Format(
                "Resolved active sun via {0} (elev={1:0.0} deg, intensity={2:0.00}).",
                source,
                elevDeg,
                intensity));
        }

        private static bool TryExtractSun(
            Light sunLight,
            float minLightIntensity,
            float minEffectiveBrightness,
            out Vector3 directionToSun,
            out float brightness)
        {
            directionToSun = Vector3.zero;
            brightness = 0f;

            if (sunLight == null || !sunLight.gameObject.activeInHierarchy || !sunLight.enabled)
                return false;

            float intensity = sunLight.intensity;
            if (intensity < minLightIntensity)
                return false;

            Vector3 dir = -sunLight.transform.forward;
            float sqrMag = dir.sqrMagnitude;
            if (sqrMag < 1e-6f)
                return false;

            dir /= (float)Math.Sqrt(sqrMag);
            if (dir.y <= IrGuidancePhysics.MinSunElevationSin)
                return false;

            Color c = sunLight.color;
            float peakChannel = Mathf.Max(c.r, Mathf.Max(c.g, c.b));
            float effective = Mathf.Clamp01(peakChannel * intensity);
            if (effective < minEffectiveBrightness)
                return false;

            directionToSun = dir;
            brightness = effective;
            return true;
        }

        private static float EvaluatePathTransmittance(Vector3 ptA, Vector3 ptB, EnvironmentSnapshot env)
        {
            if (Physics.Linecast(ptA, ptB, 1))
                return 0f;

            if (env.CloudsOcclude && env.UseOverCloud)
            {
                float opticalDepth = OverCloud.CloudVisibility(ptA, ptB, env.CloudSamples);
                return IrGuidancePhysics.ComputeCloudTransmittance(opticalDepth);
            }

            return 1f;
        }

        private static void RefreshSunVisibility(Vector3 seekerPos, EnvironmentSnapshot env, SeekerGuidanceState state)
        {
            Vector3 farSunPos = seekerPos + env.DirectionToSun * IrGuidancePhysics.SunRayDistance;
            state.SunCloudAndTerrainTrans = EvaluatePathTransmittance(seekerPos, farSunPos, env);
            state.HasSunVis = true;
            state.LastSunVisFrame = Time.frameCount;
            state.LastSunVisPos = seekerPos;
        }

        private static void RefreshGlintVisibility(
            Vector3 seekerPos,
            Vector3 glintDir,
            float dWater,
            EnvironmentSnapshot env,
            SeekerGuidanceState state)
        {
            // Stop slightly short of the water plane so flat sea colliders (if present on layer 0)
            // do not self-occlude, while any island/terrain rising above waterLevel cleanly blocks glint.
            float testDist = dWater > 2.5f ? (dWater - 1.5f) : dWater;
            Vector3 glintPoint = seekerPos + glintDir * testDist;
            float pathTrans = EvaluatePathTransmittance(seekerPos, glintPoint, env);

            // Also account for cloud occlusion between the water glint patch and the sky sun!
            if (pathTrans > 0f && env.CloudsOcclude && env.UseOverCloud)
            {
                Vector3 sunFarFromWater = glintPoint + env.DirectionToSun * IrGuidancePhysics.SunRayDistance;
                float skyDepth = OverCloud.CloudVisibility(glintPoint, sunFarFromWater, env.CloudSamples);
                pathTrans *= IrGuidancePhysics.ComputeCloudTransmittance(skyDepth);
            }

            state.GlintCloudAndTerrainTrans = pathTrans;
            state.HasGlintVis = true;
            state.LastGlintVisFrame = Time.frameCount;
            state.LastGlintVisPos = seekerPos;
        }

        private static void EnqueueVisCheck(HeatSeeker seeker)
        {
            object visUpdater = Fields.VisUpdaterField.GetValue(null);
            if (visUpdater == null)
                return;

            Queue<HeatSeeker> seekersQueue = Fields.VisUpdaterSeekersField.GetValue(visUpdater) as Queue<HeatSeeker>;
            if (seekersQueue == null)
                return;

            seekersQueue.Enqueue(seeker);
            Fields.VisQueued(seeker) = true;
        }

        private static void ResetMissedTrack(HeatSeeker seeker, Transform myTransform, Transform parentTf, bool isHardLock)
        {
            if (!isHardLock && parentTf != null)
            {
                Fields.LastTargetPosition(seeker) = myTransform.position + parentTf.forward * 1000f;
            }
            Fields.RotateSeekerHead(seeker, false);
        }

        private static void AddOrSetVisibleEmitter(List<HeatEmitter> list, HeatEmitter emitter, int index)
        {
            if (index < list.Count)
            {
                list[index] = emitter;
            }
            else
            {
                list.Add(emitter);
            }
        }

        /// <summary>
        /// Harmony Prefix for HeatSeeker.RecalculateVisibility().
        /// Executes vanilla's exact emitter visibility culling while caching continuous Beer-Lambert
        /// OverCloud transmittance per visible emitter (zero extra raymarches) plus lazy sun and
        /// specular water-glint visibility checks.
        /// </summary>
        internal static bool RecalculateVisibilityPrefix(HeatSeeker seeker)
        {
            if (Main.Instance == null || seeker == null || !Fields.Available)
                return true;

            try
            {
                EnvironmentSnapshot env = GetEnvironmentSnapshot();
                SeekerGuidanceState state = SeekerGuidanceState.For(seeker);
                state.ResetEmitterCloudTrans();

                Fields.VisEmittersCount(seeker) = 0;

                Transform myTransform = Fields.MyTransform(seeker);
                if (myTransform == null)
                    myTransform = seeker.transform;

                Transform parentTf = myTransform.parent;
                bool isHardLock = seeker.seekerMode == HeatSeeker.SeekerModes.HardLock;
                Vector3 seekerForward;
                if (isHardLock)
                {
                    if (parentTf != null)
                    {
                        parentTf.rotation = Quaternion.LookRotation(parentTf.forward);
                    }
                    seekerForward = Fields.LastTargetPosition(seeker) + seeker.targetVelocity * Time.deltaTime - myTransform.position;
                }
                else
                {
                    seekerForward = myTransform.forward;
                }

                Vector3 seekerPos = myTransform.position;
                float halfFov = seeker.seekerFOV * 0.5f;
                List<HeatEmitter> allEmitters = HeatEmitter.emitters;
                List<HeatEmitter> visible = Fields.VisibleEmitters(seeker);

                int visCount = 0;
                if (allEmitters != null && visible != null && halfFov > 0f)
                {
                    int total = allEmitters.Count;
                    for (int i = 0; i < total; i++)
                    {
                        HeatEmitter em = allEmitters[i];
                        if (!em)
                            continue;

                        if (em.heat <= 0f)
                            continue;

                        if (em.isMissile && !seeker.detectMissiles)
                            continue;

                        Vector3 emPos = em.transform.position;
                        Vector3 toEm = emPos - seekerPos;
                        if (toEm.sqrMagnitude <= 10f)
                            continue;

                        if (Vector3.Angle(toEm, seekerForward) >= halfFov)
                            continue;

                        float cloudTrans = EvaluatePathTransmittance(seekerPos, emPos, env);
                        if (cloudTrans <= 0f)
                            continue;

                        AddOrSetVisibleEmitter(visible, em, visCount);
                        state.SetEmitterCloudTrans(visCount, cloudTrans);
                        visCount++;
                    }
                }
                Fields.VisEmittersCount(seeker) = visCount;

                // Refresh solar & water-glint visibility on VisCheckUpdater's cadence when looking near them.
                if (!env.SunActive)
                {
                    state.HasSunVis = true;
                    state.SunCloudAndTerrainTrans = 0f;
                    state.LastSunVisFrame = Time.frameCount;
                    state.HasGlintVis = true;
                    state.GlintCloudAndTerrainTrans = 0f;
                    state.LastGlintVisFrame = Time.frameCount;
                    return false;
                }

                Vector3 lookDir = seekerForward.sqrMagnitude > 1e-6f ? seekerForward : myTransform.forward;
                float preGateDeg = Mathf.Max(halfFov * 2f, halfFov + 12f);

                if (Vector3.Angle(env.DirectionToSun, lookDir) < preGateDeg)
                {
                    RefreshSunVisibility(seekerPos, env, state);
                }
                else
                {
                    state.HasSunVis = false;
                    state.SunCloudAndTerrainTrans = 0f;
                }

                float seekerAlt = seekerPos.y - env.WaterHeight;
                if (env.HasWater &&
                    env.DirectionToSun.y > IrGuidancePhysics.MinGlintSunElevationSin &&
                    seekerAlt > 5f)
                {
                    Vector3 glintDir = new Vector3(env.DirectionToSun.x, -env.DirectionToSun.y, env.DirectionToSun.z);
                    float dWater = seekerAlt / env.DirectionToSun.y;
                    if (dWater > 15f &&
                        dWater <= IrGuidancePhysics.MaxGlintRayDistance &&
                        Vector3.Angle(glintDir, lookDir) < preGateDeg)
                    {
                        RefreshGlintVisibility(seekerPos, glintDir, dWater, env, state);
                    }
                    else
                    {
                        state.HasGlintVis = false;
                        state.GlintCloudAndTerrainTrans = 0f;
                    }
                }
                else
                {
                    state.HasGlintVis = false;
                    state.GlintCloudAndTerrainTrans = 0f;
                }

                return false;
            }
            catch (Exception ex)
            {
                if (!loggedVisError)
                {
                    loggedVisError = true;
                    Main.LogWarn("Error in RecalculateVisibility prefix (falling back to vanilla): " + ex);
                }
                return true;
            }
        }

        /// <summary>
        /// Harmony Prefix for HeatSeeker.TrackHeat().
        /// Runs the complete five-pillar IR guidance model with zero per-frame allocations while
        /// preserving exact vanilla gimbal, HardLock, RotateSeekerHead, and likelyTargetActor behavior.
        /// </summary>
        internal static bool TrackHeatPrefix(HeatSeeker seeker)
        {
            if (Main.Instance == null || seeker == null || !Fields.Available)
                return true;

            try
            {
                EnvironmentSnapshot env = GetEnvironmentSnapshot();
                SeekerGuidanceState state = SeekerGuidanceState.For(seeker);

                Transform myTransform = Fields.MyTransform(seeker);
                if (myTransform == null)
                    myTransform = seeker.transform;

                Transform parentTf = myTransform.parent;
                bool isHardLock = seeker.seekerMode == HeatSeeker.SeekerModes.HardLock;
                Vector3 seekerForward;
                if (isHardLock)
                {
                    if (parentTf != null)
                    {
                        parentTf.rotation = Quaternion.LookRotation(parentTf.forward);
                    }
                    seekerForward = Fields.LastTargetPosition(seeker) + seeker.targetVelocity * Time.deltaTime - myTransform.position;
                }
                else
                {
                    seekerForward = myTransform.forward;
                }

                Vector3 seekerPos = myTransform.position;
                float halfFov = seeker.seekerFOV * 0.5f;
                float sens = seeker.sensitivity;
                float sensSq = sens * sens;

                if (!Fields.VisQueued(seeker))
                {
                    EnqueueVisCheck(seeker);
                }

                if (halfFov <= 0f || sensSq <= 0f)
                {
                    ResetMissedTrack(seeker, myTransform, parentTf, isHardLock);
                    return false;
                }

                Vector3 lookDir = seekerForward.sqrMagnitude > 1e-6f
                    ? seekerForward.normalized
                    : myTransform.forward;

                float seekerAlt = seekerPos.y - env.WaterHeight;

                // Pillar 5: Look-down thermal terrain clutter vs cold-sky contrast improvement.
                float clutterMult = IrGuidancePhysics.ComputeBackgroundClutterMultiplier(
                    lookDir.y,
                    env.SunActive,
                    env.DirectionToSun.y,
                    seeker.allAspect,
                    seeker.ccm);
                float effectiveMinThreshold = seeker.minThreshold * clutterMult;

                // Capture prior tracked velocity for Pillar 4 kinematic velocity-gate IRCCM.
                bool kinematicGateActive = (isHardLock || seeker.seekerLock > 0.35f) &&
                    seeker.allAspect &&
                    seeker.ccm > IrGuidancePhysics.KinematicGateMinCcm;
                Vector3 prevTrackedVel = seeker.targetVelocity;
                float prevTrackedSpeed = kinematicGateActive ? prevTrackedVel.magnitude : 0f;

                float strongestActorHeat = 0f;
                Fields.LikelyTargetActorBacking(seeker) = null;
                Vector3 weightedPos = Vector3.zero;
                float totalWeight = 0f;
                Vector3 weightedVel = Vector3.zero;

                List<HeatEmitter> visible = Fields.VisibleEmitters(seeker);
                int visCount = Fields.VisEmittersCount(seeker);

                if (visible != null && visCount > 0)
                {
                    int limit = visCount < visible.Count ? visCount : visible.Count;
                    float now = Time.time;

                    for (int i = 0; i < limit; i++)
                    {
                        HeatEmitter em = visible[i];
                        if (!em)
                            continue;

                        float rawHeat = em.heat;
                        if (rawHeat <= 0f)
                            continue;

                        Vector3 emPos = em.transform.position;
                        Vector3 toEm = emPos - seekerPos;
                        float sqrDist = toEm.sqrMagnitude;
                        if (sqrDist <= 10f)
                            continue;

                        float angle = Vector3.Angle(toEm, seekerForward);
                        if (angle >= halfFov)
                            continue;

                        float dist = (float)Math.Sqrt(sqrDist);
                        Vector3 dir = toEm / dist;
                        float targetAlt = emPos.y - env.WaterHeight;

                        // Pillar 2: Realistic aircraft aspect IR + Mach aerodynamic skin heating.
                        bool isAircraftEmitter = !em.isCountermeasure &&
                            !em.isMissile &&
                            em.actor != null &&
                            em.actor.role == Actor.Roles.Air;

                        float effectiveHeat;
                        if (isAircraftEmitter &&
                            (em.aspectHeat == null || ReferenceEquals(em.aspectHeat, env.StdAircraftAspectHeat)))
                        {
                            Transform aspectTf = em.heatAspectTransform != null
                                ? em.heatAspectTransform
                                : em.actor.transform;
                            float aspectDot = Vector3.Dot(aspectTf.forward, dir);
                            effectiveHeat = rawHeat * IrGuidancePhysics.ComputeStandardAircraftAspectMultiplier(aspectDot);
                        }
                        else
                        {
                            effectiveHeat = em.GetHeatFromAspect(dir);
                        }

                        // Cooled MWIR/IIR all-aspect seekers also detect Mach kinetic airframe skin heating.
                        if (isAircraftEmitter && seeker.allAspect)
                        {
                            float speedMps = em.velocity.magnitude;
                            effectiveHeat += IrGuidancePhysics.ComputeAeroSkinHeat(speedMps, targetAlt);
                        }

                        // Pillar 4A: MTV pyrotechnic flare burn-phase intensity curve (CMFlare only).
                        if (em.isCountermeasure && ActiveFlares.TryGetValue(em, out CMFlare flare) && flare != null)
                        {
                            effectiveHeat *= IrGuidancePhysics.ComputeFlareBurnMultiplier(
                                now - flare.timeFired,
                                flare.flareLife);
                        }

                        float perceived = effectiveHeat * sensSq / sqrDist;
                        if (em.fwdAspect && (em.isMissile || !seeker.allAspect))
                        {
                            perceived *= Vector3.Dot(em.transform.forward, -dir);
                        }

                        perceived /= IrGuidancePhysics.ComputeVanillaOffAxisDivisor(angle, halfFov);

                        // Pillar 3: Continuous cloud, rain, fog, and altitude IR extinction.
                        float cloudTrans = state.GetEmitterCloudTrans(i);
                        float weatherTrans = IrGuidancePhysics.ComputeAtmosphericWeatherTransmittance(
                            seekerAlt,
                            targetAlt,
                            dist,
                            env.Precipitation,
                            env.CloudTopAlt,
                            env.FogVisSigma,
                            env.FogTopAlt,
                            env.FogFalloff);
                        perceived *= cloudTrans * weatherTrans;

                        // Pillar 4B: Countermeasure CCM + kinematic velocity-gate IRCCM.
                        if (em.isCountermeasure)
                        {
                            float safeCcm = seeker.ccm > 0.01f ? seeker.ccm : 1f;
                            perceived /= safeCcm;
                            if (kinematicGateActive && prevTrackedSpeed > IrGuidancePhysics.KinematicGateMinTrackedSpeed)
                            {
                                float deltaV = (em.velocity - prevTrackedVel).magnitude;
                                perceived /= IrGuidancePhysics.ComputeKinematicIrccmDivisor(
                                    seeker.allAspect,
                                    safeCcm,
                                    prevTrackedSpeed,
                                    deltaV);
                            }
                        }

                        if (perceived >= effectiveMinThreshold)
                        {
                            if (em.actor != null && perceived > strongestActorHeat)
                            {
                                strongestActorHeat = perceived;
                                Fields.LikelyTargetActorBacking(seeker) = em.actor;
                            }

                            weightedPos += perceived * emPos;
                            weightedVel += perceived * em.velocity;
                            totalWeight += perceived;
                        }
                    }
                }

                int frame = Time.frameCount;

                // Pillar 1A: Seeker-generation tiered solar IR locking & sun-spoofing.
                if (env.SunActive)
                {
                    float sunAngleDeg = Vector3.Angle(env.DirectionToSun, lookDir);
                    if (sunAngleDeg < halfFov)
                    {
                        if (!state.HasSunVis ||
                            (frame - state.LastSunVisFrame) > MaxVisCacheAgeFrames ||
                            (seekerPos - state.LastSunVisPos).sqrMagnitude > MaxVisCacheMoveSqrMeters)
                        {
                            RefreshSunVisibility(seekerPos, env, state);
                        }

                        if (state.SunCloudAndTerrainTrans > 0f)
                        {
                            float atmTrans = IrGuidancePhysics.ComputeAtmosphericTransmittance(
                                env.DirectionToSun.y,
                                seekerAlt);

                            // Rain and fog below cloud top also attenuate sunlight passing to the seeker.
                            float sunWeatherTrans = 1f;
                            if (env.UseOverCloud && (env.Precipitation > 0.01f || env.FogVisSigma > IrGuidancePhysics.BaselineFogVisSigma))
                            {
                                float topCeiling = Mathf.Max(env.CloudTopAlt, env.FogTopAlt + env.FogFalloff);
                                if (seekerAlt < topCeiling)
                                {
                                    float sunPathToTop = Mathf.Min(10000f, (topCeiling - seekerAlt) / env.DirectionToSun.y);
                                    sunWeatherTrans = IrGuidancePhysics.ComputeWeatherOnlyTransmittance(
                                        seekerAlt,
                                        topCeiling,
                                        sunPathToTop,
                                        env.Precipitation,
                                        env.CloudTopAlt,
                                        env.FogVisSigma,
                                        env.FogTopAlt,
                                        env.FogFalloff);
                                }
                            }

                            float sunWeight = IrGuidancePhysics.ComputeSunPerceivedHeat(
                                sunAngleDeg,
                                halfFov,
                                sensSq,
                                seeker.allAspect,
                                seeker.ccm,
                                effectiveMinThreshold,
                                env.EffectiveSunIntensity,
                                state.SunCloudAndTerrainTrans * sunWeatherTrans,
                                atmTrans);

                            if (sunWeight > 0f &&
                                IrGuidancePhysics.BlendDirectionalSourceIntoCentroid(
                                    seekerPos,
                                    env.DirectionToSun,
                                    sunWeight,
                                    IrGuidancePhysics.SunRayDistance,
                                    ref weightedPos,
                                    ref totalWeight))
                            {
                                if (sunWeight > strongestActorHeat)
                                {
                                    Fields.LikelyTargetActorBacking(seeker) = null;
                                }
                            }
                        }
                    }

                    // Pillar 1B: Specular solar glint off open water when looking downward over sea.
                    if (env.HasWater &&
                        env.DirectionToSun.y > IrGuidancePhysics.MinGlintSunElevationSin &&
                        seekerAlt > 5f &&
                        lookDir.y < -0.02f)
                    {
                        Vector3 glintDir = new Vector3(env.DirectionToSun.x, -env.DirectionToSun.y, env.DirectionToSun.z);
                        float glintAngleDeg = Vector3.Angle(glintDir, lookDir);
                        if (glintAngleDeg < halfFov)
                        {
                            float dWater = seekerAlt / env.DirectionToSun.y;
                            if (dWater > 15f && dWater <= IrGuidancePhysics.MaxGlintRayDistance)
                            {
                                if (!state.HasGlintVis ||
                                    (frame - state.LastGlintVisFrame) > MaxVisCacheAgeFrames ||
                                    (seekerPos - state.LastGlintVisPos).sqrMagnitude > MaxVisCacheMoveSqrMeters)
                                {
                                    RefreshGlintVisibility(seekerPos, glintDir, dWater, env, state);
                                }

                                if (state.GlintCloudAndTerrainTrans > 0f)
                                {
                                    float sunAtmAtSea = IrGuidancePhysics.ComputeAtmosphericTransmittance(
                                        env.DirectionToSun.y,
                                        0f);
                                    float glintWeatherTrans = IrGuidancePhysics.ComputeAtmosphericWeatherTransmittance(
                                        seekerAlt,
                                        0f,
                                        dWater,
                                        env.Precipitation,
                                        env.CloudTopAlt,
                                        env.FogVisSigma,
                                        env.FogTopAlt,
                                        env.FogFalloff);

                                    float glintWeight = IrGuidancePhysics.ComputeWaterGlintPerceivedHeat(
                                        glintAngleDeg,
                                        halfFov,
                                        sensSq,
                                        seeker.allAspect,
                                        seeker.ccm,
                                        effectiveMinThreshold,
                                        env.EffectiveSunIntensity,
                                        env.DirectionToSun.y,
                                        state.GlintCloudAndTerrainTrans * glintWeatherTrans,
                                        sunAtmAtSea);

                                    if (glintWeight > 0f &&
                                        IrGuidancePhysics.BlendDirectionalSourceIntoCentroid(
                                            seekerPos,
                                            glintDir,
                                            glintWeight,
                                            dWater,
                                            ref weightedPos,
                                            ref totalWeight))
                                    {
                                        if (glintWeight > strongestActorHeat)
                                        {
                                            Fields.LikelyTargetActorBacking(seeker) = null;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                if (totalWeight <= 0f)
                {
                    ResetMissedTrack(seeker, myTransform, parentTf, isHardLock);
                    return false;
                }

                Vector3 centroidPos = weightedPos / totalWeight;
                Vector3 centroidVel = weightedVel / totalWeight;
                if (float.IsNaN(centroidPos.x) || float.IsNaN(centroidVel.x))
                {
                    ResetMissedTrack(seeker, myTransform, parentTf, isHardLock);
                    return false;
                }

                Fields.LastTargetPosition(seeker) = centroidPos;
                Fields.TargetPositionBacking(seeker) = centroidPos;
                Fields.TargetVelocityBacking(seeker) = centroidVel;

                Vector3 toTarget = centroidPos - seekerPos;
                Vector3 clampedDir = parentTf != null
                    ? Vector3.RotateTowards(parentTf.forward, toTarget, seeker.gimbalFOV * Mathf.Deg2Rad * 0.5f, 0f)
                    : toTarget;

                Fields.LocalSeekerDirection(seeker) = parentTf != null
                    ? parentTf.InverseTransformDirection(clampedDir)
                    : clampedDir;

                Fields.RotateSeekerHead(seeker, true);
                Fields.SeekerLockBacking(seeker) = Mathf.Clamp01(1f - Vector3.Angle(myTransform.forward, clampedDir) / seeker.seekerFOV);
                if (parentTf != null)
                {
                    Fields.LastParentForward(seeker) = parentTf.forward;
                }

                return false;
            }
            catch (Exception ex)
            {
                if (!loggedTrackError)
                {
                    loggedTrackError = true;
                    Main.LogWarn("Error in IR guidance TrackHeat prefix (falling back to vanilla): " + ex);
                }
                return true;
            }
        }

        internal static void OnDisablePrefix(HeatSeeker seeker)
        {
            if (seeker == null)
                return;

            SeekerGuidanceState.Release(seeker);
        }
    }

    [HarmonyPatch(typeof(HeatSeeker), "RecalculateVisibility")]
    internal static class Patch_HeatSeeker_RecalculateVisibility
    {
        private static bool Prefix(HeatSeeker __instance)
        {
            return IRGuidanceRealismLogic.RecalculateVisibilityPrefix(__instance);
        }
    }

    [HarmonyPatch(typeof(HeatSeeker), "TrackHeat")]
    internal static class Patch_HeatSeeker_TrackHeat
    {
        private static bool Prefix(HeatSeeker __instance)
        {
            return IRGuidanceRealismLogic.TrackHeatPrefix(__instance);
        }
    }

    [HarmonyPatch(typeof(HeatSeeker), "OnDisable")]
    internal static class Patch_HeatSeeker_OnDisable
    {
        private static void Prefix(HeatSeeker __instance)
        {
            IRGuidanceRealismLogic.OnDisablePrefix(__instance);
        }
    }

    [HarmonyPatch(typeof(CMFlare), "OnEnable")]
    internal static class Patch_CMFlare_OnEnable
    {
        private static void Postfix(CMFlare __instance)
        {
            IRGuidanceRealismLogic.RegisterFlare(__instance);
        }
    }

    [HarmonyPatch(typeof(CMFlare), "OnDisable")]
    internal static class Patch_CMFlare_OnDisable
    {
        private static void Prefix(CMFlare __instance)
        {
            IRGuidanceRealismLogic.UnregisterFlare(__instance);
        }
    }
}
