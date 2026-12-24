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
        private int podTx;
        private F16RegisteredMfdPage registeredPodPage;
        private F16PageButton podButton, controlBtn, consentBtn, programBtn;
        private F16PageButton[] manualButtons;
        private F16PageButton channelBtn, waveformBtn, bandBtn, startBtn, clearBtn;
        private Text podModeText, podOwnerText, podStatus, podHelp;
        private Text[] podTx0, podTx1;
        private RectTransform podSelection;
        private string podMessage;
        private float podMessageUntil;

        private bool PodPowered => pod != null && podPanel != null && podPanel.System != null && podPanel.Powered();
        private bool PodOnline => PodPowered && podControl.Warm && pod.jammerReady && pod.isActiveAndEnabled &&
            !pod.isRemote && (pod.battery == null || pod.battery.energized);
        private bool PodReady => PodOnline && podPanel.Consent();
        private bool PodCoordinated => pod != null &&
            podControl.CanCoordinate(shieldMode, masterXmitEnabled, PodOnline, podPanel.Consent());

        private string PodStatusLabel(out string idle)
        {
            if (!PodPowered) { idle = "OFF"; return "POWER OFF"; }
            if (!podControl.Warm)
            {
                idle = podControl.StopPending ? "INH" : "WARM";
                return podControl.StopPending ? "WARM / INH" : "WARM UP";
            }
            if (!podPanel.Consent()) { idle = "INH"; return "XMIT INH"; }
            if (!PodOnline) { idle = "WAIT"; return "NOT READY"; }
            if (podControl.Mode == ViperPodMode.Auto && !PodCoordinated) { idle = "INH"; return "EW INHIBIT"; }
            idle = "RDY";
            return "XMIT ARM";
        }

        internal bool ControlsPod(MonoBehaviour system) => !shutdown && pod != null && podPanel != null &&
            podPanel.System == system && (!podControl.NativeProgram || podControl.StopPending);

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
            podPanel.PowerChanged.AddListener(OnPodPower);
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
                StopPod(true);
                pod = next;
                podControl.EquipmentChanged(pod != null, podPanel.Program.currentState);
                podTx = 0;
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
            if (!PodPowered) podControl.PowerChanged(false);
            else if (podControl.ShouldRevokeConsent(podPanel.Consent(), false)) podPanel.ToggleConsent();
            if (pod != null && !podControl.NativeProgram && !PodReady) StopPod(false);
        }

        private void OnPodPower(int state)
        {
            if (pod == null) return;
            podControl.PowerChanged(state == 1);
            if (state == 0) StopPod(true);
            nextEvalTime = Time.time;
            podMessage = null;
            RefreshPodPage();
        }

        private void OnPodProgram(int state) => SelectPanelProgram(state, false);

        private void SelectPanelProgram(int state, bool explicitSelection)
        {
            if (pod == null) return;
            bool wasNative = podControl.NativeProgram;
            if (!podControl.SelectProgram(state, explicitSelection)) return;
            if (!wasNative) StopPod(true);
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
            if (podControl.NativeProgram && pod.jammerReady)
                podPanel.Program.RemoteSetState(podPanel.Program.currentState);
            nextEvalTime = Time.time;
            podMessage = null;
            RefreshPodPage();
        }

        private void TogglePodConsent()
        {
            if (!PodPowered || !podControl.Warm) { PodNotice(PodPowered ? "WAIT FOR STARTUP" : "USE JAMMER SWITCH"); return; }
            podMessage = null;
            podPanel.ToggleConsent();
            if (!podPanel.Consent()) StopPod(false);
            nextEvalTime = Time.time;
            RefreshPodPage();
        }

        private void CyclePodProgram()
        {
            if (pod == null) return;
            int current = podPanel.Program.currentState;
            int next = podControl.NativeProgram ? (current + 2) % 3 : current;
            SelectPanelProgram(next, true);
            podPanel.Program.RemoteSetState(next);
        }

        private void InhibitPod()
        {
            if (!PodPowered) return;
            podMessage = null;
            if (podControl.ShouldRevokeConsent(podPanel.Consent(), true)) podPanel.ToggleConsent();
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
            if (!PodPowered || !podControl.Warm || SelectedPodTx == null) { PodNotice(PodPowered ? "WAIT FOR STARTUP" : "USE JAMMER SWITCH"); return false; }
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
            var view = new ViperMfdTable(page.GetComponent<RectTransform>(), font);
            view.Cell("Title", 40f, -30, 30, ViperMfdTable.Green, size: 3.6f).text = "AN/ALQ-184   /   HP 6";
            view.Band("PodBand", 32f, ViperMfdTable.PodBand);
            podModeText = view.Cell("Control", 32f, -30, -18, ViperMfdTable.Amber, TextAnchor.MiddleLeft);
            podOwnerText = view.Cell("Owner", 32f, -16, 8, ViperMfdTable.Amber, size: 3f);
            podStatus = view.Cell("Status", 32f, 10, 30, ViperMfdTable.Amber, TextAnchor.MiddleRight, 3f);

            view.Header(ViperMfdTable.Transmitters, 22.5f);
            podSelection = view.Band("SelectedTx", ViperMfdTable.PodTx1Y, new Color(.035f, .14f, .18f), 6.5f);
            podTx0 = view.Row(ViperMfdTable.Transmitters, ViperMfdTable.PodTx1Y, ViperMfdTable.Cyan);
            podTx1 = view.Row(ViperMfdTable.Transmitters, ViperMfdTable.PodTx2Y, ViperMfdTable.Cyan);
            view.Band("Rule", -3f, ViperMfdTable.Green, .24f);
            podHelp = view.Cell("Help", -17f, -30, 30, ViperMfdTable.Amber, size: 3.1f, height: 20f);
            podHelp.lineSpacing = 1.4f;

            controlBtn = MakeEwBtn(page, MFD.MFDButtons.L1, podControl.Label, "Toggle ALQ-184 MAN / AUTO", CyclePodControl);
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
            bool armed = powered && podControl.Warm && podPanel.Consent();
            var tx = SelectedPodTx;
            SetLabel(controlBtn, podControl.Label);
            SetLabel(consentBtn, armed ? "XMIT*" : "XMIT-");
            SetLabel(programBtn, "PGM" + (3 - podPanel.Program.currentState));
            UpdateManualButtons(podControl.ManualControls(powered), tx);
            podModeText.text = podControl.Label;
            podOwnerText.text = podControl.NativeProgram ? "PGM " + ViperPodControl.ProgramLabel(podPanel.Program.currentState) :
                podControl.Direct ? "DIRECT" : "VIPER SHIELD";
            podStatus.text = PodStatusLabel(out string idle);
            podSelection.anchoredPosition = new Vector2(0f, podTx == 0 ? ViperMfdTable.PodTx1Y : ViperMfdTable.PodTx2Y);
            SetTransmitterRow(podTx0, pod, 0, idle, podTx == 0);
            SetTransmitterRow(podTx1, pod, 1, idle, podTx == 1);
            podHelp.text = podMessage != null && Time.time < podMessageUntil ? podMessage :
                !powered ? "USE JAMMER SWITCH" : !podControl.Warm ? "WAIT FOR POD STARTUP" :
                !armed ? "L3 XMIT TO ARM" : podControl.Mode == ViperPodMode.Auto ?
                    (PodCoordinated ? "COORDINATED WITH EW\nMID / HIGH BAND" : "CHECK EW MODE AND XMIT") :
                podControl.Direct ? (startBtn != null ? "R4 START / STOP" : "B1-B4 ASSIGN TARGET") + "\nL4 RETURN TO PROGRAM" :
                "L4 CYCLE PROGRAM\nB1-B4 TAKE DIRECT CONTROL";
        }

        private void ReleasePod()
        {
            if (podPanel != null)
            {
                podPanel.PowerChanged.RemoveListener(OnPodPower);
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
