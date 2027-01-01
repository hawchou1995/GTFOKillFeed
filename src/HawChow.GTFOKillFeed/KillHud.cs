using System;
using System.IO;
using UnityEngine;

namespace HawChow.GTFOKillFeed;

public sealed class KillHud : MonoBehaviour
{
    internal static readonly Color Ink = new(0.91f, 0.925f, 0.92f);
    internal static readonly Color Accent = new(0.90f, 0.67f, 0.34f);
    internal static readonly Color HeavyTone = new(0.73f, 0.16f, 0.16f);
    private Texture2D _normalIcon, _weakIcon, _heavyIcon;
    private readonly IconTextureCache _icons = new();
    private string _normalPath, _weakPath, _heavyPath;
    private GUIStyle _titleStyle, _detailStyle, _metricStyle, _pointsStyle;
    private readonly HudTextCache _text;
    private float _resolution;
    private int _styleStep;
    private VisibleKillCard[] _snapshot;
    private VisibleKillCard[] _gearSnapshot;
    private (int Hits, int Kills, int Streak, bool Estimated, bool Chinese) _scoreKey;
    private string _summary, _points;
    private readonly GUIContent _measure = new("");
    private static readonly Color Gold = new(1f, 0.79f, 0.39f);
    private bool _visible = true, _iconsLogged;
    private bool _masterActive = true;
    private int _warnings;
    private int _layoutLogs;
    private readonly System.Collections.Generic.Dictionary<string, float> _gearProbeAt = new();
    private readonly System.Collections.Generic.HashSet<string> _gearUnresolvedLogged = new();
    private readonly System.Collections.Generic.HashSet<(string Key,string Path)> _gearResolvedLogged = new();
    private string[] _gearTickedKeys = new string[8];
    internal static KillHud Instance;
    public KillHud(IntPtr pointer) : base(pointer) { _text = new HudTextCache(MeasureText); }
    private void Update()
    {
        long updateTiming=HudStageTiming.Begin();
        try
        {
            float now = Time.unscaledTime;
            long timing=HudStageTiming.Begin();
            EnemyNames.Tick(now);
            Plugin.TickConfigHotReload(now);
            HudStageTiming.End(timing,"KillHud.names/config");
            if (!Plugin.MasterEnabled)
            {
                if (_masterActive)
                {
                    _masterActive = false;
                    KillTracker.Reset("master-disabled");
                    EnemyBar.Reset();
                }
                return;
            }
            if (!_masterActive)
            {
                _masterActive = true;
                KillTracker.ObserveState(GameStateManager.CurrentStateName);
            }
            // 1.2.55: push HawCore's shared combo window into local scoring every frame from Update,
            // so score window refreshes never depend on OnGUI or on the HUD being visible.
            HawCoreScores.SyncWindow();
            timing=HudStageTiming.Begin();
            DamageNumbers.Tick(now); CorpseFeedback.Tick(now); TeammateMarks.Tick(now, _visible);
            HudStageTiming.End(timing,"KillHud.damage/corpse/teammates");
            timing=HudStageTiming.Begin();
            TickCardIcons(now);
            HudStageTiming.End(timing,"KillHud.card icons (inclusive)");
            timing=HudStageTiming.Begin();
            KillIconHud.Tick(now);
            KillCounterHud.Tick(now);
            HudStageTiming.End(timing,"KillHud.head icons/counter");
            if (!Plugin.Enabled.Value) return;
            if (Plugin.ToggleKey.Value != KeyCode.None && Input.GetKeyDown(Plugin.ToggleKey.Value)) _visible = !_visible;
            if (Plugin.PreviewKey.Value != KeyCode.None && Input.GetKeyDown(Plugin.PreviewKey.Value))
            {
                KillTracker.AddPreview(false); KillTracker.AddPreview(true); DamageNumbers.Preview();
            }
            timing=HudStageTiming.Begin();
            EnemyBar.Tick(now, _visible);
            HudStageTiming.End(timing,"KillHud.enemy bar");
        }
        catch (Exception error) { Warn("update", error.Message); }
        finally { HudStageTiming.End(updateTiming,"KillHud.Update (inclusive)"); }
    }
    private void OnGUI()
    {
        if (!_visible || Plugin.Enabled == null || !Plugin.Enabled.Value || Event.current.type != EventType.Repaint) return;
        Color previous = GUI.color;
        long timing=HudStageTiming.Begin();
        try
        {
            bool cardStyleWork = _styleStep < 4;
            PrepareNextStyle();
            if (!cardStyleWork) EnemyBar.PrepareNextStyle();
            VisibleIcons();
            DamageNumbers.Draw();
            EnemyBar.Draw();
            TeammateMarks.Draw();
            KillCounterHud.Draw(_normalIcon, _weakIcon, _heavyIcon);
            // Head icons and cards are independent. A client estimate never mints an icon.
            KillIconHud.Draw();
            DrawCards();
        }
        catch (Exception error) { Warn("draw", error.Message); }
        finally { GUI.color = previous; HudStageTiming.End(timing,"KillHud.OnGUI paint"); }
    }
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private static string CardTitle(KillCard card, bool zh)
    {
        if (card.Title.Text != null && card.Title.Chinese == zh) return card.Title.Text;
        string verdict = card.Tier == KillTier.Boss ? (zh ? "重装击杀" : "HEAVY KILL")
            : card.Kind == KillKind.Weakspot ? (zh ? "弱点击杀" : "WEAKPOINT") : (zh ? "击杀" : "KILL");
        string enemy = GearCredit.Clean(FeedbackPolicy.CardDetail(card, false, false));
        card.Title = (zh, (card.Estimated ? "~ " : "") + verdict + "   " + enemy);
        return card.Title.Text;
    }

    private static string GearLine(KillCard card)
        => !string.IsNullOrEmpty(card.Source.Name) ? card.Source.Name
            : GearIconPolicy.FallbackLabel(card.Source.Origin, Plugin.Language != null && KillPolicy.IsChinese(Plugin.Language.Value)) ?? string.Empty;

    private static readonly Color GearTone = new(0.74f, 0.87f, 0.91f);

    private static Color RunColor(uint? rgba)
    {
        if (!rgba.HasValue) return GearTone;
        uint value = rgba.Value;
        return new Color((value >> 24) / 255f, ((value >> 16) & 255u) / 255f,
            ((value >> 8) & 255u) / 255f, (value & 255u) / 255f);
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private float GearWidth(KillCard card, string line, float scale)
    {
        float slot = GearIconPolicy.SlotWidth(scale);
        var styled = card.Source.StyledName;
        if (styled == null) return slot + (line.Length == 0 ? 0f : TextWidth(_detailStyle, line));
        float width = slot;
        foreach (var run in styled.Runs) width += TextWidth(_detailStyle, run.Text);
        return width;
    }

    // A capturing local function here becomes a separate instance method with a ref display struct.
    // ClassInjector inspects that generated signature even when DrawGear itself is hidden.
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private float PaintGearRun(Rect row, float cursor, float space, string value, Color color, float alpha, float scale)
    {
        if (space <= 0f || string.IsNullOrEmpty(value)) return 0f;
        string fitted = Fit(_detailStyle, value, space);
        float width = Mathf.Min(space, TextWidth(_detailStyle, fitted));
        Label(new Rect(cursor, row.y, width, row.height), fitted, _detailStyle, color, alpha * color.a, scale);
        return width;
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private void DrawGear(Rect rect, KillCard card, string line, float alpha, float scale)
    {
        float slotSize = GearIconPolicy.IconSize(scale);
        var box = GearIconPolicy.Square(rect.x, rect.y + (rect.height - slotSize) * 0.5f, slotSize);
        var slotRect = new Rect(box.X, box.Y, box.Width, box.Height);
        Texture2D texture = card.Source.IconKey != null ? _icons.Texture(card.Source.IconKey) : null;
        if (texture != null)
        {
            GUI.color = new Color(1f, 1f, 1f, alpha);
            GUI.DrawTexture(slotRect, texture, ScaleMode.ScaleToFit, true);
        }
        else
        {
            // 1.2.63: no generated texture yet (or none exists for a picked consumable mine /
            // fallback tool): draw the explicit tool/explosion silhouette instead of an empty slot.
            if (GearIconPolicy.FallbackRects(card.Source.Origin) != null)
            {
                GearGlyphPainter.Paint(slotRect, card.Source.Origin, alpha, scale);
            }
            else
            {
                // The same square placeholder is used while a gun icon is loading and when the game has no
                // icon for this gear, so the second row never jumps or stretches.
                GUI.color = new Color(0.55f, 0.62f, 0.65f, 0.16f * alpha);
                GUI.DrawTexture(slotRect, Texture2D.whiteTexture);
                GUI.color = new Color(0.66f, 0.72f, 0.75f, 0.34f * alpha);
                float edge = Mathf.Max(1f, scale);
                GUI.DrawTexture(new Rect(slotRect.x, slotRect.y, slotRect.width, edge), Texture2D.whiteTexture);
                GUI.DrawTexture(new Rect(slotRect.x, slotRect.yMax - edge, slotRect.width, edge), Texture2D.whiteTexture);
                GUI.DrawTexture(new Rect(slotRect.x, slotRect.y, edge, slotRect.height), Texture2D.whiteTexture);
                GUI.DrawTexture(new Rect(slotRect.xMax - edge, slotRect.y, edge, slotRect.height), Texture2D.whiteTexture);
            }
        }
        if (string.IsNullOrEmpty(line)) return;
        float slotWidth = GearIconPolicy.SlotWidth(scale);
        var textRect = new Rect(rect.x + slotWidth, rect.y, Mathf.Max(0f, rect.width - slotWidth), rect.height);
        if (textRect.width <= 0f) return;
        var styled = card.Source.StyledName;
        if (styled == null)
        {
            Label(textRect, Fit(_detailStyle, line, textRect.width), _detailStyle, GearTone, alpha, scale);
            return;
        }
        float cursor = textRect.x;
        int bodyEnd = styled.BadgeIndex < 0 ? styled.Runs.Length : styled.BadgeIndex;
        float reserve = 0f;
        for (int i = bodyEnd; i < styled.Runs.Length; i++) reserve += TextWidth(_detailStyle, styled.Runs[i].Text);
        if (reserve > textRect.width * 0.50f) { reserve = 0f; bodyEnd = styled.Runs.Length; }
        for (int i = 0; i < bodyEnd; i++)
        {
            var run = styled.Runs[i];
            float space = textRect.xMax - cursor - reserve;
            cursor += PaintGearRun(textRect, cursor, space, run.Text, RunColor(run.Rgba), alpha, scale);
            if (TextWidth(_detailStyle, run.Text) > space + 0.01f) break;
        }
        for (int i = bodyEnd; i < styled.Runs.Length; i++)
        {
            var run = styled.Runs[i];
            cursor += PaintGearRun(textRect, cursor, textRect.xMax - cursor, run.Text, RunColor(run.Rgba), alpha, scale);
        }
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private float TextWidth(GUIStyle style, string text) => _text.Width(style, text);

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private float MeasureText(object style, string text)
    {
        _measure.text = text;
        return Mathf.Ceil(((GUIStyle)style).CalcSize(_measure).x) + 1f;
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private string Fit(GUIStyle style, string text, float width) => _text.Fit(style, text, width);

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private float MetricsWidth(KillCard card, float scale, bool showDistance, bool showHealth)
    {
        float distance = showDistance ? TextWidth(_metricStyle, card.DistanceText) : 0;
        float health = showHealth ? TextWidth(_metricStyle, card.HealthText) : 0;
        float width = Mathf.Max(distance, health);
        return width > 0 ? width + 16f * scale : 0f;
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private float MeasureCardWidth(VisibleKillCard visible, float iconSize, float scale, float maxWidth, bool zh, bool showDistance, bool showHealth)
    {
        var card = visible.Card;
        float text = Mathf.Max(TextWidth(_titleStyle, CardTitle(card, zh)), GearWidth(card, GearLine(card), scale));
        return FeedbackPolicy.CardWidth(iconSize, Mathf.Max(182f * scale, text + MetricsWidth(card, scale, showDistance, showHealth) + 3f), scale, maxWidth);
    }

    private static void Label(Rect box, string value, GUIStyle style, Color tone, float alpha, float scale)
    {
        if (string.IsNullOrEmpty(value) || box.width <= 0) return;
        GUI.color = new Color(0.01f, 0.02f, 0.025f, 0.85f * alpha);
        GUI.Label(new Rect(box.x + scale, box.y + scale, box.width, box.height), value, style);
        GUI.color = new Color(tone.r, tone.g, tone.b, alpha);
        GUI.Label(box, value, style);
    }
    // Height of one card: icon + padding, plus the flight badge row when the kill is a flyer. The badge sits
    // BELOW the icon box (same geometry as the head-top path, review I5) so the row has to be reserved.
    private static float CardHeight(float iconSize, float scale)
    {
        float baseHeight = GearIconPolicy.BaseCardHeight(iconSize, scale);
        float badge = KillIconPolicy.BadgeSize(iconSize);
        return badge > 1f ? baseHeight + badge + KillIconPolicy.BadgeGap(iconSize) : baseHeight;
    }
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private void DrawCard(VisibleKillCard visible, Rect rect, float iconSize, float scale, bool zh, bool showDistance, bool showHealth, float panel)
    {
        var card = visible.Card;
        bool weak = card.Kind == KillKind.Weakspot;
        float alpha = visible.Alpha;
        GUI.color = new Color(0.055f, 0.064f, 0.068f, panel * alpha);
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
        GUI.color = new Color(0.28f, 0.31f, 0.32f, FeedbackPolicy.RuleAlpha(panel) * alpha);
        GUI.DrawTexture(new Rect(rect.x, rect.y, rect.width, scale), Texture2D.whiteTexture);
        Color tone = card.Tier == KillTier.Boss ? HeavyTone : weak ? Accent : Ink;
        float badge = KillIconPolicy.BadgeSize(iconSize), badgeGap = KillIconPolicy.BadgeGap(iconSize);
        float badgeSpace = card.Flight == KillFlight.None ? 0 : badge + badgeGap;
        var iconRect = new Rect(rect.x + 8f * scale, rect.y + (rect.height - iconSize - badgeSpace) * 0.5f, iconSize, iconSize);
        GUI.color = new Color(1, 1, 1, alpha);
        // The icon family follows the SAME tier the kill cue consumed (light/medium/heavy), through the one
        // shared mapping in KillIconPolicy - the killing limb NEVER picks the raster (1.2.15 did, so a weakspot
        // kill of a low-health enemy drew the medium raster on the card and the light one above the head).
        var texture = TierIcon(card.Tier);
        if (texture != null) GUI.DrawTexture(iconRect, texture, ScaleMode.ScaleToFit, true);
        // Flight identity stays readable in card mode too, and with the SAME geometry as the head-top path:
        // one badge row below the icon box (review I5). CardHeight reserves that row.
        KillIconHud.DrawFlightMark(card.Flight, iconRect.center.x, iconRect.yMax + badgeGap, badge, alpha);
        float left = iconRect.xMax + 10f * scale;
        float available = rect.xMax - left - 12f * scale;
        float metricsDesired = MetricsWidth(card, scale, showDistance, showHealth);
        float metrics = GearIconPolicy.MetricsWidth(available, metricsDesired, scale);
        float body = Mathf.Max(0f, available - metrics);
        float top = rect.center.y - GearIconPolicy.ContentHeight(scale) * 0.5f;
        var first = new Rect(left, top, body, 21f * scale);
        var second = new Rect(left, top + 22f * scale, body, GearIconPolicy.RowHeight(scale));
        Label(first, Fit(_titleStyle, CardTitle(card, zh), body), _titleStyle, tone, alpha, scale);
        DrawGear(second, card, GearLine(card), alpha, scale);
        float right = left + body + 10f * scale;
        float slot = Mathf.Max(0, metrics - 10f * scale);
        if (showDistance) Label(new Rect(right, first.y, slot, first.height), Fit(_metricStyle, card.DistanceText, slot), _metricStyle, Ink, alpha, scale);
        if (showHealth) Label(new Rect(right, second.y, slot, second.height), Fit(_metricStyle, card.HealthText, slot), _metricStyle, Ink, alpha * 0.85f, scale);
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private void DrawScore(ScoreView score, float y, float scale, float maximum, int screenW, float horizontalOffset, bool zh)
    {
        if (score.Alpha <= 0 || (score.HitPoints == 0 && score.KillPoints == 0)) return;
        var key = (score.HitPoints, score.KillPoints, score.Streak, score.Estimated, zh);
        if (_scoreKey != key)
        {
            _summary = score.Breakdown(zh);
            _points = (score.Estimated ? "~+" : "+") + KillCounterTotals.Saturate(score.HitPoints, score.KillPoints);
            _scoreKey = key;
        }
        string summary = _summary, points = _points;
        float number = TextWidth(_pointsStyle, points);
        float gap = 20f * scale;
        float width = Mathf.Min(maximum, TextWidth(_detailStyle, summary) + number + gap + 3f);
        float x = FeedbackPolicy.CenteredCardX(screenW, width, horizontalOffset, 12f);
        float left = Mathf.Max(0f, width - number - gap);
        Label(new Rect(x, y, left, 24f * scale), Fit(_detailStyle, summary, left), _detailStyle, Ink, score.Alpha, scale);
        Label(new Rect(x + width - number, y, number, 24f * scale), points, _pointsStyle, Gold, score.Alpha, scale);
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private void DrawCards()
    {
        EnsureStylesForDraw();
        float now = Time.unscaledTime;
        VisibleKillCard[] cards = _snapshot = KillTracker.Snapshot(now, _snapshot);
        int painted = 0;
        int logMask = 0;
        bool cardEnabled = Plugin.KillCardEnabled == null || Plugin.KillCardEnabled.Value;
        for (int i = 0; i < cards.Length; i++)
            if (PaintsCard(cards[i].Card, cardEnabled)) cards[painted++] = cards[i];
        if (!cardEnabled) return;
        ScoreView score = KillTracker.RecentScore();
        if (painted == 0 && score.Alpha <= 0) return;
        int screenW = Screen.width, screenH = Screen.height;
        float resolution = Mathf.Clamp(screenH / 1080f, 0.75f, 1.6f);
        _text.BeginFrame();
        if (_resolution != resolution)
        {
            _text.Reset();
            _titleStyle.fontSize = Mathf.RoundToInt(15f * resolution);
            _detailStyle.fontSize = Mathf.RoundToInt(13f * resolution);
            _metricStyle.fontSize = Mathf.RoundToInt(12f * resolution);
            _pointsStyle.fontSize = Mathf.RoundToInt(17f * resolution);
            _resolution = resolution;
        }
        float icon = FeedbackPolicy.Clamp(Plugin.IconSize.Value, 26f, 76f, KillDefaults.IconSize) * resolution;
        // Review I5: measure the tallest needed card (icon + the badge row when it is a flyer) once, so a
        // badge drawn below the icon box always stays inside the panel and the stack stays aligned.
        float height = CardHeight(icon, resolution);
        float step = height + 5f * resolution;
        int fit = Math.Max(1, (int)((screenH - 24f - 32f * resolution) / step));
        int first = Math.Max(0, painted - fit);
        float maxWidth = Mathf.Max(0f, Mathf.Min(screenW - 32f, 430f * resolution));
        float horizontalOffset = Plugin.HorizontalOffset.Value;
        float baseY = Mathf.Clamp(screenH * 0.78f + Plugin.VerticalOffset.Value,
            12f + Mathf.Max(0, painted - first - 1) * step, screenH - height - 32f * resolution - 12f);
        float maxDistance = Plugin.MaxDistance?.Value ?? KillDefaults.MaxDistance;
        bool zh = KillPolicy.IsChinese(Plugin.Language.Value);
        bool showDistance = Plugin.ShowDistance.Value, showHealth = Plugin.ShowEnemyHealth.Value;
        float panel = FeedbackPolicy.PanelAlpha(Plugin.BackgroundOpacity != null ? Plugin.BackgroundOpacity.Value : FeedbackPolicy.DefaultPanelOpacity);
        float width = 0f;
        for (int i = first; i < painted; i++)
        {
            var original = cards[i].Card;
            ref var view = ref original.Presentation;
            if (view.Card == null || view.Revision != EnemyNames.Revision || view.Limit != maxDistance)
                view = (EnemyNames.Revision, maxDistance, CardPresentation.Resolve(cards[i].Card, EnemyNames.Resolve, maxDistance));
            var shown = new VisibleKillCard(view.Card, cards[i].Alpha);
            if (_layoutLogs < 8 && !cards[i].Card.LayoutLogged)
            {
                cards[i].Card.LayoutLogged = true;
                logMask |= 1 << i;
            }
            cards[i] = shown;
            width = Mathf.Max(width, MeasureCardWidth(shown, icon, resolution, maxWidth, zh, showDistance, showHealth));
        }
        float x = FeedbackPolicy.CenteredCardX(screenW, width, horizontalOffset, 12f);
        for (int i = first; i < painted; i++)
        {
            var shown = cards[i];
            float age = Mathf.Max(0, now - shown.Card.CreatedAt);
            float t = 1f - Mathf.Clamp01(age / 0.16f);
            float enter = t >= 1f ? 1f : t <= 0f ? 0f : Mathf.Pow(t, 3f);
            float y = baseY - (painted - 1 - i) * step + enter * 7f * resolution;
            if ((logMask & (1 << i)) != 0 && _layoutLogs < 8)
            {
                _layoutLogs++;
                Plugin.Instance?.Log.LogInfo($"[HUD] card layout enemy={shown.Card.EnemyName};estimated={shown.Card.Estimated};gear={shown.Card.Source.Origin};x={x:0.0};width={width:0.0};center={x + width * 0.5f:0.0};screenCenter={screenW * 0.5f:0.0};screen={screenW}x{screenH}");
            }
            DrawCard(shown, new Rect(x, y, width, height), icon, resolution, zh, showDistance, showHealth, panel);
        }
        DrawScore(score, baseY + height + 8f * resolution, resolution, maxWidth, screenW, horizontalOffset, zh);
    }

    // The card channel is its own switch now: a card is painted whenever Card/Enabled is on, and the
    // head icon (KillIcon/HeadEnabled) is drawn independently. Both can show for the same kill.
    internal static bool PaintsCard(KillCard card, bool cardEnabled)
        => card != null && KillViewPolicy.CardVisible(cardEnabled, gameVisible: true);
    // Both presentations read the same three tier slots, which are themselves named by the one tier -> BFV
    // raster mapping in KillIconPolicy (KillIconPolicy.TierIconKey / TierIconFile).
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private Texture2D TierIcon(KillTier tier)
        => tier == KillTier.Elite ? _weakIcon : tier == KillTier.Boss ? _heavyIcon : _normalIcon;
    // Style preparation is spread across Repaint frames instead of building all four GUIStyles on the
    // first one. DrawCards still calls the bounded EnsureStyles fallback if a card arrives before then.
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private void PrepareNextStyle()
    {
        if (_styleStep == 0)
        {
            _titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 15, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip, richText = false, wordWrap = false, padding = new RectOffset(0,0,0,0) };
            _styleStep = 1;
            return;
        }
        if (_styleStep == 1)
        {
            _detailStyle = new GUIStyle(_titleStyle) { fontSize = 13, fontStyle = FontStyle.Normal };
            _styleStep = 2;
            return;
        }
        if (_styleStep == 2)
        {
            _metricStyle = new GUIStyle(_titleStyle) { fontSize = 12, alignment = TextAnchor.MiddleRight };
            _styleStep = 3;
            return;
        }
        if (_styleStep == 3)
        {
            _pointsStyle = new GUIStyle(_metricStyle);
            _styleStep = 4;
        }
    }
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private void EnsureStyles()
    {
        while (_styleStep < 4) PrepareNextStyle();
    }
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private void EnsureStylesForDraw()
    {
        if (_styleStep < 4) EnsureStyles();
    }
    // Icon files are only *scheduled* here (Update): the probe/read happens on a worker inside
    // IconPipeline, so a slow or locked PNG can never stall a frame and OnGUI never touches the disk.
    // The file names AND the cache keys come from KillIconPolicy, i.e. the very mapping the head-top
    // icons use, so the two presentations can never drift apart.
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private void TickCardIcons(float now)
    {
        if (_normalPath == null)
        {
            string root = IconTextureCache.IconRoot();
            _normalPath = Path.Combine(root, KillIconPolicy.TierIconFile(KillTier.Minor));
            _weakPath = Path.Combine(root, KillIconPolicy.TierIconFile(KillTier.Elite));
            _heavyPath = Path.Combine(root, KillIconPolicy.TierIconFile(KillTier.Boss));
        }
        _icons.Tick(KillIconPolicy.TierIconKey(KillTier.Minor), _normalPath, now);
        _icons.Tick(KillIconPolicy.TierIconKey(KillTier.Elite), _weakPath, now);
        _icons.Tick(KillIconPolicy.TierIconKey(KillTier.Boss), _heavyPath, now);
        // Gear icons are scheduled here (worker probe/read); OnGUI only looks up the applied texture.
        VisibleKillCard[] cards = _gearSnapshot = KillTracker.Snapshot(now, _gearSnapshot);
        if (_gearProbeAt.Count > 64) _gearProbeAt.Clear();
        int ticked = 0;
        for (int i = 0; i < cards.Length; i++)
        {
            GearCredit source = cards[i].Card.Source;
            if (string.IsNullOrEmpty(source.IconKey)) continue;
            string path = source.IconPath;
            if (string.IsNullOrEmpty(path) && GearIconPolicy.ShouldRequestGeneration(source.GearChecksum, path))
            {
                if (!_gearProbeAt.TryGetValue(source.IconKey, out float next) || now >= next)
                {
                    _gearProbeAt[source.IconKey] = now + GearIconPolicy.RetryResolveSeconds;
                    path = GearIconApi.Path(source.GearChecksum);
                }
            }
            if (string.IsNullOrEmpty(path))
            {
                if (_gearUnresolvedLogged.Add(source.IconKey))
                    Plugin.Instance?.Log.LogWarning($"[HUD] gear icon unresolved;key={source.IconKey};placeholder=kept");
                continue;
            }
            if (_gearResolvedLogged.Add((source.IconKey,path)))
                Plugin.Instance?.Log.LogInfo($"[HUD] gear icon path resolved;key={source.IconKey};file={HotReloadPolicy.SafeFileName(path)}");
            // Repeated ticks for the same icon in one pass are no-ops in IconPipeline (drain + in-flight +
            // probe throttle all short-circuit); the second card with the same weapon can skip the lookup.
            bool seen = false;
            for (int j = 0; j < ticked; j++) if (_gearTickedKeys[j] == source.IconKey) { seen = true; break; }
            if (seen) continue;
            if (ticked == _gearTickedKeys.Length) Array.Resize(ref _gearTickedKeys, ticked * 2);
            _gearTickedKeys[ticked++] = source.IconKey;
            _icons.Tick(source.IconKey, path, now);
        }
        if (_iconsLogged) return;
        _iconsLogged = true;
        Plugin.Instance?.Log.LogInfo($"[HUD] icon slots registered normal={HotReloadPolicy.SafeFileName(_normalPath)};weakspot={HotReloadPolicy.SafeFileName(_weakPath)};heavy={HotReloadPolicy.SafeFileName(_heavyPath)};layout=two-line;health-tiers=icon-family;hot-reload=stamp");
    }

    // OnGUI-side: pure lookup of whatever the pipeline last applied (may be null while the first
    // load is still running, which simply draws no icon for a frame or two).
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private void VisibleIcons()
    {
        _normalIcon = _icons.Texture(KillIconPolicy.TierIconKey(KillTier.Minor));
        _weakIcon = _icons.Texture(KillIconPolicy.TierIconKey(KillTier.Elite));
        _heavyIcon = _icons.Texture(KillIconPolicy.TierIconKey(KillTier.Boss));
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private void Warn(string stage, string detail) { if (_warnings++ < 5) Plugin.Instance?.Log.LogWarning("[HUD] " + stage + ": " + detail); }
}
