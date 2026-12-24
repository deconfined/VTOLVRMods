using System;
using UnityEngine;

namespace F16RealismMod
{
    internal static class F16VehicleUtil
    {
        public const string F16VehicleName = "F-16";

        public static bool IsF16GameObject(GameObject go)
        {
            if (go == null) return false;

            ExternalVehicleInfo ext = go.GetComponent<ExternalVehicleInfo>();
            if (ext != null && !string.IsNullOrEmpty(ext.vehicleName))
            {
                return string.Equals(ext.vehicleName, F16VehicleName, StringComparison.OrdinalIgnoreCase);
            }

            string nm = go.name ?? string.Empty;
            return nm.StartsWith("F-16", StringComparison.OrdinalIgnoreCase) ||
                   nm.StartsWith("Viper", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsF16Root(Transform tf)
        {
            return tf != null && tf.root != null && IsF16GameObject(tf.root.gameObject);
        }

        public static Transform FindActiveLocalTransform(GameObject f16Root)
        {
            if (f16Root == null) return null;
            Transform localTf = f16Root.transform.Find("Local");
            if (localTf == null || !localTf.gameObject.activeInHierarchy)
                return null;
            return localTf;
        }

        public static string StripClone(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            int idx = name.IndexOf("(Clone)", StringComparison.Ordinal);
            return (idx >= 0) ? name.Substring(0, idx).Trim() : name.Trim();
        }

    }

    /// <summary>
    /// Reversible MFD bezel button binding that cleanly restores any displaced entry and
    /// updates live MFD button labels when the target page is currently open.
    /// </summary>
    internal sealed class F16PageButton
    {
        private readonly MFDPage page;
        private readonly MFDPage.MFDButtonInfo previous;
        private bool restored;

        internal readonly MFDPage.MFDButtonInfo Button;

        internal static bool IsOccupied(MFDPage page, MFD.MFDButtons slot)
        {
            if (page == null || page.buttons == null) return false;
            for (int i = 0; i < page.buttons.Length; i++)
            {
                if (page.buttons[i] != null && page.buttons[i].button == slot)
                    return true;
            }
            return false;
        }

        internal F16PageButton(MFDPage page, MFDPage.MFDButtonInfo button)
        {
            this.page = page;
            Button = button;
            if (page == null || button == null)
            {
                restored = true;
                return;
            }

            MFDPage.MFDButtonInfo[] existing = page.buttons ?? new MFDPage.MFDButtonInfo[0];
            int idx = -1;
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i] != null && existing[i].button == button.button)
                {
                    idx = i;
                    break;
                }
            }

            if (idx >= 0)
            {
                previous = existing[idx];
                existing[idx] = button;
            }
            else
            {
                var expanded = new MFDPage.MFDButtonInfo[existing.Length + 1];
                Array.Copy(existing, expanded, existing.Length);
                expanded[existing.Length] = button;
                page.buttons = expanded;
            }

            Refresh();
        }

        internal void Refresh()
        {
            if (restored || page == null || Button == null) return;
            if (page.isOpen && page.mfd != null && page.mfd.activePage == page)
            {
                page.SetPageButton(Button);
            }
        }

        internal void Restore()
        {
            if (restored) return;
            restored = true;
            if (page == null || Button == null) return;

            MFDPage.MFDButtonInfo[] buttons = page.buttons;
            int idx = buttons != null ? Array.IndexOf(buttons, Button) : -1;
            if (idx < 0) return;

            if (previous != null)
            {
                buttons[idx] = previous;
            }
            else
            {
                var shrunk = new MFDPage.MFDButtonInfo[buttons.Length - 1];
                Array.Copy(buttons, shrunk, idx);
                Array.Copy(buttons, idx + 1, shrunk, idx, shrunk.Length - idx);
                page.buttons = shrunk;
            }

            if (page.isOpen && page.mfd != null && page.mfd.activePage == page)
            {
                if (previous != null)
                    page.SetPageButton(previous);
                else
                    page.mfd.SetButton(Button.button, string.Empty, string.Empty, null, null, null);
            }
        }
    }

}
