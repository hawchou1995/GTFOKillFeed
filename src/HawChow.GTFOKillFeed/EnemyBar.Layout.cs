using System;
using UnityEngine;

namespace HawChow.GTFOKillFeed;

// Column layout of the focused-enemy health bar: every text measurement, the font sizes those measurements were
// taken at, and the cached widths/rows the paint pass reads. Kept in its own partial so the production measurement
// path can be compiled and driven offline against a UI boundary double (no Unity runtime needed).
internal static partial class EnemyBar
{
    // 1.2.22: its own style and content so the stagger row can never borrow (or disturb) the name, weakspot
    // or C-Foam labels; the colour is the fixed light green from BarPolicy, not a configurable bar colour.
    private static readonly GUIContent StaggerContent = new();
    // 1.2.25: the row's line buffer, filled from the present tokens only, so an omitted item can never leave an empty
    // line and drawing a wrapped row does not allocate. IMGUI is single-threaded, so one buffer is enough.
    private static readonly string[] StaggerLines = new string[BarPolicy.MaxStaggerTokens];

    // The stagger row is laid out ONCE per frame (BuildStaggerLayout) and that single result feeds both the block height
    // and the painting. The token strings are cached on the 0.35 s row refresh, so the per-frame pass allocates nothing on
    // the normal single-line path.
    private struct StaggerLayout
    {
        internal bool Visible;
        internal int Lines;
        internal int Font;
        internal float LineHeight;
        internal float Height;
    }
    private static StaggerLayout _staggerLayout;
    private static readonly string[] _staggerTokens = new string[BarPolicy.MaxStaggerTokens];
    private static readonly float[] _staggerWidths = new float[BarPolicy.MaxStaggerTokens];
    private static int _staggerTokenCount;
    private static GUIStyle _staggerStyle;
    private static string _labelStagger = string.Empty;
    private static float _nameWidth, _healthWidth, _distanceWidth, _partWidth, _rowSpacing;
    private static float _partHeight, _statusWidth, _statusHeight;
    private static bool _partStacked;
    private static string _firstPair = string.Empty;

    // 1.2.59: column layout cache. MeasureColumn's only inputs are the screen/font/width geometry, the displayed
    // strings, the stagger row, the language, the frozen state and the style generation; none of them change on a
    // steady Repaint. The key stores the VALUES (ordinal string equality, never reference identity - on IL2CPP a
    // GUIContent.text read need not hand back the same managed instance) and skipping a hit skips the whole pass:
    // no CalcSize, no style.fontSize write, no GUIContent.text write. Every mutation site invalidates explicitly.
    private static bool _layoutValid;
    private static int _layoutScreenWidth, _layoutScreenHeight, _layoutBaseFont, _layoutStaggerFont, _layoutTokenCount;
    private static int _layoutStyleEpoch, _styleEpoch;
    private static float _layoutBarWidth, _layoutSpacing, _layoutColumnWidth;
    private static bool _layoutWithStagger, _layoutFrozen;
    private static string _layoutName, _layoutPart, _layoutNumbers, _layoutDistance, _layoutStagger, _layoutLanguage;
    private static string _layoutToken0, _layoutToken1, _layoutToken2;

    private static void InvalidateLayoutCache() => _layoutValid = false;

    private static void InvalidateStyles()
    {
        _nameStyle = _weakspotStyle = _numbersStyle = _staggerStyle = null;
        _styleEpoch++;
        InvalidateLayoutCache();
    }

    private static bool Same(string left, string right)
        => ReferenceEquals(left, right) || string.Equals(left, right, StringComparison.Ordinal);

    // The distance and secondary tag are one step smaller than the header.
    private static void SetFontSize(int size)
    {
        _nameStyle.fontSize = size;
        _weakspotStyle.fontSize = BarPolicy.NoteFontPixels(size);
        _numbersStyle.fontSize = size;
        if (_staggerStyle != null) _staggerStyle.fontSize = size;
    }

    // Header and status content share the same width used for placement. Each optional field can be absent.
    private static float MeasureColumn(float barWidth, int baseFont, int staggerFont, float spacing, bool withStagger,
        int screenWidth, int screenHeight)
    {
        bool frozen = _freezes.Frozen;
        string language = Plugin.Language != null ? Plugin.Language.Value : "zh";
        int tokens = _staggerTokenCount;
        string token0 = tokens > 0 ? _staggerTokens[0] : null;
        string token1 = tokens > 1 ? _staggerTokens[1] : null;
        string token2 = tokens > 2 ? _staggerTokens[2] : null;
        if (_layoutValid && _layoutStyleEpoch == _styleEpoch
            && _layoutScreenWidth == screenWidth && _layoutScreenHeight == screenHeight
            && _layoutBaseFont == baseFont && _layoutStaggerFont == staggerFont
            && _layoutBarWidth == barWidth && _layoutSpacing == spacing
            && _layoutWithStagger == withStagger && _layoutFrozen == frozen
            && _layoutTokenCount == tokens
            && Same(_layoutName, _labelName) && Same(_layoutPart, _labelPart) && Same(_layoutNumbers, _labelNumbers)
            && Same(_layoutDistance, _labelDistance) && Same(_layoutStagger, _labelStagger) && Same(_layoutLanguage, language)
            && Same(_layoutToken0, token0) && Same(_layoutToken1, token1) && Same(_layoutToken2, token2))
            return _layoutColumnWidth;

        SetFontSize(baseFont);
        NameContent.text = _labelName;
        PartContent.text = _labelPart;
        NumbersContent.text = _labelNumbers;
        DistanceContent.text = _labelDistance;
        float scale = BarPolicy.ResolutionScale(screenHeight);
        float limit = Mathf.Max(1f, screenWidth - 28f * scale);
        _rowSpacing = spacing;
        float headerLimit = _labelNumbers.Length > 0 ? Mathf.Min(limit, barWidth) : limit;
        int minFont = BarPolicy.StaggerMinFontPixels(screenHeight);
        while (_nameStyle.fontSize > minFont && BarPolicy.JoinedWidth(Measure(NameContent, _nameStyle),
            Measure(NumbersContent, _numbersStyle), spacing) > headerLimit) SetFontSize(_nameStyle.fontSize - 1);
        _healthWidth = Mathf.Min(headerLimit, Measure(NumbersContent, _numbersStyle));
        _nameWidth = Measure(NameContent, _nameStyle);
        if (_nameWidth > 0f && BarPolicy.JoinedWidth(_nameWidth, _healthWidth, spacing) > headerLimit)
        {
            float allowed = Mathf.Max(0f, headerLimit - _healthWidth - (_healthWidth > 0 ? spacing : 0f));
            string suffix = frozen ? BarPolicy.DeathSuffix(language) : string.Empty;
            for (int length = Math.Min(64, _labelName.Length); length > 0 && _nameWidth > allowed; length--)
            {
                string trimmed = BarPolicy.TrimName(_name, length);
                NameContent.text = frozen ? BarPolicy.DeathName(trimmed, language) : trimmed;
                _nameWidth = Measure(NameContent, _nameStyle);
            }
            if (_nameWidth > allowed) { NameContent.text = suffix; _nameWidth = Mathf.Min(allowed, Measure(NameContent, _nameStyle)); }
        }
        _distanceWidth = Measure(DistanceContent, _weakspotStyle);
        _partWidth = Measure(PartContent, _weakspotStyle);
        _partHeight = _partWidth > 0f ? _weakspotStyle.fontSize + 8f * scale : 0f;
        _staggerLayout = default;
        float green = 0f;
        if (withStagger) BuildStaggerLayout(staggerFont, screenWidth, screenHeight, ref green);
        float combined = BarPolicy.JoinedWidth(_partWidth, green, spacing);
        _partStacked = _partWidth > 0f && green > 0f && (_staggerLayout.Lines > 1 || combined > limit);
        _statusWidth = _partStacked ? Mathf.Max(_partWidth, green) : combined;
        if (!_partStacked && _partWidth > 0) _partHeight = Mathf.Max(_partHeight, _staggerLayout.Height);
        _statusHeight = _partStacked ? _partHeight + _staggerLayout.Height : Mathf.Max(_partHeight, _staggerLayout.Height);
        float columnWidth = BarPolicy.ColumnWidth(barWidth, _nameWidth, _statusWidth, _distanceWidth, _healthWidth, spacing);
        _layoutValid = true;
        _layoutScreenWidth = screenWidth;
        _layoutScreenHeight = screenHeight;
        _layoutBaseFont = baseFont;
        _layoutStaggerFont = staggerFont;
        _layoutBarWidth = barWidth;
        _layoutSpacing = spacing;
        _layoutWithStagger = withStagger;
        _layoutFrozen = frozen;
        _layoutTokenCount = tokens;
        _layoutStyleEpoch = _styleEpoch;
        _layoutName = _labelName;
        _layoutPart = _labelPart;
        _layoutNumbers = _labelNumbers;
        _layoutDistance = _labelDistance;
        _layoutStagger = _labelStagger;
        _layoutLanguage = language;
        _layoutToken0 = token0;
        _layoutToken1 = token1;
        _layoutToken2 = token2;
        _layoutColumnWidth = columnWidth;
        return columnWidth;
    }

    // The single stagger-row layout pass: line count, per-line text and width, font size and total height. A normal row
    // is one line at the configured size and allocates nothing (the token strings are cached on the 0.35s refresh, and
    // ClampToWidth only builds a substring when a value is genuinely too long). Only an abnormal value shrinks/wraps.
    private static void BuildStaggerLayout(int baseFont, int screenWidth, int screenHeight, ref float column)
    {
        int count = _staggerTokenCount;
        if (count == 0) return;
        if (_staggerStyle == null || screenWidth <= 0 || screenHeight <= 0) return;
        if (string.IsNullOrEmpty(_labelStagger)) return;
        float scale = BarPolicy.ResolutionScale(screenHeight);
        int minFont = BarPolicy.StaggerMinFontPixels(screenHeight);
        float margin = BarPolicy.StaggerRowMargin(screenHeight);
        float available = Mathf.Min(BarPolicy.StaggerAvailableWidth(margin, screenWidth, screenHeight), screenWidth - 28f * scale);
        if (available <= 0f) return;
        string full = _labelStagger;
        int font = baseFont;
        while (font > minFont && MeasureAt(full, font) > available) font--;
        float fullWidth = MeasureAt(full, font);
        float widestToken = 0f;
        for (int i = 0; i < count; i++)
        {
            float measured = MeasureAt(_staggerTokens[i], font);
            if (measured > widestToken) widestToken = measured;
        }
        float firstLineWidth = count > 2
            ? MeasureAt(_firstPair, font)
            : fullWidth;
        int planned = BarPolicy.StaggerRows(available, fullWidth, firstLineWidth, widestToken, count);
        int lines;
        if (planned <= 1)
        {
            lines = 1;
            StaggerLines[0] = ClampToWidth(full, font, available);
        }
        else if (planned == 2 && count > 2)
        {
            lines = 2;
            StaggerLines[0] = ClampToWidth(_firstPair, font, available);
            StaggerLines[1] = ClampToWidth(_staggerTokens[2], font, available);
        }
        else
        {
            lines = Math.Min(count, BarPolicy.MaxStaggerTokens);
            for (int i = 0; i < lines; i++) StaggerLines[i] = ClampToWidth(_staggerTokens[i], font, available);
        }
        float widestLine = 0f;
        for (int i = 0; i < lines; i++)
        {
            float measured = MeasureAt(StaggerLines[i], font);
            _staggerWidths[i] = measured;
            if (measured > widestLine) widestLine = measured;
        }
        if (widestLine <= 0f) return;
        float lineHeight = font + 8f * scale;
        _staggerLayout.Visible = true;
        _staggerLayout.Lines = lines;
        _staggerLayout.Font = font;
        _staggerLayout.LineHeight = lineHeight;
        _staggerLayout.Height = lineHeight * lines;
        if (widestLine > column) column = widestLine;
    }

    private static float Measure(GUIContent content, GUIStyle style)
        => content == null || string.IsNullOrEmpty(content.text) ? 0f : style.CalcSize(content).x;

    private static float MeasureAt(string text, int font)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        _staggerStyle.fontSize = font;
        StaggerContent.text = text;
        return _staggerStyle.CalcSize(StaggerContent).x;
    }

    private static string ClampToWidth(string text, int font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || !KillPolicy.IsFinite(maxWidth) || maxWidth <= 0f) return string.Empty;
        if (MeasureAt(text, font) <= maxWidth) return text;
        int low = 0, high = text.Length;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            StaggerContent.text = text.Substring(0, mid) + "…";
            if (_staggerStyle.CalcSize(StaggerContent).x <= maxWidth) low = mid;
            else high = mid - 1;
        }
        return low <= 0 ? "…" : text.Substring(0, low) + "…";
    }
}
