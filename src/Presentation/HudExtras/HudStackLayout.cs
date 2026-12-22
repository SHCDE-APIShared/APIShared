using System;
using System.Collections.Generic;

namespace APIShared.Presentation
{
    // Geometry is independent of Noesis. The list is in bottom-to-top order.
    // Admission uses opening order instead, so moving a panel never changes priority.
    internal class HudSlot
    {
        internal long Opened;
        internal int Rank;
        internal void Prepare()
        {
            Rank = Pending ? 3 : !Visible ? 2 : Grew ? 1 : 0;
        }
        internal float Width, Height, Bottom, Left;
        internal bool Eligible, Visible, Pending, Grew, Rejected;
        internal void Resize(float width, float height)
        {
            Grew |= width > Width || height > Height;
            Width = width;
            Height = height;
        }
        internal void Close()
        {
            Opened = 0;
            Pending = Visible = Rejected = Grew = false;
        }
    }

    internal static class HudStackLayout
    {
        internal const float Gap = 4;
        internal static void Arrange<T>(List<T> slots, float width, float height, float buttonsTop = 0) where T : HudSlot
        {
            foreach (var slot in slots)
            {
                slot.Prepare();
                slot.Visible = false;
            }
            // Keep stable occupants first, then growth, then previously hidden entries
            // and finally explicit new requests. Within each set older openings win.
            for (int pass = 0; pass < 4; pass++)
            {
                long after = 0;
                while (true)
                {
                    HudSlot next = null;
                    foreach (var slot in slots)
                    {
                        if (slot.Opened <= after || !slot.Eligible || slot.Height <= 0 ||
                            slot.Width <= 0 || slot.Rejected || (next != null && slot.Opened >= next.Opened)) continue;
                        if (slot.Rank == pass) next = slot;
                    }
                    if (next == null) break;
                    after = next.Opened;
                    // A lower panel can move others above the button strip. Test the
                    // complete candidate stack in display order before admitting it.
                    next.Visible = true;
                    if (!Place(slots, width, height, buttonsTop))
                    {
                        next.Visible = false;
                        if (next.Pending) next.Rejected = true;
                    }
                    next.Pending = next.Grew = false;
                }
            }
            Place(slots, width, height, buttonsTop);
        }

        private static bool Place<T>(List<T> slots, float width, float height, float buttonsTop) where T : HudSlot
        {
            float bottom = 0;
            foreach (var slot in slots)
            {
                if (!slot.Visible) continue;
                if (slot.Width > width) return false;
                float left = bottom < buttonsTop ? HudExtrasButtonLayout.Width + Gap : 0;
                if (slot.Width + left > width)
                {
                    // A full-width panel can still fit above the buttons.
                    bottom = buttonsTop + Gap;
                    left = 0;
                }
                slot.Left = left;
                slot.Bottom = bottom;
                bottom += slot.Height;
                if (bottom > height) return false;
                bottom += Gap;
            }
            return true;
        }
    }
}
