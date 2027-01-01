using UnityEngine;

namespace HawChow.GTFOKillFeed;

// Native IMGUI silhouette fallback for tool/explosion cards without a generated gear texture.
// Pure rectangles mean no downloaded assets, no font glyphs and crisp scaling at every resolution.
internal static class GearGlyphPainter
{
    internal static void Paint(Rect slot, GearOrigin origin, float alpha, float scale)
    {
        GearIconBox[] boxes = GearIconPolicy.FallbackRects(origin);
        if (boxes == null || boxes.Length == 0 || slot.width <= 0f || slot.height <= 0f) return;
        uint rgba = GearIconPolicy.GlyphTone(origin);
        if (rgba == 0u) return;
        float toneAlpha = ((rgba & 255u) / 255f) * alpha;
        GUI.color = new Color(((rgba >> 24) & 255u) / 255f, ((rgba >> 16) & 255u) / 255f,
            ((rgba >> 8) & 255u) / 255f, toneAlpha);
        for (int i = 0; i < boxes.Length; i++)
        {
            GearIconBox box = boxes[i];
            float x = slot.x + box.X * slot.width;
            float y = slot.y + box.Y * slot.height;
            float width = box.Width * slot.width;
            float height = box.Height * slot.height;
            if (width < 1f * scale) width = 1f * scale;
            if (height < 1f * scale) height = 1f * scale;
            GUI.DrawTexture(new Rect(x, y, width, height), Texture2D.whiteTexture);
        }
    }
}
