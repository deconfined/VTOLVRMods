using System;
using UnityEngine;

namespace F16RealismMod
{
    // One occupancy grid per scope, reused for every refresh. Marks and cursor
    // always win. Only text is relocated or omitted, never the underlying track.
    internal sealed class ViperTsdLabels
    {
        internal const int Width = 77, Height = 76;
        private readonly bool[] occupied = new bool[Width * Height];

        internal void Clear() => Array.Clear(occupied, 0, occupied.Length);

        internal void Reserve(Vector2 pos, float halfWidth, float halfHeight) =>
            Mark(pos, halfWidth, halfHeight, false);

        internal bool ReserveBearing(Vector2 origin, Vector2 tip)
        {
            // Test the tip against existing symbols before drawing the line into
            // the grid. Reserving its bounding box would erase a whole sector.
            bool showLetter = Mark(tip, 1.3f, 1.8f, true);
            Vector2 delta = tip - origin;
            int steps = Mathf.CeilToInt(Mathf.Max(Mathf.Abs(delta.x), Mathf.Abs(delta.y)));
            Vector2 step = delta / steps;
            for (int i = 1; i < steps; i++)
                Reserve(origin + step * i, .25f, .25f);
            return showLetter;
        }

        private bool Mark(Vector2 pos, float halfWidth, float halfHeight, bool label)
        {
            int left = Mathf.FloorToInt(pos.x + Width * .5f - halfWidth);
            int right = Mathf.CeilToInt(pos.x + Width * .5f + halfWidth);
            int bottom = Mathf.FloorToInt(pos.y + Height * .5f - halfHeight);
            int top = Mathf.CeilToInt(pos.y + Height * .5f + halfHeight);
            if (label)
            {
                if (left < 1 || right > Width - 1 || bottom < 1 || top > Height - 1) return false;
                for (int y = bottom; y < top; y++)
                    for (int x = left; x < right; x++)
                        if (occupied[y * Width + x]) return false;
            }
            left = Math.Max(0, left);
            right = Math.Min(Width, right);
            top = Math.Min(Height, top);
            for (int y = Math.Max(0, bottom); y < top; y++)
                for (int x = left; x < right; x++) occupied[y * Width + x] = true;
            return true;
        }

        internal bool TryPlaceRing(float ownY, float radius, int digits, out Vector2 center)
        {
            // The texture's inner edge is at 95% radius. Keep digits inside it,
            // midway between 30-degree tick marks, alternating left and right.
            float inset = radius * .95f - 3f;
            float halfWidth = digits * .8f + .25f;
            for (int degrees = 15; degrees < 60; degrees += 30)
            {
                float angle = degrees * Mathf.Deg2Rad;
                center = new Vector2(-inset * Mathf.Sin(angle), ownY + inset * Mathf.Cos(angle));
                if (Mark(center, halfWidth, 1.5f, true)) return true;
                center.x = -center.x;
                if (Mark(center, halfWidth, 1.5f, true)) return true;
            }
            center = Vector2.zero;
            return false;
        }

        internal bool TryPlace(Vector2 pos, int characters, float radius, out Vector2 offset)
        {
            const float halfHeight = 1.65f;
            float halfWidth = characters * .84f + .3f;
            float xLimit = Width * .5f - halfWidth - 1.1f;
            float yLimit = Height * .5f - halfHeight - 1.1f;
            float x = Mathf.Clamp(pos.x, -xLimit, xLimit);
            float y = Mathf.Clamp(pos.y, -yLimit, yLimit);
            float vertical = radius + halfHeight + 1f, horizontal = radius + halfWidth + 1f;
            offset = new Vector2(x - pos.x, -vertical);
            if (Mark(pos + offset, halfWidth, halfHeight, true)) return true;
            offset.y = vertical;
            if (Mark(pos + offset, halfWidth, halfHeight, true)) return true;
            offset = new Vector2(horizontal, y - pos.y);
            if (Mark(pos + offset, halfWidth, halfHeight, true)) return true;
            offset.x = -horizontal;
            if (Mark(pos + offset, halfWidth, halfHeight, true)) return true;
            offset = Vector2.zero;
            return false;
        }
    }
}
