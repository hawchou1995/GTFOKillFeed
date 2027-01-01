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

    // 1.2.63 review: a guest sentry may fire without local damage (FireBullet doDamage=false, or
    // UpdateFireShotgunSemi without host authority). Owner-local identity is still observed for a
    // host-confirmed cause=6 card, while only a damaging local call opens a damage context.
    internal static bool SentryObserve(bool masterEnabled, bool ownerLocal) => masterEnabled && ownerLocal;
    internal static bool SentryActivate(bool masterEnabled, bool ownerLocal, bool damaging)
        => masterEnabled && ownerLocal && damaging;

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

    // 1.2.63: explicit normalized silhouettes for tool/explosion cards that have no generated
    // texture yet (picked consumable mines carry no GearIDRange). Shapes are disjoint enough to be
    // told apart at 32 px and scale with the card slot; the generic blast never claims to be a mine.
    private static readonly GearIconBox[] SentryGlyph =
    {
        new GearIconBox(0.14f, 0.80f, 0.72f, 0.12f), new GearIconBox(0.44f, 0.56f, 0.12f, 0.24f),
        new GearIconBox(0.24f, 0.34f, 0.50f, 0.22f), new GearIconBox(0.62f, 0.40f, 0.28f, 0.10f),
        new GearIconBox(0.20f, 0.18f, 0.08f, 0.16f), new GearIconBox(0.36f, 0.24f, 0.36f, 0.10f),
    };
    private static readonly GearIconBox[] MineGlyph =
    {
        new GearIconBox(0.32f, 0.32f, 0.36f, 0.36f), new GearIconBox(0.45f, 0.08f, 0.10f, 0.24f),
        new GearIconBox(0.45f, 0.68f, 0.10f, 0.24f), new GearIconBox(0.08f, 0.45f, 0.24f, 0.10f),
        new GearIconBox(0.68f, 0.45f, 0.24f, 0.10f),
    };
    private static readonly GearIconBox[] ExplosionGlyph =
    {
        new GearIconBox(0.40f, 0.40f, 0.20f, 0.20f), new GearIconBox(0.44f, 0.06f, 0.12f, 0.24f),
        new GearIconBox(0.44f, 0.70f, 0.12f, 0.24f), new GearIconBox(0.06f, 0.44f, 0.24f, 0.12f),
        new GearIconBox(0.70f, 0.44f, 0.24f, 0.12f), new GearIconBox(0.14f, 0.14f, 0.12f, 0.12f),
        new GearIconBox(0.74f, 0.14f, 0.12f, 0.12f), new GearIconBox(0.14f, 0.74f, 0.12f, 0.12f),
        new GearIconBox(0.74f, 0.74f, 0.12f, 0.12f),
    };

    internal static GearIconBox[] FallbackRects(GearOrigin origin)
        => origin == GearOrigin.Sentry ? SentryGlyph
            : origin == GearOrigin.Mine ? MineGlyph
            : origin == GearOrigin.Explosion ? ExplosionGlyph : null;

    internal static uint GlyphTone(GearOrigin origin)
        => origin == GearOrigin.Sentry ? 0xBFDCE8FFu
            : origin == GearOrigin.Mine ? 0xF2B25CFFu
            : origin == GearOrigin.Explosion ? 0xF07A4AFFu : 0u;

    // Fallback labels only apply when the kill carried no real gear name; generic explosion is
    // explicitly labelled as an explosion, never as a mine.
    internal static string FallbackLabel(GearOrigin origin, bool zh)
        => origin == GearOrigin.Sentry ? (zh ? "炮台" : "SENTRY")
            : origin == GearOrigin.Mine ? (zh ? "绊雷" : "MINE")
            : origin == GearOrigin.Explosion ? (zh ? "爆炸" : "EXPLOSION") : null;
}
