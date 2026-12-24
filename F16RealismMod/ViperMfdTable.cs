using UnityEngine;
using UnityEngine.UI;

namespace F16RealismMod
{
    // All coordinates are in the MFD's 100-unit square. Column edges are shared by
    // headers and data so a different cockpit font cannot move a neighbouring field.
    internal sealed class ViperMfdTable
    {
        internal const float Width = 60f;
        internal const float DataSize = 3.25f;
        internal const float HeaderSize = 3f;
        internal const float RowHeight = 4.6f;
        internal const float ThreatPitch = 5.6f;
        internal const float FirstThreatY = -22.4f;
        internal const int ThreatLimit = 4;
        internal const float PodOffset = 18f;
        internal const float PodTx1Y = 14f;
        internal const float PodTx2Y = 4f;

        internal static readonly Color Green = new Color(.35f, 1f, .56f);
        internal static readonly Color Cyan = new Color(.35f, .94f, 1f);
        internal static readonly Color Amber = new Color(1f, .79f, .32f);
        internal static readonly Color Dim = new Color(.62f, .76f, .76f);
        internal static readonly Color Lock = new Color(1f, .42f, .21f);
        internal static readonly Color Heading = new Color(.76f, 1f, .84f);
        internal static readonly Color HeaderBand = new Color(.035f, .18f, .135f);
        internal static readonly Color PodBand = new Color(.17f, .105f, .035f);

        internal readonly struct Column
        {
            internal readonly string Title;
            internal readonly float Left, Right;
            internal readonly TextAnchor Alignment;

            internal Column(string title, float left, float right, TextAnchor alignment = TextAnchor.MiddleCenter)
            {
                Title = title;
                Left = left;
                Right = right;
                Alignment = alignment;
            }
        }

        internal static readonly Column[] Transmitters =
        {
            new Column("TX", -30, -25, TextAnchor.MiddleRight),
            new Column("STATE", -23, -13),
            new Column("WAVE", -11, 0),
            new Column("BAND", 2, 11),
            new Column("TARGET", 13, 30, TextAnchor.MiddleLeft)
        };

        internal static readonly Column[] Threats =
        {
            new Column("#", -30, -25, TextAnchor.MiddleRight),
            new Column("EMITTER", -23, -6, TextAnchor.MiddleLeft),
            new Column("BAND", -4, 5),
            new Column("KM", 7, 16, TextAnchor.MiddleRight),
            new Column("STATE", 18, 30)
        };

        private readonly Font font;
        internal readonly RectTransform Root;

        internal ViperMfdTable(RectTransform root, Font font)
        {
            Root = root;
            this.font = font;
        }

        internal ViperMfdTable Group(string name)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = Root.gameObject.layer;
            var rt = go.GetComponent<RectTransform>();
            rt.SetParent(Root, false);
            rt.sizeDelta = Root.sizeDelta;
            return new ViperMfdTable(rt, font);
        }

        internal RectTransform Band(string name, float y, Color color, float height = 5.2f,
            float width = Width + 1.5f, float x = 0f)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.layer = Root.gameObject.layer;
            var image = go.GetComponent<Image>();
            image.rectTransform.SetParent(Root, false);
            image.rectTransform.anchoredPosition = new Vector2(x, y);
            image.rectTransform.sizeDelta = new Vector2(width, height);
            image.color = color;
            image.raycastTarget = false;
            return image.rectTransform;
        }

        internal Text Cell(string name, float y, float left, float right, Color color,
            TextAnchor align = TextAnchor.MiddleCenter, float size = DataSize, float height = RowHeight)
        {
            const int rasterSize = 28;
            float scale = size / rasterSize;
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            go.layer = Root.gameObject.layer;
            var label = go.GetComponent<Text>();
            var rt = label.rectTransform;
            rt.SetParent(Root, false);
            rt.anchoredPosition = new Vector2((left + right) * 0.5f, y);
            rt.sizeDelta = new Vector2((right - left) / scale, height / scale);
            rt.localScale = new Vector3(scale, scale, 1f);
            label.font = font;
            label.fontSize = rasterSize;
            label.alignment = align;
            label.color = color;
            label.supportRichText = false;
            label.horizontalOverflow = HorizontalWrapMode.Wrap;
            label.verticalOverflow = VerticalWrapMode.Truncate;
            label.resizeTextForBestFit = true;
            label.resizeTextMinSize = 22;
            label.resizeTextMaxSize = rasterSize;
            label.raycastTarget = false;
            return label;
        }

        internal void Header(Column[] columns, float y)
        {
            Band("Heading", y, HeaderBand);
            foreach (var col in columns)
                Cell(col.Title, y, col.Left, col.Right, Heading, col.Alignment, HeaderSize).text = col.Title;
        }

        internal Text[] Row(Column[] columns, float y, Color color, float size = DataSize)
        {
            var cells = new Text[columns.Length];
            for (int i = 0; i < columns.Length; i++)
            {
                var col = columns[i];
                cells[i] = Cell(col.Title, y, col.Left, col.Right, color, col.Alignment, size);
            }
            return cells;
        }
    }
}
