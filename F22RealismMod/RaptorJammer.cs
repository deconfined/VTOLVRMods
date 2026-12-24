using UnityEngine;
using ActorInfo = TacticalSituationController.TSActorTargetInfo;
using TargetMode = RadarJammer.JTransmitter.TargetModes;
using TrackState = TacticalSituationController.TargetStates;

namespace F22RealismMod
{
    // The base Raptor has a forward, two-channel radar jammer. Do not install
    // the Viper's 360-degree hardware or bypass the aircraft's power/lock rules.
    internal sealed class RaptorJammer
    {
        private RadarJammer jammer;
        private TacticalSituationController tsc;
        private readonly ActorInfo[] assigned = new ActorInfo[2];
        private string notice;
        private float noticeUntil;

        internal void Bind(MFDRadarUI radar, TacticalSituationController controller)
        {
            tsc = controller;
            if (!radar || !radar.playerRadar) return;
            var onboard = radar.playerRadar.GetComponent<RadarJammer>();
            if (onboard && !onboard.isRemote && onboard.tsc == controller) jammer = onboard;
        }

        private bool Ready => jammer && jammer.isActiveAndEnabled && !jammer.isRemote && jammer.jammerReady &&
            jammer.jActor && jammer.jActor.actor && (jammer.battery == null || jammer.battery.energized);

        internal string Status
        {
            get
            {
                if (!Ready) return "OFF";
                var channels = jammer.transmitters;
                bool first = channels.Length > 0 && channels[0].isTransmitting;
                bool second = channels.Length > 1 && channels[1].isTransmitting;
                return first ? (second ? "BOTH" : "TX1") : second ? "TX2" : "RDY";
            }
        }

        private bool Owns(int index) => assigned[index] != null && jammer && !jammer.isRemote &&
            jammer.transmitters != null && index < jammer.transmitters.Length &&
            jammer.transmitters[index].targetMode == TargetMode.TSD && jammer.transmitters[index].tsdTarget == assigned[index];

        private int Find(ActorInfo target)
        {
            for (int i = 0; i < assigned.Length; i++)
                if (Owns(i) && (target == null || target == assigned[i])) return i;
            return -1;
        }

        internal string Label(ActorInfo target)
        {
            if (Time.time < noticeUntil) return notice;
            if (Find(target) >= 0) return target == null ? "STOP" : "JAM*";
            return Ready ? "JAM" : "OFF";
        }

        internal static string Reject(bool friendly, bool known, bool emitter, bool supported, bool inField)
        {
            if (friendly) return "ALLY";
            if (!known || !emitter) return "NO RF";
            if (!supported) return "BAND";
            if (!inField) return "FOV";
            return null;
        }

        internal void Toggle(ActorInfo target)
        {
            noticeUntil = 0f;
            if (target == null) { ReleaseAll(); return; }
            int current = Find(target);
            if (current >= 0) { Release(current); return; }
            if (!Ready) return;
            bool known = target.actor && target.actor.alive && tsc.GetTargetState(target) == TrackState.Known;
            bool emitter = target.radar && target.radarFrequency > 0f;
            string reason = Reject(known && target.actor.team == jammer.jActor.actor.team, known, emitter,
                emitter && jammer.CanJamBand(Radar.GetEMBand(target.radarFrequency)),
                known && jammer.IsTargetInFOV(target.estimatedPosition));
            if (reason != null) { Notify(reason); return; }

            for (int i = 0; i < assigned.Length && i < jammer.transmitters.Length; i++)
            {
                var tx = jammer.transmitters[i];
                if (tx.isTransmitting || tx.targetMode != TargetMode.None) continue;
                tx.mode = RadarJammer.TransmitModes.DRFM;
                // SetTSDTarget tunes the DRFM channel to the emitter's measured frequency.
                tx.SetTSDTarget(target, false);
                tx.UpdateTargetData(target.estimatedPosition, target.estimatedVelocity);
                if (jammer.BeginJam(tx.index)) assigned[i] = target;
                else { tx.ClearTarget(); Notify("INH"); }
                return;
            }
            Notify("BUSY");
        }

        private void Notify(string text)
        {
            notice = text;
            noticeUntil = Time.time + 1.5f;
        }

        internal void ReleaseLostTargets()
        {
            for (int i = 0; i < assigned.Length; i++)
            {
                ActorInfo info = assigned[i];
                if (info == null) continue;
                if (!Owns(i) || !Ready || !info.actor || !info.actor.alive ||
                    tsc.GetTargetState(info) != TrackState.Known || !jammer.transmitters[i].hasTargetInFOV)
                    Release(i);
            }
        }

        internal void ReleaseAll()
        {
            for (int i = 0; i < assigned.Length; i++) Release(i);
        }

        private void Release(int index)
        {
            if (Owns(index))
            {
                var tx = jammer.transmitters[index];
                jammer.StopJam(tx.index);
                tx.ClearTarget();
            }
            assigned[index] = null;
        }
    }
}
