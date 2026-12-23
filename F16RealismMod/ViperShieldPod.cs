using System;
using UnityEngine;
using UnityEngine.UI;
using PodTarget = RadarJammer.JTransmitter.TargetModes;

namespace F16RealismMod
{
    internal sealed partial class ViperShieldController
    {
        private const int PodStation = 6;
        private readonly ViperPodControl podControl = new ViperPodControl();
        private ViperPodPanel podPanel;
        private RadarJammer pod;
        private bool podWarm;
        private int podTx;
        private F16RegisteredMfdPage registeredPodPage;
        private F16PageButton podButton, controlBtn, powerBtn, consentBtn, programBtn;
        private F16PageButton[] manualButtons;
        private F16PageButton channelBtn, waveformBtn, bandBtn, startBtn, clearBtn;
        private Text podStatus, podTx0, podTx1, podHelp;
        private string podMessage;
        private float podMessageUntil;

        private bool PodPowered => pod != null && podPanel != null && podPanel.System != null && podPanel.Powered();
        private bool PodOnline => PodPowered && podWarm && pod.jammerReady && pod.isActiveAndEnabled &&
            !pod.isRemote && (pod.battery == null || pod.battery.energized);
        private bool PodReady => PodOnline && podPanel.Consent();
        private bool PodCoordinated => pod != null &&
            podControl.CanCoordinate(shieldMode, masterXmitEnabled, PodOnline, podPanel.Consent());

        private string PodStatusLabel()
        {
            if (podControl.Mode == ViperPodMode.Off) return "INHIBITED";
            if (!PodPowered) return "POWER OFF";
            if (!podWarm) return "WARM UP";
            if (!podPanel.Consent()) return "XMIT INH";
            if (!PodOnline) return "NOT READY";
            if (podControl.Mode == ViperPodMode.Auto && !PodCoordinated) return "EW INHIBIT";
            return "XMIT ARM";
        }

        internal bool ControlsPod(MonoBehaviour system) => !shutdown && pod != null && podPanel != null &&
            podPanel.System == system && !podControl.NativeProgram;

        private void BindPodPanel(Transform localTf)
        {
            try
            {
                podPanel = ViperPodPanel.Bind(localTf);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException ||
                ex is NotSupportedException || ex is HarmonyLib.HarmonyException)
            {
                Main.LogWarn("Could not bind the ALQ-184 controls: " + ex.Message);
            }
            if (podPanel == null)
            {
                Main.LogWarn("No compatible ALQ-184 panel. Leaving the aircraft's own controls in charge.");
                return;
            }
            podPanel.Power.OnSetState.AddListener(OnPodPower);
            podPanel.Program.OnSetState.AddListener(OnPodProgram);
            SyncPodEquipment();
        }

        private void SyncPodEquipment()
        {
            if (podPanel == null || wm == null) return;
            var eq = wm.GetEquip(PodStation) as HPEquipJammer;
            var next = eq != null && eq.isEquipped && eq.jammer != null && !eq.jammer.isRemote &&
                (eq.shortName == "ALQ-184" || F16VehicleUtil.StripClone(eq.name) == "f16_jammer") ? eq.jammer : null;
            if (!ReferenceEquals(next, pod))
            {
                if (!ReferenceEquals(pod, null))
                {
                    StopPod(true);
                    if (podPanel.Power.currentState != 0) podPanel.Power.RemoteSetState(0);
                }
                pod = next;
                podControl.SelectProgram();
                podTx = 0;
                podWarm = false;
                podMessage = null;
                Array.Clear(txAssignedTime, ViperChannelPlan.PairSize, ViperChannelPlan.PairSize);
                if (pod == null)
                {
                    ClosePodPage();
                    podButton?.Restore();
                    podButton = null;
                }
                else if (registeredEwPage != null)
                {
                    podButton = MakeEwBtn(registeredEwPage.Page, MFD.MFDButtons.L5, "POD", "ALQ-184 Controls", OpenPodPage);
                }
                RefreshEwPageDisplay();
            }
            if (!PodPowered) podWarm = false;
            else if (podPanel.Consent()) podWarm = true;
            if (pod != null && !podControl.NativeProgram && (!PodReady || podControl.Mode == ViperPodMode.Off))
                StopPod(false);
        }

        private void OnPodPower(int state)
        {
            if (pod == null) return;
            podWarm = false;
            podControl.PowerChanged(state == 1);
            if (state == 0) StopPod(true);
            nextEvalTime = Time.time;
            podMessage = null;
            RefreshPodPage();
        }

        private void OnPodProgram(int state)
        {
            if (pod == null || podControl.Mode == ViperPodMode.Off) return;
            if (!podControl.NativeProgram) StopPod(true);
            podControl.SelectProgram();
            nextEvalTime = Time.time;
            podMessage = null;
            RefreshPodPage();
        }

        private void StopPod(bool clearTargets)
        {
            if (pod == null || pod.transmitters == null) return;
            foreach (var tx in pod.transmitters)
            {
                if (tx == null) continue;
                if (tx.isTransmitting) pod.StopJam(tx.index);
                if (clearTargets && tx.targetMode != PodTarget.None) tx.ClearTarget();
            }
        }

        private void CyclePodControl()
        {
            if (pod == null) return;
            StopPod(true);
            podControl.Cycle();
            if (podControl.Mode == ViperPodMode.Off && PodPowered) podPanel.Power.RemoteSetState(0);
            nextEvalTime = Time.time;
            podMessage = null;
            RefreshPodPage();
        }

        private void TogglePodPower()
        {
            if (pod == null) return;
            if (podControl.Mode == ViperPodMode.Off) { PodNotice("SELECT POD MAN"); return; }
            podPanel.Power.RemoteSetState(PodPowered ? 0 : 1);
        }

        private void TogglePodConsent()
        {
            if (!PodPowered || !podWarm) { PodNotice(PodPowered ? "WAIT FOR STARTUP" : "POD POWER OFF"); return; }
            podMessage = null;
            podPanel.ToggleConsent();
            if (!podPanel.Consent()) StopPod(false);
            nextEvalTime = Time.time;
            RefreshPodPage();
        }

        private void CyclePodProgram()
        {
            if (pod == null || podControl.Mode == ViperPodMode.Off) return;
            int current = podPanel.Program.currentState;
            podPanel.Program.RemoteSetState(podControl.NativeProgram ? (current + 2) % 3 : current);
        }

        private void InhibitPod()
        {
            if (!PodPowered) return;
            podMessage = null;
            if (!podWarm) podPanel.Power.RemoteSetState(0);
            else if (podPanel.Consent()) podPanel.ToggleConsent();
            StopPod(false);
            nextEvalTime = Time.time;
            RefreshPodPage();
        }

        private RadarJammer.JTransmitter SelectedPodTx => pod != null && pod.transmitters != null &&
            podTx < pod.transmitters.Length ? pod.transmitters[podTx] : null;

        private void CyclePodTx()
        {
            if (pod == null || pod.transmitters == null || pod.transmitters.Length == 0) return;
            podTx = (podTx + 1) % pod.transmitters.Length;
            RefreshPodPage();
        }

        private bool ManualPodAvailable()
        {
            if (podControl.Mode != ViperPodMode.Manual) { PodNotice("SELECT POD MAN"); return false; }
            if (!PodPowered || !podWarm || SelectedPodTx == null) { PodNotice(PodPowered ? "WAIT FOR STARTUP" : "POD POWER OFF"); return false; }
            return true;
        }

        private void TakePodControl()
        {
            if (podControl.NativeProgram && podControl.TakeManualControl()) StopPod(true);
            if (SelectedPodTx.isTransmitting) pod.StopJam(podTx);
        }

        private void TogglePodWaveform()
        {
            if (!ManualPodAvailable()) return;
            TakePodControl();
            var tx = SelectedPodTx;
            tx.mode = tx.mode == RadarJammer.TransmitModes.NOISE ? RadarJammer.TransmitModes.DRFM : RadarJammer.TransmitModes.NOISE;
            RefreshPodPage();
        }

        private void CyclePodBand()
        {
            if (!ManualPodAvailable()) return;
            TakePodControl();
            var tx = SelectedPodTx;
            EMBands band = tx.emBand == EMBands.High ? EMBands.Mid : EMBands.High;
            if (pod.CanJamBand(band)) tx.SetEMBand(band);
            RefreshPodPage();
        }

        private void SetPodTarget(PodTarget source)
        {
            if (!ManualPodAvailable()) return;
            var tx = SelectedPodTx;
            switch (source)
            {
                case PodTarget.ARAD:
                    Actor emitter = wm.arad != null ? wm.arad.selectedActor : null;
                    var contact = FindActiveContact(emitter);
                    if (contact == null) { PodNotice("NO ARAD EMITTER"); return; }
                    EMBands band = Radar.GetEMBand(contact.frequency);
                    if (!pod.CanJamBand(band)) { PodNotice("BAND UNAVAILABLE"); return; }
                    TakePodControl();
                    tx.SetEMBand(band);
                    tx.SetARADTarget(emitter, ContactSymbol(contact), false);
                    tx.UpdateTargetData(contact.estimatedPosition, contact.detectedVelocity);
                    break;
                case PodTarget.TSD:
                    var info = tsc != null ? tsc.GetCurrentSelectionActorInfo() : null;
                    if (info == null || info.actor == null || !info.actor.alive || tsc.GetTargetState(info) == TacticalSituationController.TargetStates.Lost)
                    { PodNotice("NO TSD TRACK"); return; }
                    var targetBand = Radar.GetEMBand(info.radarFrequency);
                    if (info.radar && info.radarFrequency > 0f && !pod.CanJamBand(targetBand)) { PodNotice("BAND UNAVAILABLE"); return; }
                    TakePodControl();
                    if (info.radar && info.radarFrequency > 0f) tx.SetEMBand(targetBand);
                    if (!info.radar) tx.mode = RadarJammer.TransmitModes.NOISE;
                    tx.SetTSDTarget(info, false);
                    tx.UpdateTargetData(info.estimatedPosition, info.estimatedVelocity);
                    break;
                case PodTarget.TGP:
                    var tgp = wm.opticalTargeter;
                    if (tgp == null || !tgp.powered || !tgp.locked || tgp.lockedSky || tgp.lockTransform == null)
                    { PodNotice("NO TGP LOCK"); return; }
                    TakePodControl();
                    tx.mode = RadarJammer.TransmitModes.NOISE;
                    tx.SetTGPTarget(false);
                    tx.UpdateTargetData(tgp.lockTransform.position, tgp.targetVelocity);
                    break;
                case PodTarget.GPS:
                    if (wm.gpsSystem == null || !wm.gpsSystem.hasTarget) { PodNotice("NO GPS TARGET"); return; }
                    TakePodControl();
                    tx.mode = RadarJammer.TransmitModes.NOISE;
                    tx.SetGPSTarget(false);
                    break;
            }
            if (!pod.CanJamBand(tx.emBand)) tx.SetEMBand(EMBands.Mid);
            PodNotice("TARGET SET   /   PRESS START");
        }

        private void StartStopPodTx()
        {
            if (!ManualPodAvailable()) return;
            var tx = SelectedPodTx;
            if (!podControl.Direct) { PodNotice("CHOOSE A TARGET SOURCE"); return; }
            if (tx.isTransmitting) pod.StopJam(podTx);
            else
            {
                if (!PodReady) { PodNotice("CHECK POWER AND XMIT"); return; }
                tx.UpdateTargetData();
                if (!tx.hasTarget) { PodNotice("NO TARGET"); return; }
                if (tx.targetMode == PodTarget.ARAD)
                {
                    var contact = FindActiveContact(tx.aradTarget);
                    if (contact == null) { PodNotice("NO ARAD EMITTER"); return; }
                    tx.UpdateTargetData(contact.estimatedPosition, contact.detectedVelocity);
                }
                if (tx.targetMode == PodTarget.TGP && (!wm.opticalTargeter.locked || wm.opticalTargeter.lockedSky))
                { PodNotice("NO TGP LOCK"); return; }
                if (tx.mode == RadarJammer.TransmitModes.DRFM && tx.targetMode != PodTarget.ARAD &&
                    (tx.targetMode != PodTarget.TSD || !tx.tsdTarget.radar))
                { PodNotice("USE NOISE FOR THIS TARGET"); return; }
                if (!pod.CanJamBand(tx.emBand)) { PodNotice("BAND UNAVAILABLE"); return; }
                if (!tx.hasTargetInFOV) { PodNotice("OUT OF POD FOV"); return; }
                if (!pod.BeginJam(podTx)) { PodNotice("CHECK TARGET / MODE"); return; }
            }
            podMessage = null;
            RefreshPodPage();
        }

        private void ClearPodTarget()
        {
            if (!ManualPodAvailable() || !podControl.Direct) return;
            SelectedPodTx.ClearTarget();
            RefreshPodPage();
        }

        private void OpenPodPage()
        {
            if (pod != null && registeredPodPage != null && registeredEwPage.Page.isOpen)
                registeredEwPage.Page.OpenSubpage(registeredPodPage.Page.pageName);
        }

        private void ClosePodPage()
        {
            if (registeredPodPage != null && registeredPodPage.Page != null && registeredPodPage.Page.isOpen)
                registeredPodPage.Page.OpenParentPage();
            if (registeredEwPage != null && registeredEwPage.Page != null) registeredEwPage.Page.ClearSubpage();
        }

        private void BuildPodPage(MFDManager manager, Font font)
        {
            var page = CreateEwPage(manager, "F16_ALQ184_PodPage", "ewPod");
            var rt = page.GetComponent<RectTransform>();
            CreateEwLabel(rt, "PodHeader", new Vector2(0, 40), new Vector2(64, 6), font, 3.4f,
                TextAnchor.MiddleCenter, new Color(.25f, 1f, .45f)).text = "AN/ALQ-184   /   HP 6";
            podStatus = CreateEwLabel(rt, "PodStatus", new Vector2(0, 28), new Vector2(63, 13), font, 3f, TextAnchor.MiddleCenter, Color.white);
            podTx0 = CreateEwLabel(rt, "PodTx1", new Vector2(0, 12), new Vector2(65, 10), font, 2.9f, TextAnchor.MiddleLeft, Color.cyan);
            podTx1 = CreateEwLabel(rt, "PodTx2", new Vector2(0, 0), new Vector2(65, 10), font, 2.9f, TextAnchor.MiddleLeft, Color.cyan);
            podHelp = CreateEwLabel(rt, "PodHelp", new Vector2(0, -22), new Vector2(63, 27), font, 2.8f, TextAnchor.MiddleCenter, new Color(1f, .80f, .28f));
            controlBtn = MakeEwBtn(page, MFD.MFDButtons.L1, "MAN", "Cycle ALQ-184 MAN / AUTO / OFF", CyclePodControl);
            powerBtn = MakeEwBtn(page, MFD.MFDButtons.L2, "PWR", "Pod Power Switch", TogglePodPower);
            consentBtn = MakeEwBtn(page, MFD.MFDButtons.L3, "XMIT", "Pod Transmit Consent", TogglePodConsent);
            programBtn = MakeEwBtn(page, MFD.MFDButtons.L4, "PGM", "Return to Panel / Cycle Program", CyclePodProgram);
            MakeEwBtn(page, MFD.MFDButtons.L5, "BACK", "Return to Viper Shield", ClosePodPage);
            MakeEwBtn(page, MFD.MFDButtons.B5, "STOP", "Inhibit Both Pod Transmitters", InhibitPod);
            page.OnActivatePage.AddListener(RefreshPodPage);
            page.OnDeactivatePage.AddListener(registeredEwPage.Page.ClearSubpage);
            registeredPodPage = new F16RegisteredMfdPage(manager, page);
        }

        // Removing a button also clears the live MFD's callbacks. A blank label alone
        // would still allow an invisible control to change a transmitter.
        private void UpdateManualButtons(bool available, RadarJammer.JTransmitter tx)
        {
            var page = registeredPodPage.Page;
            if (available && manualButtons == null)
            {
                manualButtons = new[]
                {
                    channelBtn = MakeEwBtn(page, MFD.MFDButtons.R1, "TX1", "Select Pod Transmitter", CyclePodTx),
                    waveformBtn = MakeEwBtn(page, MFD.MFDButtons.R2, "MODE", "Pod DRFM / Noise", TogglePodWaveform),
                    bandBtn = MakeEwBtn(page, MFD.MFDButtons.R3, "BAND", "Pod Mid / High Band", CyclePodBand),
                    MakeEwBtn(page, MFD.MFDButtons.B1, "ARAD", "Assign ARAD Emitter", () => SetPodTarget(PodTarget.ARAD)),
                    MakeEwBtn(page, MFD.MFDButtons.B2, "TSD", "Assign TSD Track", () => SetPodTarget(PodTarget.TSD)),
                    MakeEwBtn(page, MFD.MFDButtons.B3, "TGP", "Assign TGP Lock", () => SetPodTarget(PodTarget.TGP)),
                    MakeEwBtn(page, MFD.MFDButtons.B4, "GPS", "Assign GPS Point", () => SetPodTarget(PodTarget.GPS))
                };
            }
            else if (!available && manualButtons != null)
            {
                foreach (var button in manualButtons) button.Restore();
                manualButtons = null;
            }

            if (available && podControl.Direct && tx != null && tx.targetMode != PodTarget.None)
            {
                if (startBtn == null)
                {
                    startBtn = MakeEwBtn(page, MFD.MFDButtons.R4, "START", "Start / Stop Selected Pod Transmitter", StartStopPodTx);
                    clearBtn = MakeEwBtn(page, MFD.MFDButtons.R5, "CLR", "Clear Selected Pod Target", ClearPodTarget);
                }
                SetLabel(startBtn, tx.isTransmitting ? "STOP" : "START");
            }
            else if (startBtn != null)
            {
                startBtn.Restore();
                clearBtn.Restore();
                startBtn = clearBtn = null;
            }

            if (!available) return;
            SetLabel(channelBtn, "TX" + (podTx + 1));
            SetLabel(waveformBtn, tx != null && tx.mode == RadarJammer.TransmitModes.DRFM ? "DRFM" : "NOISE");
            SetLabel(bandBtn, tx != null && pod.CanJamBand(tx.emBand) ? tx.emBand.ToString().ToUpperInvariant() : "BAND");
        }

        private void PodNotice(string text)
        {
            podMessage = text;
            podMessageUntil = Time.time + 1.8f;
            RefreshPodPage();
        }

        private static void SetLabel(F16PageButton button, string label)
        {
            if (button.Button.label == label) return;
            button.Button.label = label;
            button.Refresh();
        }

        private void RefreshPodPage()
        {
            if (registeredPodPage == null || registeredPodPage.Page == null || !registeredPodPage.Page.isOpen) return;
            if (pod == null) { ClosePodPage(); return; }
            bool powered = PodPowered;
            bool armed = powered && podWarm && podPanel.Consent();
            var tx = SelectedPodTx;
            SetLabel(controlBtn, podControl.Label);
            SetLabel(powerBtn, powered ? "PWR*" : "PWR-");
            SetLabel(consentBtn, armed ? "XMIT*" : "XMIT-");
            SetLabel(programBtn, "PGM" + (3 - podPanel.Program.currentState));
            UpdateManualButtons(podControl.ManualControls(powered, podWarm), tx);
            string owner = podControl.NativeProgram ? "PGM " + ViperPodControl.ProgramLabel(podPanel.Program.currentState) :
                podControl.Direct ? "DIRECT" : podControl.Mode == ViperPodMode.Auto ? "VIPER SHIELD" : "INHIBITED";
            podStatus.text = "POD " + podControl.Label + "   /   " + PodStatusLabel() + "\n" + owner;
            podTx0.text = (podTx == 0 ? "> " : "  ") + FormatTransmitterLine(pod, 0);
            podTx1.text = (podTx == 1 ? "> " : "  ") + FormatTransmitterLine(pod, 1);
            podHelp.text = podMessage != null && Time.time < podMessageUntil ? podMessage :
                podControl.Mode == ViperPodMode.Off ? "L1 MAN TO ENABLE POD" : !powered ? "L2 POWER ON" : !podWarm ? "WAIT FOR POD STARTUP" :
                !armed ? "L3 XMIT TO ARM" : podControl.Mode == ViperPodMode.Auto ?
                    (PodCoordinated ? "COORDINATED WITH EW\nMID / HIGH BAND" : "CHECK EW MODE AND XMIT") :
                podControl.Direct ? (startBtn != null ? "R4 START / STOP" : "B1-B4 ASSIGN TARGET") + "\nL4 RETURN TO PROGRAM" :
                "L4 CYCLE PROGRAM\nB1-B4 TAKE DIRECT CONTROL";
        }

        private void ReleasePod()
        {
            if (podPanel != null)
            {
                if (podPanel.Power != null) podPanel.Power.OnSetState.RemoveListener(OnPodPower);
                if (podPanel.Program != null) podPanel.Program.OnSetState.RemoveListener(OnPodProgram);
                if (!podControl.NativeProgram)
                {
                    StopPod(true);
                    if (PodPowered && podPanel.Program != null) podPanel.Program.RemoteSetState(podPanel.Program.currentState);
                }
            }
            podButton?.Restore();
            registeredPodPage?.Restore();
            registeredPodPage = null;
            pod = null;
            podPanel = null;
        }
    }
}
