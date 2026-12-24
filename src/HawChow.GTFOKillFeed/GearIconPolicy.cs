using System;
using System.Globalization;

namespace HawChow.GTFOKillFeed;

internal readonly struct GearIconBox
{
    internal readonly float X, Y, Width, Height;
    internal GearIconBox(float x, float y, float width, float height)
    {
        X = x; Y = y; Width = width; Height = height;
    }
}

// Pure decisions for the lethal-gear icon slot and card priority. The Unity draw path only paints
// these boxes; the game API bridge (GearIconApi) and the worker pipeline stay separate.
internal static class GearIconPolicy
{
    internal const float BaseIconSize = 32f;
    internal const float BaseIconGap = 8f;
    internal const float RetryResolveSeconds = 0.25f;
    private const float MinScale = 0.5f;
    private const float MaxScale = 2f;
    private const float MetricsShare = 0.30f;

    private static float Scale(float scale)
        => KillPolicy.IsFinite(scale) ? Math.Max(MinScale, Math.Min(MaxScale, scale)) : 1f;

    internal static string IconKey(uint gearChecksum)
        => gearChecksum == 0u ? null : "gear-" + gearChecksum.ToString("X8", CultureInfo.InvariantCulture);

    internal static string CleanPath(string path)
        => string.IsNullOrWhiteSpace(path) ? null : path.Trim();

    internal static string ResolvePath(uint gearChecksum, Func<uint, string> resolver)
    {
        if (gearChecksum == 0u || resolver == null) return null;
        try { return CleanPath(resolver(gearChecksum)); }
        catch { return null; }
    }

    // A path captured at the lethal event may still be pending because the game generates gear icons
    // asynchronously. Once captured it is kept; before that the HUD may resolve it again on a later tick.
    internal static string PathForTick(string currentPath, uint gearChecksum, Func<uint, string> resolver)
        => CleanPath(currentPath) ?? ResolvePath(gearChecksum, resolver);

    internal static bool ShouldRequestGeneration(uint gearChecksum, string iconPath)
        => gearChecksum != 0u && CleanPath(iconPath) == null;

    internal static float IconSize(float scale) => BaseIconSize * Scale(scale);
    internal static float IconGap(float scale) => BaseIconGap * Scale(scale);
    internal static float SlotWidth(float scale) => IconSize(scale) + IconGap(scale);

    internal static float RowHeight(float scale) => Math.Max(19f * Scale(scale), IconSize(scale));
    internal static float ContentHeight(float scale) => 21f * Scale(scale) + Scale(scale) + RowHeight(scale);

    internal static float BaseCardHeight(float killIconSize, float scale)
    {
        float s = Scale(scale);
        float kill = KillPolicy.IsFinite(killIconSize) && killIconSize > 0f ? killIconSize : 46f * s;
        return Math.Max(Math.Max(50f * s, kill + 10f * s), ContentHeight(scale) + 10f * s);
    }

    internal static GearIconBox Square(float x, float y, float size)
    {
        float side = KillPolicy.IsFinite(size) && size > 0f ? size : BaseIconSize;
        return new GearIconBox(x, y, side, side);
    }

    // Distance/health stays visible whenever it is enabled: the right column is bounded to a share of
    // the available row and the primary text is fitted/truncated instead of hiding the field.
    internal static float MetricsWidth(float available, float desired, float scale)
    {
        if (!KillPolicy.IsFinite(available) || available <= 0f || !KillPolicy.IsFinite(desired) || desired <= 0f) return 0f;
        return Math.Min(desired, available * MetricsShare);
    }
}
