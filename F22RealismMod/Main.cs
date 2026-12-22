using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;

namespace F22RealismMod
{
    [ItemId("deconfined.f22realism")]
    public class Main : VtolMod
    {
        public static Main Instance { get; private set; }

        internal static void Log(string message)
        {
            Debug.Log("[F22RealismMod] " + message);
        }

        internal static void LogWarn(string message)
        {
            Debug.LogWarning("[F22RealismMod] " + message);
        }

        internal static void LogError(string message)
        {
            Debug.LogError("[F22RealismMod] " + message);
        }

        public void Awake()
        {
            Instance = this;
            Log("Awake - F-22A F119 supercruise, AN/ALR-94 ESM, AN/APG-77 SAR, 5th-gen all-aspect stealth/IR/LPI, Auto-GCAS, and 4x external wing hardpoints active.");

            try
            {
                ExternalHardpointsPatch.EnsureF22Upgraded();
                GunBoresightPatch.ApplyToExistingInstances();
            }
            catch (Exception ex)
            {
                LogError("Error during initialization: " + ex);
            }
        }

        public override void UnLoad()
        {
            Log("Unloading F22RealismMod.");
            GunBoresightPatch.Cleanup();
            AirGroundRadarPatch.Cleanup();
            TsdPrecisionTargeting.Cleanup();
            F22LpiDefaultHelper.Cleanup();
            MissileRealismPatch.Cleanup();
            AutoGcasRegistry.Cleanup();
            StealthRealismPatch.Cleanup();
            F22EnginePatch.Cleanup();
            ExternalHardpointsPatch.Cleanup();
            Instance = null;
        }
    }

    // MFDPage keeps a separate cache for lock/unlock, and an open MFD holds
    // live events of its own. Undo only our slot, not the rest of the page.
    internal sealed class F22PageButton
    {
        private static readonly FieldInfo ModifiedButtons = AccessTools.Field(typeof(MFDPage), "modifiedButtons");
        private static readonly FieldInfo ButtonEvents = AccessTools.Field(typeof(MFD), "buttonEvents");
        private static readonly FieldInfo HeldButtons = AccessTools.Field(typeof(MFD), "heldButtons");
        private static readonly FieldInfo PressEvent = AccessTools.Field(
            AccessTools.Inner(typeof(MFD), "MFDButtonEvents"), "OnPress");

        internal MFDPage Page { get; }
        internal MFDPage.MFDButtonInfo Button { get; }
        private readonly MFDPage.MFDButtonInfo previous;
        private readonly MFDPage.MFDButtonInfo previousLive;
        private readonly List<MFDPage.MFDButtonInfo> originalCache;
        private readonly bool wasNull;

        private static List<MFDPage.MFDButtonInfo> Cache(MFDPage page)
        {
            return ModifiedButtons?.GetValue(page) as List<MFDPage.MFDButtonInfo>;
        }

        private static MFDPage.MFDButtonInfo Find(IList<MFDPage.MFDButtonInfo> buttons, MFD.MFDButtons slot)
        {
            if (buttons != null)
                for (int i = 0; i < buttons.Count; i++)
                    if (buttons[i] != null && buttons[i].button == slot)
                        return buttons[i];
            return null;
        }

        internal static bool IsOccupied(MFDPage page, MFD.MFDButtons slot)
        {
            return Find(page.buttons, slot) != null || (page.isOpen && Find(Cache(page), slot) != null);
        }

        internal F22PageButton(MFDPage page, MFDPage.MFDButtonInfo button)
        {
            Page = page;
            Button = button;
            originalCache = Cache(page);
            previousLive = Find(originalCache, button.button);
            previous = Find(page.buttons, button.button);
            wasNull = page.buttons == null;
            if (previous != null)
                page.buttons[Array.IndexOf(page.buttons, previous)] = button;
            else
            {
                int count = page.buttons?.Length ?? 0;
                Array.Resize(ref page.buttons, count + 1);
                page.buttons[count] = button;
            }
        }

        internal void Refresh()
        {
            if (Page == null || !Page.isOpen || Page.mfd == null || Find(Page.buttons, Button.button) != Button)
                return;

            var current = Find(Cache(Page), Button.button);
            if (current == null || current == previousLive || current == Button)
                Page.SetPageButton(Button);
        }

        internal void Restore()
        {
            if (Page == null) return;

            var buttons = Page.buttons;
            int index = buttons == null ? -1 : Array.IndexOf(buttons, Button);
            if (index >= 0)
            {
                if (previous != null)
                    buttons[index] = previous;
                else
                {
                    var restored = wasNull && buttons.Length == 1 ? null : new MFDPage.MFDButtonInfo[buttons.Length - 1];
                    if (restored != null)
                    {
                        Array.Copy(buttons, restored, index);
                        Array.Copy(buttons, index + 1, restored, index, restored.Length - index);
                    }
                    Page.buttons = restored;
                }
            }

            var cache = Cache(Page);
            var prior = cache == originalCache ? previousLive : Find(Page.buttons, Button.button);
            if (prior != null && (prior.spOnly || prior.mpOnly))
            {
                bool mp = VTOLVR.Multiplayer.VTOLMPUtils.IsMultiplayer();
                if (mp ? prior.spOnly : prior.mpOnly) prior = null;
            }
            int liveIndex = cache?.IndexOf(Button) ?? -1;
            if (liveIndex >= 0)
            {
                if (prior != null) cache[liveIndex] = prior;
                else cache.RemoveAt(liveIndex);
            }

            MFD mfd = Page.mfd;
            if (!Page.isOpen || mfd == null) return;
            var events = ButtonEvents?.GetValue(mfd) as IDictionary;
            object binding = events?[Button.button];
            if (binding == null || !ReferenceEquals(PressEvent?.GetValue(binding), Button.OnPress)) return;
            (HeldButtons?.GetValue(mfd) as List<MFD.MFDButtons>)?.Remove(Button.button);
            if (mfd.buttons == null || (int)Button.button >= mfd.buttons.Length || mfd.buttons[(int)Button.button] == null)
            {
                events.Remove(Button.button);
                return;
            }

            if (prior != null)
            {
                mfd.SetButton(prior.button, prior.label, string.IsNullOrEmpty(prior.toolTip) ? prior.label : prior.toolTip,
                    prior.OnPress, prior.OnHold, prior.OnRelease);
            }
            else
            {
                mfd.SetButton(Button.button, "", "", null, null, null);
                events.Remove(Button.button);
                mfd.buttons[(int)Button.button].enabled = false;
            }
        }
    }
}
