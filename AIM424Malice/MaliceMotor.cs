using HarmonyLib;
using UnityEngine;

namespace AIM424Malice
{
    // Attached only to the Malice prefab. Stock Missile.ThrustRoutine owns the first
    // pulse; this component never restarts that routine or repeats the launch warning.
    internal sealed class MaliceMotor : MonoBehaviour
    {
        private static readonly AccessTools.FieldRef<Missile, float> ThrustHeat =
            AccessTools.FieldRefAccess<Missile, float>("thrustHeat");

        [SerializeField] private Missile effectsSource;
        [SerializeField] private PulseClock clock;
        private Missile missile;
        private bool emitting;

        internal PulseState PulseState => clock.State;
        // Exposed for zero-coupling discovery by RadarGuidanceRealism's unified two-way HUD telemetry.
        public bool IsPulse2Waiting => clock.State == PulseState.Waiting;
        public bool IsPulse2Burning => clock.State == PulseState.Burning;

        internal void Initialize(Missile source)
        {
            effectsSource = source;
            enabled = false;
        }

        private void Awake()
        {
            missile = GetComponent<Missile>();
            missile.OnFired += OnFired;
        }

        private void OnFired()
        {
            enabled = true;
            if (missile.isLocal)
                Debug.Log($"[AIM424Malice] #{missile.GetInstanceID()} launched, dual pulse {MaliceFlight.FirstBurn}s + {MaliceFlight.SecondBurn}s.");
        }

        private void FixedUpdate()
        {
            if (!missile.fired) return;
            float age = Time.fixedTime - missile.timeFired - missile.thrustDelay;
            bool finished = missile.hasDetonated || missile.missed;
            // MissileSync supplies velocity, pitbull and impact time on remote copies.
            // Missing velocity must not be treated as zero speed.
            bool coasting = !finished && !emitting && age >= MaliceFlight.FirstBurn;
            float speedSquared = coasting && missile.rb ? missile.rb.velocity.sqrMagnitude : float.PositiveInfinity;
            float tti = coasting && missile.hasTarget ? missile.timeToImpact : -1f;
            var state = clock.Step(age, finished, missile.isPitbull, tti, speedSquared);
            if (state == PulseState.Waiting) return;
            if (state == PulseState.Spent)
            {
                if (emitting && missile.isLocal)
                    Debug.Log($"[AIM424Malice] #{missile.GetInstanceID()} pulse 2 ended at {age:F1}s ({(finished ? "interrupted" : "burnout")}).");
                missile.goDumbOnLowEnergyCoast = effectsSource.goDumbOnLowEnergyCoast;
                enabled = false;
                return;
            }

            if (!emitting)
            {
                SetEffects(true);
                if (missile.isLocal)
                {
                    string speed = float.IsInfinity(speedSquared) ? "n/a" : $"{Mathf.Sqrt(speedSquared):F1} m/s";
                    Debug.Log($"[AIM424Malice] #{missile.GetInstanceID()} pulse 2 ignited at {age:F1}s, trigger={clock.Cause}, speed={speed}, TTI={tti:F1}s.");
                }
            }
            if (missile.isLocal && missile.rb)
                missile.rb.AddRelativeForce(Vector3.forward * MaliceFlight.SecondPower);
        }

        private void SetEffects(bool on)
        {
            emitting = on;
            ThrustHeat(missile) = on ? VTOLVRConstants.MISSILE_THRUST_HEAT_MULT * missile.thrustHeatMult * MaliceFlight.SecondPower : 0f;
            // The stock shutdown coroutine changes the actual emission curves and light
            // intensity. Restore from the untouched donor, including after a quickload.
            for (int i = 0; i < missile.ps.Length; i++)
            {
                var particle = missile.ps[i];
                if (!particle) continue;
                var emission = particle.emission;
                if (on)
                {
                    var original = effectsSource.ps[i];
                    var main = particle.main;
                    main.startSize = original.main.startSize;
                    emission.rateOverTime = original.emission.rateOverTime;
                    particle.gameObject.SetActive(true);
                    if (!particle.isPlaying) particle.Play(false);
                }
                emission.enabled = on;
            }
            if (missile.exhaustLight)
            {
                if (on) missile.exhaustLight.intensity = effectsSource.exhaustLight.intensity;
                missile.exhaustLight.enabled = on;
            }
            if (missile.audioSource)
            {
                if (on) missile.audioSource.Play();
                else missile.audioSource.Stop();
            }
        }

        private void OnDisable()
        {
            if (emitting && missile) SetEffects(false);
        }

        private void OnDestroy()
        {
            if (missile) missile.OnFired -= OnFired;
        }
    }
}
