using System;
using BepInEx.Configuration;
using Enemies;
using UnityEngine;

namespace HawChow.GTFOKillFeed;

// Focused-enemy health bar: state machine plus IMGUI drawing. Driven by KillHud so it shares the
// existing Repaint pass, F7 visibility toggle and palette. Read-only, no gameplay calls.
internal static class EnemyBar
{
    private static readonly Color DefaultBorder = new(0.043f, 0.055f, 0.062f, 1f);
    private static readonly Color DefaultTrack = new(0.086f, 0.100f, 0.110f, 1f);
    private static readonly Color DefaultGhost = new(0.660f, 0.690f, 0.700f, 1f);
    private static readonly Color DefaultText = new(0.91f, 0.925f, 0.92f, 1f);
    private static readonly Color DefaultWeakspot = new(0.937f, 0.298f, 0.298f, 1f);
    // Complete C-Foam tag in GlueGun mode: warm restrained amber #F2A65A at full alpha, so the tag reads
    // as its own state instead of sharing the neutral monster-name grey. Opacity still fades it.
    private static readonly Color DefaultCfoamTag = new(BarPolicy.CfoamTagRed, BarPolicy.CfoamTagGreen, BarPolicy.CfoamTagBlue, 1f);
    private static readonly Color DefaultFillYellow = new(0.902f, 0.722f, 0.298f, 1f);
    private const float WeakspotRefreshSeconds = 0.35f;
    private static readonly Color DefaultFillRed = new(0.937f, 0.298f, 0.298f, 1f);

    private static Color _nameColor = DefaultText;
    private static Color _weakspotColor = DefaultWeakspot;
    private static Color _healthTextColor = DefaultText;
    private static Color _fillColor = DefaultText;
    private static Color _fillYellowColor = DefaultFillYellow;
    private static Color _fillRedColor = DefaultFillRed;
    private static Color _ghostColor = DefaultGhost;
    private static Color _trackColor = DefaultTrack;
    private static Color _borderColor = DefaultBorder;
    private static string _nameColorSource, _weakspotColorSource, _healthTextColorSource, _fillColorSource;
    private static string _fillYellowColorSource, _fillRedColorSource, _ghostColorSource, _trackColorSource, _borderColorSource;

    private static GUIStyle _nameStyle, _weakspotStyle, _numbersStyle;
    private static readonly GUIContent NameContent = new();
    private static readonly GUIContent PartContent = new();
    private static readonly GUIContent NumbersContent = new();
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
    private static BarPolicy.StaggerValues _stagger = BarPolicy.StaggerValues.None;
    private static string _labelStagger = string.Empty;
    // 1.2.25: which enemy the cached row describes. A different id means the row is not this target's numbers, so it is
    // recomputed before the next draw instead of being reused inside the 0.35 s refresh window.
    private static int _staggerTargetId = int.MinValue;
    private static float _nameWidth, _healthWidth, _distanceWidth, _partWidth, _rowSpacing;
    private static float _partHeight, _statusWidth, _statusHeight;
    private static bool _partStacked;
    private static string _firstPair = string.Empty;
    private static EnemyAgent _target;
    private static string _name = string.Empty;
    private static string _weakspotPart = string.Empty, _partLanguage;
    private static string _foamTag = string.Empty;
    private static bool _glueMode;
    private static int _nameRevision = -1;
    private static float _weakspotRefreshAt = float.NegativeInfinity;
    private static int _targetId = int.MinValue;
    private static float _health, _maxHealth, _ghost;
    private static float _shownFor, _lostFor;
    private static bool _haveTarget, _wasFocused;
    private static float _lastNow;
    // ---- 1.2.38: the column -----------------------------------------------------------------------------------------
    // Straight-line distance the column prints (local player -> enemy, metres) and the cached 0.1 m text keyed on the
    // printed step, so following a moving enemy allocates nothing until that step changes.
    private static float _distance;
    private static int _distanceDecimetres = int.MinValue;
    private static readonly GUIContent DistanceContent = new();
    // Placement mode of the last frame. A column on the band boundary keeps its side instead of flickering.
    private static BarPolicy.BarPlacement _placement = BarPolicy.BarPlacement.Above;
    // The rect the column was last drawn in: the frozen kill frame reuses it verbatim.
    private static float _lastBarX, _lastBarY, _lastBarWidth, _lastBarHeight;
    // Which OBJECT the column is focused on (native pointer + instance id) and when. The death callback is matched on
    // this pair, never on the enemy's species/DataID.
    private static long _lastTargetPointer;
    // Which object PRODUCED the last drawn frame and which object owns a frozen frame are both decided by the pure
    // BarPolicy.FreezeBook, so what a Setup, a Despawn or an unusable frame may clear is provable off-engine instead of
    // being re-derived at every call site. _lastTargetPointer stays here because the focus and grace checks read it.
    private static BarPolicy.FreezeBook _freezes;
    private static float _lastFocusAt = float.NegativeInfinity;
    private static float _lastAliveHealth;
    // A death callback that lands one frame after focus was dropped is still attributable to that object, but only
    // inside this window - an old kill may never resurrect a column.
    private const float OnDeathGraceSeconds = 0.10f;
    // ---- frozen kill frame -------------------------------------------------------------------------------------------
    // The freeze flag and the identity that owns it live in _freezes (RecordDrawn / TryBeginFreeze / ClearFreeze). Only
    // the data the frozen frame paints stays here: its clock, the distance it prints, and the rect the player last saw.
    private static float _deathAt = float.NegativeInfinity;
    private static float _deathDistance;
    private static float _deathBarX, _deathBarY, _deathBarWidth, _deathBarHeight;
    // Independent diagnostic budgets: the LogFocus debug switch must never be able to silence real bar
    // exceptions, and exception warnings must never eat the focus-log budget.
    private static readonly DiagnosticBudget WarningBudget = new();
    // 1.2.22: bounded evidence line for a normal-hitreact value whose unit could not be proven for this enemy.
    // 1.2.23: the anatomical-part refusal gets its OWN allowance, so an unknown/mod part can never spend the
    // normal-hitreact evidence line (or silence it).
    private static readonly DiagnosticBudget LogStaggerBudget = new();
    private static readonly DiagnosticBudget LogStaggerPartBudget = new();
    private static readonly DiagnosticBudget FocusChangeBudget = new();
    private static readonly DiagnosticBudget FocusAcquiredBudget = new();

    // Last drawn screen anchor, so a fade-out never needs the enemy object again.
    private static bool _hasAnchor;
    private static float _anchorX, _anchorY;

    // Label content is rebuilt only when a displayed value changes.
    private static string _labelName = string.Empty, _labelPart = string.Empty, _labelNumbers = string.Empty;
    private static string _labelSourceName, _labelSourcePart;
    private static int _labelHealth = int.MinValue, _labelMaxHealth = int.MinValue;
    private static bool _labelNamed, _labelPartVisible, _labelNumbered, _labelFoamMode;
    private static string _labelDistance = string.Empty;

    internal static void Reset()
    {
        _target = null;
        _name = string.Empty;
        _weakspotPart = string.Empty;
        _foamTag = string.Empty;
        _glueMode = false;
        _partLanguage = null;
        _weakspotRefreshAt = float.NegativeInfinity;
        _nameRevision = -1;
        _targetId = int.MinValue;
        _health = 0f;
        _maxHealth = 0f;
        _ghost = 0f;
        _shownFor = 0f;
        _lostFor = 0f;
        _haveTarget = _wasFocused = false;
        _hasAnchor = false;
        _labelFoamMode = false;
        _stagger = BarPolicy.StaggerValues.None;
        _labelStagger = string.Empty;
        _staggerTargetId = int.MinValue;
        // 1.2.38: the column state - distance text, frozen kill frame, placement hysteresis and the last drawn rect.
        _distance = 0f;
        _placement = BarPolicy.BarPlacement.Above;
        _lastTargetPointer = 0L;
        _lastFocusAt = float.NegativeInfinity;
        _lastAliveHealth = 0f;
        _lastBarX = 0f;
        _lastBarY = 0f;
        _freezes = default;
        ClearDeath();
        EnemyFocus.Reset();
        InvalidateStyles();
    }

    internal static void Tick(float now, bool hudVisible)
    {
        try
        {
            float delta = _lastNow <= 0f ? 0f : Mathf.Clamp(now - _lastNow, 0f, 0.25f);
            _lastNow = now;

            // 1.2.38: the frozen kill frame expires on its own clock, before anything else can touch it.
            if (_freezes.Frozen && BarPolicy.DeathFinished(now - _deathAt)) ClearDeath();

            if (Plugin.Enabled == null || !Plugin.Enabled.Value ||
                Plugin.EnemyBarEnabled == null || !Plugin.EnemyBarEnabled.Value)
            {
                InvalidateStyles();
                Drop();
                return;
            }
            if (!hudVisible)
            {
                Drop();
                return;
            }

            EnemyFocus.Update(Plugin.EnemyBarMaxDistance.Value);
            EnemyAgent found = EnemyFocus.Target;
            bool focused = found != null && BarPolicy.ShouldShow(true, EnemyFocus.Distance, Plugin.EnemyBarMaxDistance.Value);
            LogFocus(focused);

            if (!focused)
            {
                // Drop the wrapper immediately: a dead or despawned enemy must never be dereferenced
                // again, and the fade-out replays from the cached screen anchor instead.
                _target = null;
                if (_haveTarget)
                {
                    _haveTarget = false;
                    _lostFor = 0f;
                }
                else if (_lostFor < BarPolicy.HoldSeconds + BarPolicy.FadeOutSeconds)
                {
                    _lostFor += delta;
                }
                // The frozen kill frame is NOT governed by this fade: it runs its own 0.30 s + 0.15 s clock and owns its own
                // text, so neither the fade clock nor the cached-label cleanup may run underneath it. (It used to: a loss
                // arriving on the death frame wiped the name, the distance and the readout one frame into the hold.)
                if (!_freezes.Frozen && !_haveTarget && _lostFor >= BarPolicy.HoldSeconds + BarPolicy.FadeOutSeconds)
                {
                    // The fade is over: nothing of the old target may be replayed, frozen later, or reused as a position.
                    _hasAnchor = false;
                    ClearDrawnFrame();
                    ClearLabelCache();
                }
                return;
            }

            int id = SafeId(found);
            // A LIVE focused enemy always wins over a frozen frame. This is also the pooling guard: an EnemyAgent that
            // comes back alive as the same object clears the previous occupant's "已击杀" line right here.
            if (_freezes.Frozen) ClearDeath();
            bool switched = !_haveTarget || (id != int.MinValue && _targetId != int.MinValue && id != _targetId);
            string language = Plugin.Language != null ? Plugin.Language.Value : "zh";
            if (switched)
            {
                _shownFor = 0f;
                _hasAnchor = false;
                // A new target inherits NOTHING from the previous one: not the drawn rect (a death before the first
                // frame must not freeze the old position) and not the cached label text (which carries the old name).
                ClearDrawnFrame();
                ClearLabelCache();
                // 1.2.25: a new target must never inherit the previous enemy's green row - not even for the fraction of a
                // frame between the switch and the refresh below. The row drops to "no item" FIRST, so a throwing read
                // leaves an empty row instead of the old numbers.
                _stagger = BarPolicy.StaggerValues.None;
                _labelStagger = string.Empty;
                _staggerTargetId = int.MinValue;
                _lastAliveHealth = 0f;
                ReadHealth(found, out _health, out _maxHealth);
                _ghost = BarPolicy.FillFraction(_health, _maxHealth);
            }

            if (switched || _nameRevision != EnemyNames.Revision)
            {
                _name = EnemyNames.Resolve(SafeDataId(found), EnemyFocus.RawNameOf(found));
                _nameRevision = EnemyNames.Revision;
            }
            bool languageChanged = !string.Equals(_partLanguage, language, StringComparison.OrdinalIgnoreCase);
            bool glueMode = EnemyFocus.GlueGunWielded;
            bool glueModeChanged = glueMode != _glueMode;
            if (switched || _staggerTargetId != id || languageChanged || glueModeChanged || now - _weakspotRefreshAt >= WeakspotRefreshSeconds)
            {
                _glueMode = glueMode;
                if (_glueMode)
                {
                    _weakspotPart = string.Empty;
                    _foamTag = BarPolicy.CfoamTag(EnemyFocus.GlueToleranceOf(found));
                }
                else
                {
                    string tags = EnemyFocus.ResolveWeakspotParts(found, language);
                    if (!string.Equals(_weakspotPart, tags, StringComparison.Ordinal)) _weakspotPart = tags;
                    _foamTag = string.Empty;
                }
                _partLanguage = language;
                // 1.2.22/1.2.25: the stagger row is refreshed on the same 0.35 s cadence as the weakspot tags, from THIS
                // enemy only (no scene scan, no extra network read), and formatted once here so drawing never allocates
                // or recomputes. `_staggerTargetId` records WHICH enemy the current row describes, so the row can only
                // ever be the current target's numbers - and it is empty on the very first frame after a switch.
                _stagger = ReadStagger(found);
                _labelStagger = BarPolicy.StaggerLine(_stagger, language);
                // The tokens are cached HERE (0.35 s cadence), so the per-frame layout pass never rebuilds them.
                BarPolicy.StaggerTokens(_stagger, language, out _staggerTokens[0], out _staggerTokens[1],
                    out _staggerTokens[2]);
                BarPolicy.CompactTokens(_staggerTokens);
                _firstPair = _staggerTokens[0] + BarPolicy.StaggerSeparator + _staggerTokens[1];
                _staggerTokenCount = BarPolicy.StaggerTokenCount(_stagger);
                _staggerTargetId = id;
                _weakspotRefreshAt = now;
            }
            if (switched && FocusAcquiredBudget.TryUse(12))
                Plugin.Instance?.Log.LogInfo($"[BAR] focus=acquired;enemyId={SafeDataId(found)};instance={id};name={_name};weakspotTags={_weakspotPart};distance={EnemyFocus.Distance:0.0}m;playerDistance={EnemyFocus.PlayerDistance:0.0}m;health={BarPolicy.DisplayValue(_health)};maxHealth={BarPolicy.DisplayValue(_maxHealth)}");

            _targetId = id;
            _target = found;
            _haveTarget = true;
            _lostFor = 0f;
            _shownFor += delta;
            // 1.2.38: which OBJECT this column belongs to, and when it was last focused. The death callback is matched on
            // exactly this pair, never on the species id, so a kill of the same type cannot freeze another one's frame.
            _lastTargetPointer = SafePointer(found);
            _lastFocusAt = now;
            // The printed distance is the straight line between the local player and the enemy (EnemyFocus.PlayerDistance),
            // not the crosshair ray hit that gates focus.
            _distance = EnemyFocus.PlayerDistance;

            ReadHealth(found, out _health, out _maxHealth);
            float fraction = BarPolicy.FillFraction(_health, _maxHealth);
            _ghost = BarPolicy.GhostDecay(Mathf.Max(_ghost, fraction), fraction, delta);
            // Real death seen while focus is still held; the game's own OnDead/InstantDead hook normally freezes first.
            if (_lastAliveHealth > 0f && _health <= 0f && _maxHealth > 0f) ObserveDeath(found);
            _lastAliveHealth = _health;
        }
        catch (Exception error)
        {
            Drop();
            Warn("tick", error.Message);
        }
    }

    internal static void Draw()
    {
        float now = Time.unscaledTime;
        // 1.2.38: a frozen kill frame runs its own 0.30 s hold + 0.15 s fade. It must NOT be governed by the ordinary
        // loss fade, which finishes at 0.35 s and would cut the frozen frame short.
        bool frozenFrame = _freezes.Frozen;
        float deathAlpha = frozenFrame ? BarPolicy.DeathAlpha(now - _deathAt) : 0f;
        float alpha = frozenFrame ? deathAlpha : BarPolicy.AlphaFor(_haveTarget, _shownFor, _lostFor);
        if (frozenFrame)
        {
            if (deathAlpha <= 0.002f) return;
        }
        else if (!BarPolicy.ShouldDraw(_haveTarget, _hasAnchor, alpha)) return;

        int width = Screen.width, height = Screen.height;
        if (width <= 0 || height <= 0) return;

        Color previous = GUI.color;
        try
        {
            EnsureStyles();
            Color border = ConfigColor(Plugin.EnemyBarBorderColor, ref _borderColorSource, ref _borderColor, DefaultBorder);
            Color track = ConfigColor(Plugin.EnemyBarTrackColor, ref _trackColorSource, ref _trackColor, DefaultTrack);
            Color ghostColor = ConfigColor(Plugin.EnemyBarGhostColor, ref _ghostColorSource, ref _ghostColor, DefaultGhost);
            Color baseFillColor = ConfigColor(Plugin.EnemyBarFillColor, ref _fillColorSource, ref _fillColor, DefaultText);
            Color yellowFillColor = ConfigColor(Plugin.EnemyBarFillYellowColor, ref _fillYellowColorSource, ref _fillYellowColor, DefaultFillYellow);
            Color redFillColor = ConfigColor(Plugin.EnemyBarFillRedColor, ref _fillRedColorSource, ref _fillRedColor, DefaultFillRed);

            float barWidth = frozenFrame ? _deathBarWidth : BarPolicy.Width(Plugin.EnemyBarWidth.Value, height, width);
            float barHeight = BarPolicy.Height(Plugin.EnemyBarHeight.Value, height);
            float opacity = BarPolicy.Opacity(Plugin.EnemyBarOpacity.Value) * alpha;
            float offset = BarPolicy.VerticalOffset(Plugin.EnemyBarVerticalOffset.Value);
            float scale = BarPolicy.ResolutionScale(height);
            int nameFont = Mathf.RoundToInt(BarPolicy.NumberSize(
                Plugin.EnemyBarNumberSize != null ? Plugin.EnemyBarNumberSize.Value : BarPolicy.DefaultNumberSize, height));
            int noteFont = BarPolicy.NoteFontPixels(nameFont);
            int staggerFont = BarPolicy.StaggerFontPixels(
                Plugin.EnemyBarNumberSize != null ? Plugin.EnemyBarNumberSize.Value : BarPolicy.DefaultNumberSize, height);
            bool showName = Plugin.EnemyBarShowName == null || Plugin.EnemyBarShowName.Value;
            bool showWeakspotPart = Plugin.EnemyBarShowWeakspotPart == null || Plugin.EnemyBarShowWeakspotPart.Value;
            bool showNumbers = Plugin.EnemyBarShowNumbers == null || Plugin.EnemyBarShowNumbers.Value;
            bool showStaggerLine = Plugin.EnemyBarShowStaggerLine == null || Plugin.EnemyBarShowStaggerLine.Value;
            // The frozen kill frame owns its own strings; a live frame rebuilds them from the current target only when a
            // displayed value changed.
            if (!frozenFrame)
            {
                string targetTag = BarPolicy.SelectEnemyTag(_glueMode, showWeakspotPart, _weakspotPart, _foamTag);
                EnsureLabel(showName, showName && targetTag.Length > 0, showNumbers, targetTag);
            }

            // One height per row style and one shared gap, so the block the placement measures is exactly the block that
            // is painted. An absent row (hidden name/numbers/stagger, or a frozen frame with no note) takes no gap.
            float gap = BarPolicy.RowGap(height);
            float nameRowHeight = nameFont + 8f * scale;
            float noteRowHeight = noteFont + 8f * scale;
            // The widest row AND the stagger row's line plan are measured ONCE here, and the block is then built from that
            // same result: a wrapped stagger row can never be taller on screen than the space that was reserved for it.
            bool hasStagger = !frozenFrame && _haveTarget && showStaggerLine && _labelStagger.Length > 0;
            float columnWidth = MeasureColumn(barWidth, nameFont, staggerFont, 6f * scale, hasStagger, width, height);
            BarPolicy.BarRows rows = BarPolicy.StackRows(barHeight,
                _labelDistance.Length > 0 ? noteRowHeight : 0f,
                _labelName.Length > 0 ? nameRowHeight : 0f,
                _labelNumbers.Length > 0 ? nameRowHeight : 0f,
                _statusHeight,
                gap);

            if (!TryResolveLayout(width, height, barWidth, columnWidth, barHeight, rows, offset, out Rect bar)) return;
            if (!frozenFrame)
            {
                // The rect this frame is drawn in: the loss fade replays it, and a death that lands after the column
                // really reached the screen freezes exactly this rect. The IDENTITY is recorded at the END of this
                // method, after the paint - a rect that never made it to the screen is not evidence.
                _anchorX = bar.center.x;
                _anchorY = bar.y;
                _hasAnchor = true;
                _lastBarX = bar.x;
                _lastBarY = bar.y;
                _lastBarWidth = bar.width;
                _lastBarHeight = bar.height;
            }

            float fraction = frozenFrame ? 0f : BarPolicy.FillFraction(_health, _maxHealth);
            float healthRatio = KillPolicy.IsFinite(_health) && KillPolicy.IsFinite(_maxHealth) && _maxHealth > 0f
                ? Mathf.Clamp01(_health / _maxHealth) : float.NaN;
            float yellowThreshold = Plugin.EnemyBarYellowThresholdPercent != null
                ? Plugin.EnemyBarYellowThresholdPercent.Value : BarPolicy.DefaultYellowThresholdPercent;
            float redThreshold = Plugin.EnemyBarRedThresholdPercent != null
                ? Plugin.EnemyBarRedThresholdPercent.Value : BarPolicy.DefaultRedThresholdPercent;
            BarPolicy.HealthBand band = BarPolicy.HealthColorBand(healthRatio, yellowThreshold, redThreshold);
            Color fillColor = band == BarPolicy.HealthBand.Red ? redFillColor
                : band == BarPolicy.HealthBand.Yellow ? yellowFillColor : baseFillColor;
            // A killed enemy shows 0 health and no trailing ghost: the frozen frame states the fact, it does not animate it.
            float ghost = frozenFrame ? 0f : Mathf.Clamp(_ghost, fraction, 1f);
            float edge = Mathf.Max(1f, Mathf.Round(barHeight * 0.36f));

            Fill(new Rect(bar.x - edge, bar.y - edge, bar.width + edge * 2f, bar.height + edge * 2f),
                WithAlpha(border, BarPolicy.BorderAlpha * opacity));
            Fill(bar, WithAlpha(track, BarPolicy.TrackAlpha * opacity));
            if (ghost > fraction)
                Fill(new Rect(bar.x, bar.y, bar.width * ghost, bar.height),
                    WithAlpha(ghostColor, BarPolicy.GhostAlpha * opacity));
            if (fraction > 0f)
                Fill(new Rect(bar.x, bar.y, bar.width * fraction, bar.height),
                    WithAlpha(fillColor, BarPolicy.FillAlpha * opacity));

            for (int i = 1; i < BarPolicy.Segments; i++)
            {
                float tick = BarPolicy.TickFraction(i, BarPolicy.Segments);
                if (tick < 0f) continue;
                Fill(new Rect(bar.x + bar.width * tick, bar.y, edge, bar.height),
                    WithAlpha(border, BarPolicy.TickAlpha * opacity));
            }
            // No focus outline on a frozen frame: the crosshair is no longer on a live enemy.
            if (!frozenFrame) DrawFocusOutline(bar, edge, barHeight, opacity);
            DrawLabel(bar, rows, width, height, opacity, border);

            DrawStaggerRow(bar, rows, width, height, opacity, border);
            // 1.2.38: the drawn-frame record is written only NOW, once the column really reached the screen. A frame that
            // never got painted (an exception in this method, an unusable frame) may not authorise a later freeze.
            if (!frozenFrame) _freezes.RecordDrawn(_lastTargetPointer, _targetId);
        }
        catch (Exception error) { Warn("draw", error.Message); }
        finally { GUI.color = previous; }
    }

    // Live projection while a target is held; the cached anchor afterwards, never the enemy object.
    // Focus outline: orange on the enemy's back, red on a weakspot, prismatic when the crosshair is
    // both behind the enemy and on a weakspot. Four fills, no allocation, and nothing is drawn when the
    // option is off or the crosshair is on neither.
    private static void DrawFocusOutline(Rect rect, float edge, float barHeight, float opacity)
    {
        bool enabled = Plugin.EnemyBarFocusOutlineEnabled == null || Plugin.EnemyBarFocusOutlineEnabled.Value;
        FocusOutlineKind kind = FocusOutlinePolicy.Classify(
            FocusOutlinePolicy.IsBehind(EnemyFocus.BackDot), EnemyFocus.HitIsWeakspot);
        if (!FocusOutlinePolicy.ShouldDraw(enabled, kind)) return;
        float thickness = kind == FocusOutlineKind.Prismatic
            ? FocusOutlinePolicy.FoilThickness(barHeight)
            : FocusOutlinePolicy.Thickness(barHeight);
        float phase = DamageFxPolicy.PhaseFor(Time.unscaledTime);
        float left = rect.x - edge - thickness;
        float top = rect.y - edge - thickness;
        float width = rect.width + (edge + thickness) * 2f;
        float height = rect.height + (edge + thickness) * 2f;
        if (kind != FocusOutlineKind.Prismatic)
        {
            FocusOutlinePolicy.OutlineColor(kind, phase, out float red, out float green, out float blue);
            Color shaded = WithAlpha(new Color(red, green, blue), opacity);
            Fill(new Rect(left, top, width, thickness), shaded);
            Fill(new Rect(left, top + height - thickness, width, thickness), shaded);
            Fill(new Rect(left, top, thickness, height), shaded);
            Fill(new Rect(left + width - thickness, top, thickness, height), shaded);
            return;
        }
        // Prismatic: hue advances around the whole perimeter (foil rim). 4 edges x 5 segments = 20
        // fills while the crosshair is on the enemy's back AND on a weakspot; still constant cost and
        // nothing is drawn when the option is off.
        int segments = FocusOutlinePolicy.FoilFrameSegments;
        int total = segments * 4;
        float spanWidth = width / segments;
        float spanHeight = height / segments;
        for (int i = 0; i < segments; i++)
        {
            FocusOutlinePolicy.FoilFrameColor(i, total, phase, out float r, out float g, out float b);
            Fill(new Rect(left + i * spanWidth, top, spanWidth + 0.5f, thickness), WithAlpha(new Color(r, g, b), opacity));
            FocusOutlinePolicy.FoilFrameColor(segments + i, total, phase, out r, out g, out b);
            Fill(new Rect(left + width - (i + 1) * spanWidth, top + height - thickness, spanWidth + 0.5f, thickness),
                WithAlpha(new Color(r, g, b), opacity));
            FocusOutlinePolicy.FoilFrameColor(2 * segments + i, total, phase, out r, out g, out b);
            Fill(new Rect(left + width - thickness, top + i * spanHeight, thickness, spanHeight + 0.5f),
                WithAlpha(new Color(r, g, b), opacity));
            FocusOutlinePolicy.FoilFrameColor(3 * segments + i, total, phase, out r, out g, out b);
            Fill(new Rect(left, top + height - (i + 1) * spanHeight, thickness, spanHeight + 0.5f),
                WithAlpha(new Color(r, g, b), opacity));
        }
    }

    // 1.2.38: the whole COLUMN is placed now, not the 5 px bar. Head mode asks BarPolicy.PlaceBlock for a placement
    // against the projected head top (above the head when it fits, beside the head point when it does not, hidden when
    // neither works), Screen mode keeps its configured fixed anchor, and a lost target keeps replaying the cached anchor
    // through the fade-out exactly as before. No scene scan, one camera read, one head projection.
    private static bool TryResolveLayout(int width, int height, float barWidth, float columnWidth, float barHeight,
        BarPolicy.BarRows rows, float offset, out Rect bar)
    {
        bar = default;
        if (_freezes.Frozen)
        {
            if (_deathBarWidth <= 0f || _deathBarHeight <= 0f) return false;
            bar = new Rect(_deathBarX, _deathBarY, _deathBarWidth, _deathBarHeight);
            return true;
        }
        if (_haveTarget && _target != null)
        {
            if (!BarPolicy.IsHeadMode(Plugin.EnemyBarAnchor.Value))
            {
                float top = BarPolicy.ScreenAnchorY(Plugin.EnemyBarScreenAnchor.Value, height) + offset;
                top = BarPolicy.AnchorY(top, height, Plugin.EnemyBarMinScreenFraction.Value, Plugin.EnemyBarMaxScreenFraction.Value);
                float centre = BarPolicy.AnchorX(width * 0.5f, columnWidth, width, height);
                _placement = BarPolicy.BarPlacement.Above;
                bar = new Rect(centre - barWidth * 0.5f, top, barWidth, barHeight);
                return true;
            }
            try
            {
                Camera camera = CameraManager.GetCurrentCamera();
                if (camera == null) return UnusableFrame();
                // The column is placed against the enemy's PROJECTED SILHOUETTE, so a wide shoulder or a tall head is part
                // of the footprint the placement has to clear. The head point is only a fallback, and PlaceBlock refuses a
                // side placement derived from it - a point has no width, and that is how the old placement stood on a
                // shoulder while looking correct in a screenshot of the head.
                BarPolicy.ScreenBox target;
                if (!EnemyFocus.TryGetScreenBox(_target, camera, BarPolicy.HeadOffset(Plugin.EnemyBarHeadOffset.Value),
                        out target))
                {
                    if (!EnemyFocus.TryGetHeadWorld(_target, BarPolicy.HeadOffset(Plugin.EnemyBarHeadOffset.Value), out Vector3 headWorld))
                        return UnusableFrame();
                    Vector3 headScreen = camera.WorldToScreenPoint(headWorld);
                    if (headScreen.z <= 0.1f) return UnusableFrame();
                    target = BarPolicy.HeadPointBox(headScreen.x, height - headScreen.y);
                }
                BarPolicy.BlockPlacement placement = BarPolicy.PlaceBlock(_placement, target, columnWidth, rows,
                    width, height, Plugin.EnemyBarMinScreenFraction.Value, Plugin.EnemyBarMaxScreenFraction.Value, offset);
                _placement = placement.Mode;
                if (placement.Mode == BarPolicy.BarPlacement.Hidden)
                {
                    // No trustworthy placement this frame (no contour, or no room anywhere): the column is not on screen,
                    // so it also stops being freezable - a death right after Hidden must not restore an older position.
                    return UnusableFrame();
                }
                bar = new Rect(placement.Left + (placement.Width - barWidth) * 0.5f, placement.Top + rows.BarY,
                    barWidth, barHeight);
                return true;
            }
            catch { return UnusableFrame(); }
        }
        if (!_hasAnchor) return false;
        bar = new Rect(_anchorX - barWidth * 0.5f, _anchorY, barWidth, barHeight);
        return true;
    }

    // MeasureColumn prepares both text rows before the entire silhouette footprint is placed.
    private static void DrawLabel(Rect bar, BarPolicy.BarRows rows, int screenWidth, int screenHeight, float opacity,
        Color shadowColor)
    {
        float scale = BarPolicy.ResolutionScale(screenHeight);
        float axis = bar.center.x;
        Color nameColor = ConfigColor(Plugin.EnemyBarNameColor, ref _nameColorSource, ref _nameColor, DefaultText);
        Color numbersColor = ConfigColor(Plugin.EnemyBarHealthTextColor, ref _healthTextColorSource, ref _healthTextColor, DefaultText);
        if (_distanceWidth > 0 && rows.DistanceHeight > 0)
            DrawLabelText(DistanceContent, new Rect(BarPolicy.CenterRowX(axis, _distanceWidth, screenWidth, screenHeight),
                bar.y + rows.DistanceY - rows.BarY, _distanceWidth, rows.DistanceHeight), _weakspotStyle,
                WithAlpha(nameColor, 0.85f), shadowColor, opacity, scale);

        // Centre the two measured fields together, independently of the status row below.
        BarPolicy.CenterHeader(axis, _nameWidth, _healthWidth, _rowSpacing, screenWidth, screenHeight,
            out float nameX, out float healthX);
        if (_nameWidth > 0f)
            DrawLabelText(NameContent, new Rect(nameX, bar.y + rows.NameY - rows.BarY, _nameWidth, rows.NameHeight),
                _nameStyle, nameColor, shadowColor, opacity, scale);
        if (_healthWidth > 0f)
            DrawLabelText(NumbersContent, new Rect(healthX, bar.y + rows.HealthY - rows.BarY,
                _healthWidth, rows.HealthHeight), _numbersStyle, numbersColor, shadowColor, opacity, scale);

        if (_partWidth <= 0f || rows.StaggerHeight <= 0f) return;
        bool showParts = Plugin.EnemyBarShowWeakspotPart == null || Plugin.EnemyBarShowWeakspotPart.Value;
        string tag = BarPolicy.SelectEnemyTag(_glueMode, showParts, _weakspotPart, _foamTag);
        if (!string.Equals(_labelPart, tag, StringComparison.Ordinal)) return;
        Color partColor = _glueMode ? DefaultCfoamTag
            : ConfigColor(Plugin.EnemyBarWeakspotColor, ref _weakspotColorSource, ref _weakspotColor, DefaultWeakspot);
        float left = BarPolicy.CenterRowX(axis, _partStacked ? _partWidth : _statusWidth, screenWidth, screenHeight);
        float rowY = bar.y + rows.StaggerY - rows.BarY;
        DrawLabelText(PartContent, new Rect(left, rowY, _partWidth, _partHeight), _weakspotStyle, partColor, shadowColor, opacity, scale);
    }

    // Rebuilds the four cached strings only when a displayed value really changed. The distance line has its own cache
    // keyed on the printed 0.1 m step, so following a moving enemy allocates nothing until that step changes.
    private static void EnsureLabel(bool showName, bool showPart, bool showNumbers, string targetTag)
    {
        int decimetres = showName ? BarPolicy.DistanceDecimetres(_distance) : -1;
        if (decimetres != _distanceDecimetres)
        {
            _distanceDecimetres = decimetres;
            _labelDistance = decimetres < 0 ? string.Empty : BarPolicy.DistanceText(decimetres);
        }
        int health = BarPolicy.DisplayValue(_health);
        int maxHealth = BarPolicy.DisplayValue(_maxHealth);
        if (health == _labelHealth && maxHealth == _labelMaxHealth &&
            showName == _labelNamed && showPart == _labelPartVisible && showNumbers == _labelNumbered &&
            _glueMode == _labelFoamMode && string.Equals(_labelSourceName, _name, StringComparison.Ordinal) &&
            string.Equals(_labelSourcePart, targetTag, StringComparison.Ordinal)) return;
        _labelHealth = health;
        _labelMaxHealth = maxHealth;
        _labelNamed = showName;
        _labelPartVisible = showPart;
        _labelNumbered = showNumbers;
        _labelFoamMode = _glueMode;
        _labelSourceName = _name;
        _labelSourcePart = targetTag;
        _labelName = showName ? BarPolicy.TrimName(_name) : string.Empty;
        _labelPart = showPart ? targetTag : string.Empty;
        _labelNumbers = showNumbers ? BarPolicy.Readout(_health, _maxHealth) : string.Empty;
    }

    private static void InvalidateStyles()
    {
        _nameStyle = _weakspotStyle = _numbersStyle = _staggerStyle = null;
    }

    private static bool StylesReady()
        => _nameStyle != null && _weakspotStyle != null && _numbersStyle != null && _staggerStyle != null;

    // One GUIStyle per call so KillHud.OnGUI can warm the bar on frames where the card styles did no work.
    // Draw still calls EnsureStyles, which builds every remaining style in the same frame (active target fallback).
    internal static void PrepareNextStyle()
    {
        if (Plugin.Enabled == null || !Plugin.Enabled.Value ||
            Plugin.EnemyBarEnabled == null || !Plugin.EnemyBarEnabled.Value) return;
        if (StylesReady()) return;
        BuildNextStyle();
    }

    private static void EnsureStyles()
    {
        while (BuildNextStyle()) { }
    }

    private static bool BuildNextStyle()
    {
        if (_nameStyle == null)
        {
            _nameStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft,
                fontStyle = FontStyle.Bold,
                clipping = TextClipping.Clip,
                richText = false, wordWrap = false, padding = new RectOffset(0, 0, 0, 0), contentOffset = Vector2.zero
            };
            return true;
        }
        if (_weakspotStyle == null)
        {
            _weakspotStyle = new GUIStyle(_nameStyle);
            return true;
        }
        if (_numbersStyle == null)
        {
            _numbersStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleRight,
                fontStyle = FontStyle.Normal,
                clipping = TextClipping.Clip,
                richText = false, wordWrap = false, padding = new RectOffset(0, 0, 0, 0), contentOffset = Vector2.zero
            };
            return true;
        }
        if (_staggerStyle == null)
        {
            // Status text shares a baseline but each style retains its own colour.
            _staggerStyle = new GUIStyle(_nameStyle)
            {
                alignment = TextAnchor.MiddleLeft,
                fontStyle = FontStyle.Normal,
                wordWrap = false
            };
            return true;
        }
        return false;
    }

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
            string language = Plugin.Language != null ? Plugin.Language.Value : "zh";
            string suffix = _freezes.Frozen ? BarPolicy.DeathSuffix(language) : string.Empty;
            for (int length = Math.Min(64, _labelName.Length); length > 0 && _nameWidth > allowed; length--)
            {
                string trimmed = BarPolicy.TrimName(_name, length);
                NameContent.text = _freezes.Frozen ? BarPolicy.DeathName(trimmed, language) : trimmed;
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
        return BarPolicy.ColumnWidth(barWidth, _nameWidth, _statusWidth, _distanceWidth, _healthWidth, spacing);
    }

    // The single stagger-row layout pass: line count, per-line text and width, font size and total height. A normal row
    // is one line at the configured size and allocates nothing (the token strings are cached on the 0.35 s refresh, and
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

    private static void DrawLabelText(GUIContent content, Rect rect, GUIStyle style, Color color, Color shadow,
        float opacity, float scale)
    {
        if (content == null || string.IsNullOrEmpty(content.text) || rect.width <= 0f) return;
        GUI.color = WithAlpha(shadow, 0.76f * opacity);
        GUI.Label(new Rect(rect.x + scale, rect.y + scale, rect.width, rect.height), content, style);
        GUI.color = WithAlpha(color, 0.96f * opacity);
        GUI.Label(rect, content, style);
    }

    private static Color ConfigColor(ConfigEntry<string> entry, ref string source, ref Color cached, Color fallback)
    {
        string value = entry != null ? entry.Value : null;
        if (string.Equals(value, source, StringComparison.Ordinal)) return cached;
        source = value;
        if (!BarPolicy.TryParseHexColor(value, out float red, out float green, out float blue, out float alpha))
        {
            cached = fallback;
            return cached;
        }
        cached = new Color(red, green, blue, alpha);
        return cached;
    }

    private static Color WithAlpha(Color color, float alpha)
        => new(color.r, color.g, color.b, color.a * alpha);

    private static void Fill(Rect rect, Color color)
    {
        if (rect.width <= 0f || rect.height <= 0f) return;
        GUI.color = color;
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
    }
    // Use the measured status row. Wrapped lines are centred separately below the weakspot or foam tag.
    private static void DrawStaggerRow(Rect bar, BarPolicy.BarRows rows, int screenWidth, int screenHeight, float opacity,
        Color shadowColor)
    {
        if (Plugin.EnemyBarShowStaggerLine != null && !Plugin.EnemyBarShowStaggerLine.Value) return;
        // No live target: nothing to describe. A frozen kill frame has already dropped the plan, so the row cannot linger
        // next to the "已击杀" line.
        if (!_haveTarget) return;
        // Nothing planned means nothing is drawn: no dash, no placeholder and no space taken.
        if (string.IsNullOrEmpty(_labelStagger) || _staggerStyle == null) return;
        if (!_staggerLayout.Visible) return;
        if (screenWidth <= 0 || screenHeight <= 0) return;
        float scale = BarPolicy.ResolutionScale(screenHeight);
        _staggerStyle.fontSize = _staggerLayout.Font;
        float y = bar.y + (rows.StaggerY - rows.BarY) + (_partStacked ? _partHeight : 0f);
        float lineHeight = _partStacked ? _staggerLayout.LineHeight : Mathf.Max(_partHeight, _staggerLayout.LineHeight);
        float axis = bar.center.x;
        float pad = _staggerStyle.padding.left + _staggerStyle.contentOffset.x;
        BarPolicy.StaggerInk(out float staggerRed, out float staggerGreen, out float staggerBlue);
        Color body = new Color(staggerRed, staggerGreen, staggerBlue, 1f);
        int lines = _staggerLayout.Lines;
        for (int i = 0; i < lines; i++)
        {
            float width = _staggerWidths[i];
            if (width <= 0f) continue;
            float x = _partStacked ? BarPolicy.CenterRowX(axis, width, screenWidth, screenHeight)
                : BarPolicy.CenterRowX(axis, _statusWidth, screenWidth, screenHeight) + _statusWidth - width;
            x -= pad;
            if (x < 0f) x = 0f;
            StaggerContent.text = StaggerLines[i];
            DrawLabelText(StaggerContent, new Rect(x, y + i * lineHeight, width + scale, lineHeight),
                _staggerStyle, body, shadowColor, opacity, scale);
        }
    }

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

    // 1.2.22/1.2.23/1.2.25: the two part groups and the normal hitreact, read from the focused enemy only (no scene
    // scan, no network). Both are THEORETICAL MAXIMUMS - nothing here reads a remaining or current value.
    //   limbs/torso - every LIVE limb the GAME treats as destroyable: the same predicate the shipped dismemberment path
    //            uses (CD_CharacterDestructionCollider.HasDestruction() and not IsDestroyed). The group comes from that
    //            same collider's anatomical field m_bodyPart (CharacterDestruction.CD_BodypartType): upper/lower arm and
    //            upper/lower leg -> 四肢, chest/stomach/hips -> 躯体. The head limb is skipped by pointer AND by part;
    //            Unspecified/Head/any mod value is refused, never guessed from a number, an array index, a GameObject
    //            name or the enemy id. The value is the fixed capacity the game gave that part (m_healthMax), NOT its
    //            current durability (m_health): the capacity is the damage a full part needs to break, while the current
    //            durability is a remaining amount - and it is the dismemberment threshold, not the normal hitreact.
    //            A group with no live breakable part is omitted, so a body with only whole-body hitreact cannot fake a
    //            torso value.
    //            The game's own limb-destruction switch (GameData.HealthData.HitreactOnLimbDestruction) is honoured: with
    //            ES_HitreactType.None a broken limb provably plays no hitreact, so no part threshold is claimed at all.
    //   normal - GameData.HealthData.DamageUntilHitreact itself, read independently of the parts: it is the enemy's own
    //            ABSOLUTE damage budget (native proof quoted in BarPolicy, ProcessReceivedDamage RVA 0x137E570), not a
    //            ratio and not scaled by HealthMax. The running accumulator (Dam_EnemyDamageBase.m_damBuildToHitreact) is
    //            deliberately NOT read here: subtracting it would print a remaining amount, and the accumulator is still
    //            required - but only by the real-hit green digits (1.2.24), which keeps its own read path untouched.
    // A part or threshold that cannot be confirmed (no live part, unknown/mod part, non-finite or non-positive value) is
    // OMITTED, never a dash and never a 0.
    private static BarPolicy.StaggerValues ReadStagger(EnemyAgent enemy)
    {
        // The balancing block is read first: its limb-destruction hitreact switch decides whether a part threshold may
        // be claimed at all, and its DamageUntilHitreact is the normal item.
        GameData.HealthData data = null;
        int limbHitreact = BarPolicy.HitreactUnspecified;
        bool limbHitreactRead = false;
        try
        {
            GameData.EnemyBalancingDataBlock balancing = enemy.EnemyBalancingData;
            data = balancing != null ? balancing.Health : null;
            if (data != null)
            {
                limbHitreact = (int)data.HitreactOnLimbDestruction;   // ES_HitreactType, pinned in BarPolicy
                limbHitreactRead = true;
            }
        }
        catch (Exception error) { Warn("stagger-hitreact-switch", error.Message); }

        var limbGroup = new BarPolicy.StaggerGroupBuilder();
        var torsoGroup = new BarPolicy.StaggerGroupBuilder();
        // 1.2.25: the part items need POSITIVE evidence. Only an authored stagger reaction (Micro/Light/Heavy) allows the
        // capacity of a live breakable part to be claimed; everything else omits both part items:
        //   * None (1)                              - the game plays no hitreact when a limb breaks;
        //   * Unspecified (0)                       - unauthored/unknown: not proof of anything. This is explicitly NOT a
        //                                             claim that the enemy is immune - the item is simply not shown;
        //   * ToDeath (5)/InstantRagdollDeath (6)   - the reaction is the death itself, not a stagger threshold;
        //   * any unknown/mod value, and an unreadable switch, are equally unproven and equally omitted.
        if (!limbHitreactRead || !BarPolicy.LimbBreakIsHitreact(limbHitreact))
        {
            if (LogStaggerPartBudget.TryUse(4))
                Plugin.Instance?.Log.LogInfo($"[BAR] stagger=part;shown=no;reason={(limbHitreactRead ? "no-confirmed-limb-hitreact" : "switch-unreadable")};hitreactOnLimbDestruction={limbHitreact};note=parts-omitted-not-immune");
        }
        else
        {
            try
            {
                Dam_EnemyDamageBase damage = enemy.Damage;
                var limbs = damage != null ? damage.DamageLimbs : null;
                long headPointer = 0;
                try { var head = enemy.m_headLimb; if (head != null && head.Pointer != IntPtr.Zero) headPointer = head.Pointer.ToInt64(); }
                catch (Exception error) { Warn("stagger-head", error.Message); }
                if (limbs != null)
                {
                    for (int i = 0; i < limbs.Length; i++)
                    {
                        var limb = limbs[i];
                        if (limb == null) continue;
                        bool destroyed;
                        float capacity;
                        int bodyPart;
                        try
                        {
                            if (headPointer != 0 && limb.Pointer != IntPtr.Zero && limb.Pointer.ToInt64() == headPointer) continue;
                            destroyed = limb.IsDestroyed;
                            var destruction = limb.m_destruction;
                            if (destruction == null || !destruction.HasDestruction()) continue;   // not a destroyable limb
                            bodyPart = (int)destruction.m_bodyPart;                                 // anatomical enum, not eLimbDamageType
                            capacity = limb.m_healthMax;                                            // fixed max, never m_health
                        }
                        catch (Exception error) { Warn("stagger-limb", error.Message); continue; }
                        if (destroyed) continue;
                        BarPolicy.StaggerBodyGroup group = BarPolicy.BodyGroup(bodyPart);
                        if (group == BarPolicy.StaggerBodyGroup.Limbs) limbGroup.Add(capacity);
                        else if (group == BarPolicy.StaggerBodyGroup.Torso) torsoGroup.Add(capacity);
                        else if (LogStaggerPartBudget.TryUse(4))
                            Plugin.Instance?.Log.LogInfo($"[BAR] stagger=part;grouped=no;bodyPart={bodyPart};limbIndex={i};note=unspecified-head-or-mod-part-not-a-limb-or-torso");
                    }
                }
            }
            catch (Exception error) { Warn("stagger-limbs", error.Message); }
        }

        bool hasNormal = false;
        float threshold = 0f;
        try
        {
            if (data != null)
            {
                threshold = data.DamageUntilHitreact;
                hasNormal = BarPolicy.IsUsableThreshold(threshold);
            }
        }
        catch (Exception error) { Warn("stagger-hitreact", error.Message); }
        if (!hasNormal && LogStaggerBudget.TryUse(4))
            Plugin.Instance?.Log.LogInfo($"[BAR] stagger=normal;shown=no;reason={(data != null ? "threshold-unusable" : "config-absent")};damageUntilHitreact={threshold:0.###};note=the-threshold-itself-is-shown-no-subtraction");
        return new BarPolicy.StaggerValues(limbGroup.Build(), torsoGroup.Build(), hasNormal, hasNormal ? threshold : 0f);
    }


    // Single read path, unchanged since 1.2.9: the bar mirrors the enemy's own Damage.Health/HealthMax.
    // With DamageSync installed on both machines the client's Health is host-authoritative, so no
    // local source-selection seam is needed here.
    private static void ReadHealth(EnemyAgent enemy, out float health, out float maxHealth)
    {
        health = 0f;
        maxHealth = 0f;
        float localHealth = 0f;
        float localMax = 0f;
        bool localUsable = false;
        try
        {
            Dam_EnemyDamageBase damage = enemy.Damage;
            if (damage != null)
            {
                health = damage.Health;
                maxHealth = damage.HealthMax;
                localHealth = health;
                localMax = maxHealth;
                localUsable = localMax > 0f;
            }
        }
        catch { }
        // Task 3: prefer HawCore's Host snapshot; fall back to the local reading (DamageSyncCompat
        // when the DamageSync plugin is loaded, else LocalFallback). The local read above is unchanged.
        HealthReading reading = HawCoreHealthLink.Read(SafeNetworkId(enemy), localHealth, localMax, localUsable, Plugin.DamageSyncLoaded);
        health = reading.Health;
        maxHealth = reading.MaxHealth;
    }

    private static long SafeNetworkId(EnemyAgent enemy)
    {
        try { return enemy != null ? enemy.GlobalID : 0L; } catch { return 0L; }
    }

    private static int SafeId(EnemyAgent enemy)
    {
        try { return enemy.GetInstanceID(); } catch { return int.MinValue; }
    }

    private static uint SafeDataId(EnemyAgent enemy)
    {
        try { return enemy.EnemyDataID; } catch { return 0u; }
    }

    // Hard stop: no target, no cached anchor, fade already finished, so nothing can be drawn. The frozen kill frame and
    // the drawn-rect record go with it: turning the HUD off (or an exception) must not leave a death frame on screen.
    private static void Drop()
    {
        _target = null;
        _haveTarget = false;
        _hasAnchor = false;
        _shownFor = 0f;
        _lostFor = BarPolicy.DroppedLostSeconds;
        ClearDrawnFrame();
        ClearDeath();
    }


    // Which object produced the last ON-SCREEN column. Cleared whenever that column is no longer provably on screen (a
    // Hidden placement, the end of the loss fade, a despawn, a reuse), so a later death can never freeze an old position.
    private static void ClearDrawnFrame()
    {
        _lastBarWidth = 0f;
        _lastBarHeight = 0f;
        _freezes.ClearDrawn();
    }

    // A frame where the target was held but nothing could be placed (no camera, no contour and no head point, a
    // projection behind the camera, an exception) is NOT a drawn frame: the cached rect and the drawn identity go with
    // it, so a death arriving right after such a frame can never restore an older position.
    private static bool UnusableFrame()
    {
        ClearDrawnFrame();
        return false;
    }

    // The cached label text belongs to one object and one frame; a reused or dropped target must never inherit it.
    private static void ClearLabelCache()
    {
        _labelName = string.Empty;
        _labelPart = string.Empty;
        _labelNumbers = string.Empty;
        _labelDistance = string.Empty;
        _labelHealth = int.MinValue;
        _labelMaxHealth = int.MinValue;
        _labelSourceName = null;
        _labelSourcePart = null;
        _distanceDecimetres = int.MinValue;
    }
    // ---- 1.2.38: the frozen kill frame -----------------------------------------------------------------------------
    // Called by whoever already owns the game's death hooks (EnemyAgent.OnDead, Dam_EnemyDamageBase.InstantDead). It is
    // read-only, and it allocates nothing unless the dead enemy IS the focused column: every other kill returns on the
    // pointer compare. Same rules as the rest of the bar - no gameplay call, no health write, no scene scan.
    internal static void OnDeath(EnemyAgent agent)
    {
        if (agent == null) return;
        try
        {
            long pointer = SafePointer(agent);
            int id = SafeId(agent);
            if (!IsFocusedObject(pointer, id)) return;
            // A duplicate callback for the same object must never extend or restart the freeze.
            if (_freezes.IsFrozenOwner(pointer, id)) return;
            FreezeDeath(pointer, id);
        }
        catch { }
    }

    // The game recycles EnemyAgent instances, so a pooled clone can come back as the SAME native object. The two
    // notifications below are optional hardening with DIFFERENT jobs: a despawn only drops the focus cache, a reuse is a
    // new generation and is the only thing that may throw an already-frozen frame away.
    internal static void OnSetup(EnemyAgent agent) => ReusedObject(agent);

    internal static void OnDespawn(EnemyAgent agent) => FocusLost(agent);

    // A despawn drops the FOCUS cache for that object and nothing else. The frozen kill frame is pure data (strings plus
    // the rect the player last saw) and still has to play out its 0.30 s + 0.15 s, so a despawn arriving on the same
    // frame as the death must not wipe it. What this does guarantee is that a later OnDeath for the SAME pointer can no
    // longer match anything, so a stale column cannot be resurrected.
    private static void FocusLost(EnemyAgent agent)
    {
        if (agent == null) return;
        try
        {
            long pointer = SafePointer(agent);
            int id = SafeId(agent);
            // The measured contour dies with the object, whatever it used to be: a despawn of a NON-current enemy used to
            // return early and leave its stale box cached for the next frame that reuses the pointer.
            EnemyFocus.InvalidateSilhouette(agent);
            ForgetFocus(pointer, id);
        }
        catch { }
    }

    // Drops the FOCUS cache of the object the column was held on. The frozen kill frame is pure data (the strings plus
    // the rect the player last saw) and still has to play its 0.30 s + 0.15 s, so a despawn arriving on the death frame
    // of that SAME object must not wipe its name, distance, readout or rect - only its focus entry. Every other object is
    // released in full: no fade of an old column may run for a recycled enemy, and no cached text may be reused.
    private static void ForgetFocus(long pointer, int id)
    {
        if (pointer == 0 || _lastTargetPointer == 0 || pointer != _lastTargetPointer) return;
        bool frozenOwner = _freezes.KeepsFrozenFrameOnFocusLoss(pointer, id);
        // A later OnDeath for the SAME pointer can no longer match anything, so a stale column cannot be resurrected and
        // a duplicate callback cannot restart the hold.
        _lastTargetPointer = 0L;
        _lastFocusAt = float.NegativeInfinity;
        _targetId = int.MinValue;
        _target = null;
        _haveTarget = false;
        _lastAliveHealth = 0f;
        _shownFor = 0f;
        _lostFor = BarPolicy.DroppedLostSeconds;
        _hasAnchor = false;
        _anchorX = 0f;
        _anchorY = 0f;
        if (frozenOwner) return;
        ClearDrawnFrame();
        ClearLabelCache();
    }

    // The same native object is alive again (a pooled clone): that is a NEW generation, so the PREVIOUS occupant's frozen
    // frame, its measured contour and its drawn rect are dropped here - and only here. A Setup for any OTHER object is
    // none of our business: it may not drop the focused column, and it certainly may not throw away a frozen frame that
    // still owes the player its 0.30 s + 0.15 s (a different enemy spawning must never cut another enemy's kill frame).
    private static void ReusedObject(EnemyAgent agent)
    {
        if (agent == null) return;
        try
        {
            long pointer = SafePointer(agent);
            int id = SafeId(agent);
            EnemyFocus.InvalidateSilhouette(agent);
            if (!_freezes.ReleasesOnSetup(pointer, id, _lastTargetPointer, _targetId)) return;
            bool frozenOwner = _freezes.IsFrozenOwner(pointer, id);
            ForgetFocus(pointer, id);
            ClearDrawnFrame();
            if (frozenOwner) ClearDeath();
        }
        catch { }
    }

    // True only for the object the column was (or, within OnDeathGraceSeconds, just was) focused on: native pointer AND
    // instance id - never the enemy's species/DataID, which every member of a type shares.
    private static bool IsFocusedObject(long pointer, int id)
    {
        if (pointer == 0 && id == int.MinValue) return false;
        // Both halves are authoritative whenever both are known, so a pointer that matches while the instance id does not
        // is a DIFFERENT object (a recycled slot) and must be rejected - never "either half matched".
        if (!BarPolicy.SameIdentity(pointer, id, _lastTargetPointer, _targetId)) return false;
        if (_haveTarget && _target != null) return true;
        // Focus was dropped in this same frame (or the enemy died between two ticks): still attributable to the object
        // the player was looking at, but only inside a short window. An old kill can never resurrect a column.
        return Time.unscaledTime - _lastFocusAt <= OnDeathGraceSeconds;
    }

    private static void FreezeDeath(long pointer, int id)
    {
        // Only a column that is really ON SCREEN and belongs to THIS object may be frozen. A target that was just switched
        // in has no rect of its own yet, and the previous target's rect is not evidence - freezing it would put the wrong
        // name on the wrong screen position. No drawn frame of this object means no frozen frame at all, and the book
        // refuses BEFORE any state is written.
        if (!(_lastBarWidth > 0f && _lastBarHeight > 0f)) return;
        if (!_freezes.TryBeginFreeze(pointer, id)) return;
        _deathAt = Time.unscaledTime;
        _deathDistance = _distance;
        bool showName = Plugin.EnemyBarShowName == null || Plugin.EnemyBarShowName.Value;
        bool showNumbers = Plugin.EnemyBarShowNumbers == null || Plugin.EnemyBarShowNumbers.Value;
        string language = Plugin.Language != null ? Plugin.Language.Value : "zh";
        string name = _labelName.Length > 0 ? _labelName : BarPolicy.TrimName(_name);
        // The name keeps its row and gains the suffix. With the name switch off the suffix stands alone, so a kill is
        // still confirmed instead of re-enabling a label the player turned off.
        _labelName = showName ? BarPolicy.DeathName(name, language) : BarPolicy.DeathSuffix(language);
        // A dead enemy has no weakspot left to annotate and no durability left to claim, so those rows are dropped.
        _labelPart = string.Empty;
        _labelStagger = string.Empty;
        _stagger = BarPolicy.StaggerValues.None;
        _staggerTargetId = int.MinValue;
        _labelNumbers = showNumbers ? BarPolicy.Readout(0f, _maxHealth) : string.Empty;
        int decimetres = showName ? BarPolicy.DistanceDecimetres(_deathDistance) : -1;
        _distanceDecimetres = decimetres;
        _labelDistance = decimetres < 0 ? string.Empty : BarPolicy.DistanceText(decimetres);
        // Exactly the frame the player last saw: the rect the column was drawn in, not a recomputed guess.
        _deathBarX = _lastBarX;
        _deathBarY = _lastBarY;
        _deathBarWidth = _lastBarWidth;
        _deathBarHeight = _lastBarHeight;
        _labelHealth = BarPolicy.DisplayValue(0f);
        _labelMaxHealth = BarPolicy.DisplayValue(_maxHealth);
        _labelNamed = showName;
        _labelPartVisible = false;
        _labelNumbered = showNumbers;
        _labelSourceName = _name;
        _labelSourcePart = string.Empty;
    }

    // The freeze is over: the next frame rebuilds every label from the live target, so no frozen text can survive. The
    // drawn-frame record goes with it, so the same rect cannot be frozen a second time by a repeated notification.
    private static void ClearDeath()
    {
        _freezes.ClearFreeze();
        ClearDrawnFrame();
        _deathAt = float.NegativeInfinity;
        _deathDistance = 0f;
        _deathBarX = 0f;
        _deathBarY = 0f;
        _staggerLayout = default;
        _staggerTokenCount = 0;
        _deathBarWidth = 0f;
        _deathBarHeight = 0f;
        ClearLabelCache();
        _labelNamed = false;
        _labelPartVisible = false;
        _labelNumbered = false;
    }

    // Fallback for the same real death, seen on the frame the focused enemy's health reaches 0 while focus is still held
    // (the hook above normally fires first). Occlusion, walking away, leaving range and pooling never reach this: they
    // do not produce health 0 for a damage component that was alive one frame earlier.
    private static void ObserveDeath(EnemyAgent enemy)
    {
        long pointer = SafePointer(enemy);
        int id = SafeId(enemy);
        if (_freezes.IsFrozenOwner(pointer, id)) return;
        FreezeDeath(pointer, id);
    }

    private static long SafePointer(EnemyAgent enemy)
    {
        try { return enemy != null && enemy.Pointer != IntPtr.Zero ? enemy.Pointer.ToInt64() : 0L; }
        catch { return 0L; }
    }

    private static void LogFocus(bool focused)
    {
        if (focused == _wasFocused) return;
        _wasFocused = focused;
        if (Plugin.EnemyBarLogFocus == null || !Plugin.EnemyBarLogFocus.Value) return;
        if (FocusChangeBudget.TryUse(16))
            Plugin.Instance?.Log.LogInfo($"[BAR] reason={EnemyFocus.Reason};focused={focused};hits={EnemyFocus.HitsSeen};enemyHits={EnemyFocus.EnemyHits};mask=0x{EnemyFocus.MaskValue:X8};distance={EnemyFocus.Distance:0.0}m");
    }

    private static void Warn(string stage, string detail)
    {
        if (WarningBudget.TryUse(5)) Plugin.Instance?.Log.LogWarning("[BAR] " + stage + ": " + detail);
    }
}
