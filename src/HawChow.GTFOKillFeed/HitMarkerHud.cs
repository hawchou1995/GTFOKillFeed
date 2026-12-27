using System;
using System.IO;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace HawChow.GTFOKillFeed;

// The BFV hit/kill lines, drawn at the world position the game itself reports for the event. The vanilla
// crosshair layer is replaced at its world-position entry points (CrosshairGuiLayer.ShowHitIndicator /
// ShowDeathIndicator) and only for the events we can actually draw; anything else - friendly fire, a
// no-damage hit without a confirmed local armour impact, a projection outside the screen, the feature
// switched off, a missing patch - keeps the stock indicator untouched.
//
// 1.2.38: the default painter is geometry, not a raster. HitMarkerMotion turns one marker into a small list
// of strokes in 1080p centre-relative pixels; this class scales, tints and underlays them inside a single
// Repaint pass. The four bundled PNGs are still honoured: a file whose bytes differ from the shipped raster
// (identified by content hash, never by name) is treated as a custom icon and drawn as a sprite instead.
public sealed class HitMarkerHud : MonoBehaviour
{
    // Il2CppInterop wraps native objects through this constructor; ClassInjector + AddComponent fail
    // without it (same shape as KillHud / CorpseFeedback).
    public HitMarkerHud(IntPtr pointer) : base(pointer) { }

    internal static HitMarkerHud Instance;

    private struct Marker
    {
        internal Vector3 World;
        // Kill is its own marker kind; Part keeps the body part that produced this event so a kill can carry
        // the part its paired hit proved, and a hit that arrives after the kill can fill it in later.
        internal HitMarkerKind Kind;
        internal HitMarkerKind Part;
        internal float At;
        // The identity of the damage event this line belongs to (a never-reused local impact scope id, 0 when
        // the event could not be tied to one). Only an equal identity may merge two events (review F3).
        internal int Identity;
        internal long Receipt;
    }

    // Local damage scopes: published by the KillTracker prefixes (before the original damage call) and
    // consumed by the indicator event that belongs to them. This is the only armour source.
    private readonly ImpactScopeStack _impacts = new();

    private readonly IconTextureCache _icons = new();
    private readonly HexColorCache _normalColor = new();
    private readonly HexColorCache _weakColor = new();
    private readonly HexColorCache _armorColor = new();
    private readonly HexColorCache _killColor = new();
    private string _root, _normalPath, _weakPath, _armorPath, _killPath;
    private Texture2D _normal, _weak, _armor, _kill;
    private bool _iconsLogged;
    private int _warnings;

    private static readonly Func<Marker,float,bool> MarkerExpired = (marker,now) => HudPerfPolicy.Expired(now,marker.At,marker.Kind);
    private readonly Marker[] _markers = new Marker[HitMarkerPolicy.MaxCapacity];
    private int _count;
    private int _fired;
    private long _nextReceipt;
    private static bool _runtimeActive;

    // One reused stroke buffer for the whole Repaint pass: no allocation per marker, per frame or per event.
    private readonly MarkerStroke[] _strokes = new MarkerStroke[HitMarkerMotion.MaxStrokes];

    // The worker hashes the exact bytes accepted by the decoder. A rejected reload keeps both old values.
    private static readonly string[] ShippedHashes =
    {
        "C499654D44C46B2D0F660FA829147D0EA3E1A94764489F57996E55D773DB4722",
        "615CDABA0C288CE8750AA494589A5821120A2491F9E579FA366118E69ADC1EA0",
        "AFA715F3C16FAD726086A73422F624DF5EC708D40768AC4F8C0EFE4BF6F67486",
        "853CF4929DC7161759D6BDBB850DAD5911DB7EF033905FEBB5AA8E3BEF190DF2"
    };

    // 0.55 screen pixels of dark underlay on each side of every stroke, so a bright line stays readable on a
    // bright wall without turning the geometry into a bitmap.
    private const float UnderlayPixels = 0.55f;

    internal static bool Enabled()
        => _runtimeActive && Plugin.MasterEnabled && (Plugin.HitMarkerEnabled == null || Plugin.HitMarkerEnabled.Value);

    internal static int Fired => Instance != null ? Instance._fired : 0;
    internal static int ActiveMarkers => Instance != null ? Instance._count : 0;

    internal static void Reset(string reason)
    {
        var hud = Instance;
        if (hud == null) return;
        NativeDeathVisualBridge.Reset();
        hud._count = 0;
        hud._impacts.Reset();
        Plugin.Instance?.Log.LogInfo("[HITMARKER] cleared (" + reason + ")");
    }

    // ---- local impact scopes ----------------------------------------------------------------------
    // Called from the KillTracker PREFIXES (before the original damage method runs), so the context exists
    // while the game may show its hit indicator from inside that method. Only local sources qualify; a
    // remote hit never publishes a scope, so it can never be mistaken for the local player's armour hit.
    // The token is handed back to the finalizer, which pops it even when the original method throws.
    internal static int BeginImpact(Vector3 world, HitKind kind, bool local)
    {
        var hud = Instance;
        if (hud == null || !local || !Plugin.MasterEnabled) return 0;
        return hud._impacts.Push(world.x, world.y, world.z, kind, Time.frameCount);
    }

    internal static void EndImpact(int id)
    {
        var hud = Instance;
        if (hud != null) hud._impacts.Pop(id);
    }

    // ---- event entry points (called by the Harmony prefixes) -------------------------------------
    // Returns true only when this exact event was replaced, i.e. when the vanilla indicator may be skipped.
    internal static bool TryShow(Vector3 world, HitMarkerKind kind, int identity)
        => Instance != null && Enabled() && Instance.Submit(world, kind, kind, identity);

    internal static bool TryShowKill(Vector3 world) => TryShowKill(world, out _, out _);

    internal static bool TryShowKill(Vector3 world,out long receipt,out int identity)
    {
        receipt=0;identity=0;
        var hud = Instance;
        if (hud == null || !Enabled()) return false;
        // The death indicator of a lethal local blow arrives inside the SAME original damage call as the hit
        // indicator, so it claims the kill half of that one scope. Claiming it is independent of the part
        // half: with the hit channel off, the scope still resolves here exactly once.
        if (!hud._impacts.TryClaimKill(Time.frameCount, world.x, world.y, world.z, out identity))
            hud._impacts.TryIdentify(Time.frameCount, world.x, world.y, world.z, out identity);
        return hud.Submit(world, HitMarkerKind.Kill, hud._impacts.PartFor(identity), identity, out receipt);
    }

    internal static int NativeImpactIdentity(Vector3 world)
    {
        var hud=Instance;
        return hud!=null&&hud._impacts.TryIdentify(Time.frameCount,world.x,world.y,world.z,out int identity)?identity:0;
    }

    internal static bool NativeDeathDrawable(long receipt)
    {
        var hud=Instance;
        if(hud==null||!Enabled()||!Plugin.MarkerChannel(HitMarkerKind.Kill)||receipt<=0||!hud.IconReady(HitMarkerKind.Kill))return false;
        float now=Time.unscaledTime;
        for(int i=0;i<hud._count;i++)
        {
            var marker=hud._markers[i];
            if(marker.Receipt==receipt&&marker.Kind==HitMarkerKind.Kill&&now>=marker.At&&now-marker.At<HitMarkerPolicy.Lifetime(marker.Kind))
                return TryProject(marker.World,out _);
        }
        return false;
    }

    private bool Submit(Vector3 world, HitMarkerKind kind, HitMarkerKind part, int identity)
        => Submit(world,kind,part,identity,out _);

    private bool Submit(Vector3 world, HitMarkerKind kind, HitMarkerKind part, int identity,out long receipt)
    {
        receipt=0;
        if (!HitMarkerPolicy.AcceptsSubmission(Plugin.MarkerChannel(kind), kind)){if(kind==HitMarkerKind.Kill)NativeDeathVisualBridge.Trace(NativeDeathTraceReason.SubmitChannel);return false;}
        if (!IconReady(kind)){if(kind==HitMarkerKind.Kill)NativeDeathVisualBridge.Trace(NativeDeathTraceReason.SubmitIcon);return false;}
        if (!TryProject(world, out _)){if(kind==HitMarkerKind.Kill)NativeDeathVisualBridge.Trace(NativeDeathTraceReason.SubmitProjection);return false;}
        HitMarkerAction action = Resolve(world, kind, part, identity, Time.unscaledTime, out receipt);
        if (action == HitMarkerAction.Dropped){if(kind==HitMarkerKind.Kill)NativeDeathVisualBridge.Trace(NativeDeathTraceReason.SubmitDropped);return false;}
        if(kind==HitMarkerKind.Kill)NativeDeathVisualBridge.Trace(NativeDeathTraceReason.SubmitAccepted);
        _fired++;
        return true;
    }

    // Queue step: only a marker with the SAME event identity is a candidate for an upgrade/merge. Without an
    // identity (or with a different one) the event becomes its own line, whatever the distance (review F3).
    // 1.2.38 timing rules:
    //   * Upgraded (kill after its hit) restarts the line as the kill animation and keeps the proved part;
    //   * Merged (a repeat, or a hit after its own kill) never restarts the animation - a repeated event must
    //     not replay the marker - but a merged hit may still fill in a part the kill could not prove.
    private HitMarkerAction Resolve(Vector3 world, HitMarkerKind kind, HitMarkerKind part, int identity, float now, out long receipt)
    {
        receipt=0;
        int match = -1;
        if (identity > 0)
        {
            for (int i = 0; i < _count; i++)
            {
                if (_markers[i].Identity != identity) continue;
                match = i;
                break;
            }
        }
        HitMarkerKind existing = match >= 0 ? _markers[match].Kind : HitMarkerKind.None;
        int existingIdentity = match >= 0 ? _markers[match].Identity : 0;
        HitMarkerAction action = HitMarkerPolicy.Resolve(existing, existingIdentity, kind, identity);
        switch (action)
        {
            case HitMarkerAction.Added:
                if (_count >= _markers.Length) EvictOldest();
                _markers[_count++] = new Marker { World = world, Kind = kind, Part = part, At = now, Identity = identity, Receipt = receipt = ++_nextReceipt };
                return action;
            case HitMarkerAction.Upgraded:
                if (match < 0) return HitMarkerAction.Dropped;
                _markers[match] = new Marker
                {
                    World = world,
                    Kind = kind,
                    // A kill keeps the part its hit proved; an unproved part stays None and paints the red inner only.
                    Part = part == HitMarkerKind.None ? _markers[match].Part : part,
                    At = now,
                    Identity = identity,
                    Receipt = receipt = ++_nextReceipt,
                };
                return action;
            case HitMarkerAction.Merged:
                if (match < 0) return HitMarkerAction.Dropped;
                receipt = _markers[match].Receipt;
                if (part != HitMarkerKind.None && _markers[match].Part == HitMarkerKind.None)
                {
                    Marker filled = _markers[match];
                    filled.Part = part;
                    _markers[match] = filled;   // part filled in, animation untouched: a repeat never restarts
                }
                return action;
            default:
                return HitMarkerAction.Dropped;
        }
    }

    private void EvictOldest()
    {
        int oldest = 0;
        for (int i = 1; i < _count; i++) if (_markers[i].At < _markers[oldest].At) oldest = i;
        for (int i = oldest; i < _count - 1; i++) _markers[i] = _markers[i + 1];
        _count--;
    }

    // The same projection the draw uses, applied at event time: a marker we could not have drawn must not
    // swallow the vanilla indicator. Everything, including the camera lookup, sits inside the guard, because
    // an interop exception here would otherwise escape into the game's own indicator method (review F2).
    private static bool TryProject(Vector3 world, out Vector3 screen)
    {
        screen = default;
        if (!HitMarkerPolicy.IsFinite(world.x) || !HitMarkerPolicy.IsFinite(world.y) || !HitMarkerPolicy.IsFinite(world.z)) return false;
        try
        {
            Camera camera = CameraManager.GetCurrentCamera();
            if (camera == null) return false;
            screen = camera.WorldToScreenPoint(world);
        }
        catch (Exception) { return false; }
        float y = Screen.height - screen.y;
        return HitMarkerPolicy.IsProjectable(screen.z, screen.x, y, Screen.width, Screen.height, 0f);
    }

    // ---- icons (custom-raster override only) ------------------------------------------------------
    private static int SlotFor(HitMarkerKind kind)
        => kind == HitMarkerKind.Weakspot ? 1 : kind == HitMarkerKind.Armor ? 2 : kind == HitMarkerKind.Kill ? 3 : 0;

    private Texture2D IconFor(HitMarkerKind kind)
        => kind == HitMarkerKind.Weakspot ? _weak
            : kind == HitMarkerKind.Armor ? _armor
            : kind == HitMarkerKind.Kill ? _kill
            : _normal;

    private bool IconReady(HitMarkerKind kind)
        => IconFor(kind) != null && (UseSprite(kind) || Texture2D.whiteTexture != null);

    private bool UseSprite(HitMarkerKind kind)
    {
        string hash = _icons.Pipeline.LoadedHash(HitMarkerPolicy.IconKey(kind));
        return hash != null && hash != ShippedHashes[SlotFor(kind)];
    }

    private void Update()
    {
        long timing=HudStageTiming.Begin();
        try { TickAssets(Time.unscaledTime); NativeDeathVisualBridge.Tick(); }
        finally { HudStageTiming.End(timing,"HitMarkerHud.Update (inclusive)"); }
    }

    private void TickAssets(float now)
    {
        try
        {
            if (_root == null)
            {
                _icons.Pipeline.TrackContentHash = true;
                _root = IconTextureCache.IconRoot();
                _normalPath = Path.Combine(_root, HitMarkerPolicy.IconFile(HitMarkerKind.Normal));
                _weakPath = Path.Combine(_root, HitMarkerPolicy.IconFile(HitMarkerKind.Weakspot));
                _armorPath = Path.Combine(_root, HitMarkerPolicy.IconFile(HitMarkerKind.Armor));
                _killPath = Path.Combine(_root, HitMarkerPolicy.IconFile(HitMarkerKind.Kill));
            }
            long timing=HudStageTiming.Begin();
            _icons.Tick(HitMarkerPolicy.IconKey(HitMarkerKind.Normal), _normalPath, now);
            _icons.Tick(HitMarkerPolicy.IconKey(HitMarkerKind.Weakspot), _weakPath, now);
            _icons.Tick(HitMarkerPolicy.IconKey(HitMarkerKind.Armor), _armorPath, now);
            _icons.Tick(HitMarkerPolicy.IconKey(HitMarkerKind.Kill), _killPath, now);
            _normal = _icons.Texture(HitMarkerPolicy.IconKey(HitMarkerKind.Normal));
            _weak = _icons.Texture(HitMarkerPolicy.IconKey(HitMarkerKind.Weakspot));
            _armor = _icons.Texture(HitMarkerPolicy.IconKey(HitMarkerKind.Armor));
            _kill = _icons.Texture(HitMarkerPolicy.IconKey(HitMarkerKind.Kill));
            HudStageTiming.End(timing,"HitMarkerHud.icon ticks (inclusive)");
            timing=HudStageTiming.Begin();
            _count=HudPerfPolicy.Compact(_markers,_count,now,MarkerExpired);
            HudStageTiming.End(timing,"HitMarkerHud.expire");
            if (_iconsLogged) return;
            _iconsLogged = true;
            Plugin.Instance?.Log.LogInfo("[HITMARKER] painter=geometry;custom-icons=auto"
                + ";slots normal=" + HotReloadPolicy.SafeFileName(_normalPath)
                + ",weakspot=" + HotReloadPolicy.SafeFileName(_weakPath)
                + ",armor=" + HotReloadPolicy.SafeFileName(_armorPath)
                + ",kill=" + HotReloadPolicy.SafeFileName(_killPath) + ";anchor=world-impact");
        }
        catch (Exception error)
        {
            if (_warnings++ < 5) Plugin.Instance?.Log.LogWarning("[HITMARKER] asset tick failed: " + error.GetType().Name);
        }
    }

    // ---- painting ---------------------------------------------------------------------------------
    private void OnGUI()
    {
        if (Event.current == null || Event.current.type != EventType.Repaint) return;
        if (!Enabled() || _count == 0) return;
        float now = Time.unscaledTime;
        // The display resolution still scales the marker, exactly like the sprite painter did.
        float resolution = Mathf.Clamp(Screen.height / 1080f, 0.75f, 1.6f);
        float size = HitMarkerPolicy.Size(Plugin.HitMarkerSize != null ? Plugin.HitMarkerSize.Value : HitMarkerPolicy.DefaultSize);
        float k = size / HitMarkerPolicy.DefaultSize * resolution;
        Color previousColor = GUI.color;
        Matrix4x4 previousMatrix = GUI.matrix;
        long timing=HudStageTiming.Begin();
        try
        {
            // Our own HUD, so a camera/interop failure only skips this frame instead of spamming the log.
            Camera camera = CameraManager.GetCurrentCamera();
            if (camera == null) return;
            bool hitRebound = HitMarkerMotion.IsRebound(Plugin.HitMarkerHitAnimation != null ? Plugin.HitMarkerHitAnimation.Value : null, false);
            bool killRebound = HitMarkerMotion.IsRebound(Plugin.HitMarkerKillAnimation != null ? Plugin.HitMarkerKillAnimation.Value : null, true);
            for (int i = 0; i < _count; i++)
            {
                Marker marker = _markers[i];
                // Every marker starts from the frame's original transform: the geometry painter leaves its own
                // matrix behind for the stroke it just drew, and the next marker must never inherit it.
                GUI.matrix = previousMatrix;
                float lifetime = HitMarkerPolicy.Lifetime(marker.Kind);
                float alpha = HitMarkerPolicy.Alpha(now - marker.At, lifetime);
                if (!HitMarkerPolicy.ShouldDraw(Plugin.MarkerChannel(marker.Kind), marker.Kind, alpha)) continue;
                Vector3 screen;
                try { screen = camera.WorldToScreenPoint(marker.World); }
                catch (Exception) { continue; }
                float y = Screen.height - screen.y;
                if (!HitMarkerPolicy.IsProjectable(screen.z, screen.x, y, Screen.width, Screen.height, 0f)) continue;
                bool rebound = marker.Kind == HitMarkerKind.Kill ? killRebound : hitRebound;
                if (UseSprite(marker.Kind)) DrawSprite(marker.Kind, screen.x, y, k, now - marker.At, rebound);
                else DrawGeometry(marker, screen.x, y, k, rebound, now);
            }
        }
        catch (Exception error) { Report("draw", error.GetType().Name); }
        finally
        {
            GUI.color = previousColor;
            GUI.matrix = previousMatrix;
            HudStageTiming.End(timing,"HitMarkerHud.OnGUI paint");
        }
    }

    // A custom PNG stays intact. Its envelope follows the selected motion and the original size setting.
    private void DrawSprite(HitMarkerKind kind, float x, float y, float k, float age, bool rebound)
    {
        Texture2D texture = IconFor(kind);
        if (texture == null) return;
        bool kill = kind == HitMarkerKind.Kill;
        int count = HitMarkerMotion.Build(HitMarkerKind.Normal, kill, rebound, age, _strokes);
        if (count == 0) return;
        float alpha = _strokes[0].Alpha;
        float ms = age * 1000f;
        float scale = rebound ? 1f - 0.14f * Mathf.Min(ms / (kill ? 40f : 34f), 1f)
            + 0.24f * Mathf.Clamp01((ms - (kill ? 40f : 34f)) / (kill ? 80f : 56f))
            : 1f + 0.18f * Mathf.Clamp01((ms - (kill ? 55f : 0f)) / (kill ? 120f : 60f));
        float side = HitMarkerPolicy.DefaultSize * HitMarkerPolicy.SizeScale(kind) * k * scale;
        var rect = new Rect(x - side * 0.5f, y - side * 0.5f, side, side);
        Color tint = TintFor(kind);
        GUI.color = new Color(tint.r, tint.g, tint.b, alpha * tint.a);
        GUI.DrawTexture(rect, texture, ScaleMode.ScaleToFit, true);
    }

    // Geometry: one Build per marker, then a quad per stroke with a 0.55 px dark underlay on each side.
    // The transform is rebuilt once per stroke around that stroke's own midpoint, which is the minimum
    // number of matrix assignments this painter needs (one per stroke, none per frame).
    private void DrawGeometry(Marker marker, float x, float y, float k, bool rebound, float now)
    {
        bool kill = marker.Kind == HitMarkerKind.Kill;
        HitMarkerKind part = kill ? marker.Part : marker.Kind;
        int n = HitMarkerMotion.Build(part, kill, rebound, now - marker.At, _strokes);
        if (n <= 0) return;
        Color outer = TintFor(part == HitMarkerKind.None ? HitMarkerKind.Kill : part);
        Color inner = TintFor(HitMarkerKind.Kill);
        float pad = UnderlayPixels / Mathf.Max(k, 0.01f);
        Texture2D white = Texture2D.whiteTexture;
        if (white == null) return;
        for (int i = 0; i < n; i++)
        {
            MarkerStroke s = _strokes[i];
            float dx = s.X2 - s.X1;
            float dy = s.Y2 - s.Y1;
            float length = Mathf.Sqrt(dx * dx + dy * dy);
            if (length <= 0.0001f || s.Width <= 0f || s.Alpha <= 0.001f) continue;
            float angle = Mathf.Atan2(dy, dx) * Mathf.Rad2Deg;
            float midX = x + (s.X1 + s.X2) * 0.5f * k;
            float midY = y + (s.Y1 + s.Y2) * 0.5f * k;
            GUI.matrix = Matrix4x4.TRS(new Vector3(midX, midY, 0f), Quaternion.Euler(0f, 0f, angle), new Vector3(k, k, 1f));
            Color tint = s.Inner ? inner : outer;
            float opacity = s.Alpha * tint.a;
            GUI.color = new Color(6f / 255f, 10f / 255f, 12f / 255f, 0.6f * opacity);
            GUI.DrawTexture(new Rect(-length * 0.5f, -s.Width * 0.5f - pad, length, s.Width + pad * 2f), white);
            GUI.color = new Color(tint.r, tint.g, tint.b, opacity);
            GUI.DrawTexture(new Rect(-length * 0.5f, -s.Width * 0.5f, length, s.Width), white);
        }
    }

    // Colour per state, through the same hex cache the damage numbers use. A custom value may carry its own
    // alpha, and that alpha is honoured here instead of being replaced by 1.
    private Color TintFor(HitMarkerKind kind)
    {
        if (kind == HitMarkerKind.Weakspot)
        {
            _weakColor.Resolve(Plugin.HitMarkerWeakspotColor != null ? Plugin.HitMarkerWeakspotColor.Value : null, 1f, 0.71f, 0.28f, 1f);
            return new Color(_weakColor.Red, _weakColor.Green, _weakColor.Blue, _weakColor.Alpha);
        }
        if (kind == HitMarkerKind.Armor)
        {
            _armorColor.Resolve(Plugin.HitMarkerArmorColor != null ? Plugin.HitMarkerArmorColor.Value : null, 0.443f, 0.847f, 0.957f, 1f);
            return new Color(_armorColor.Red, _armorColor.Green, _armorColor.Blue, _armorColor.Alpha);
        }
        if (kind == HitMarkerKind.Kill)
        {
            _killColor.Resolve(Plugin.HitMarkerKillColor != null ? Plugin.HitMarkerKillColor.Value : null, 1f, 0.333f, 0.306f, 1f);
            return new Color(_killColor.Red, _killColor.Green, _killColor.Blue, _killColor.Alpha);
        }
        _normalColor.Resolve(Plugin.HitMarkerNormalColor != null ? Plugin.HitMarkerNormalColor.Value : null, 0.961f, 0.976f, 0.980f, 1f);
        return new Color(_normalColor.Red, _normalColor.Green, _normalColor.Blue, _normalColor.Alpha);
    }

    // ---- patches ---------------------------------------------------------------------------------
    // Patched manually (not through an attribute) so a game build without CrosshairGuiLayer degrades to
    // "vanilla indicator stays visible" instead of taking the whole plugin down with a HarmonyException.
    // The world-position methods are the game's own hit/kill indicator entry points; the old unconditional
    // CrosshairHitIndicator.PlayHit suppression is gone, so an event we cannot replace still reaches it.
    internal static void ApplyPatches(Harmony harmony, ManualLogSource log)
    {
        try
        {
            _runtimeActive=true;
            Type layer = AccessTools.TypeByName("CrosshairGuiLayer");
            if (layer == null)
            {
                log?.LogWarning("[HITMARKER] CrosshairGuiLayer not found; the vanilla indicators stay visible");
                return;
            }
            int patched = 0;
            MethodInfo hit = AccessTools.Method(layer, "ShowHitIndicator", new[] { typeof(Vector3), typeof(bool), typeof(bool), typeof(bool) });
            MethodInfo death = AccessTools.Method(layer, "ShowDeathIndicator", new[] { typeof(Vector3) });
            MethodInfo hitPrefix = typeof(HitMarkerHud).GetMethod(nameof(ShowHitIndicatorPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo deathPrefix = typeof(HitMarkerHud).GetMethod(nameof(ShowDeathIndicatorPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            if (hit != null && hitPrefix != null)
            {
                harmony.Patch(hit, prefix: new HarmonyMethod(hitPrefix));
                patched++;
            }
            else log?.LogWarning("[HITMARKER] CrosshairGuiLayer.ShowHitIndicator missing; hit lines keep the vanilla indicator");
            if (death != null && deathPrefix != null)
            {
                harmony.Patch(death, prefix: new HarmonyMethod(deathPrefix), finalizer: new HarmonyMethod(typeof(NativeDeathVisualBridge), nameof(NativeDeathVisualBridge.WrapperFinalizer)));
                patched++;
            }
            else log?.LogWarning("[HITMARKER] CrosshairGuiLayer.ShowDeathIndicator missing; the vanilla kill line stays");
            NativeDeathVisualBridge.Install(harmony,log);
            log?.LogInfo(patched == 2
                ? "[HITMARKER] vanilla hit/kill indicators replaced on 2 world-position entry points (anchor=impact)"
                : "[HITMARKER] only " + patched + " of 2 world-position entry points could be replaced; the rest stays vanilla");
        }
        catch (Exception error)
        {
            log?.LogWarning("[HITMARKER] vanilla indicator replacement unavailable (" + error.GetType().Name + "); the stock indicators stay visible");
        }
    }

    // Harmony binds prefix parameters by NAME: these must stay identical to the interop parameter names.
    // The impact scope published by the KillTracker prefix (frame + position + limb kind) is what tells an
    // armour hit apart; noDamage events are replaced ONLY by such a confirmed local armour impact, while
    // friendly fire, an unconfirmed noDamage event, a lost/expired scope or an undrawable marker keep the
    // vanilla indicator.
    //
    // Both prefixes are total (review F2): ANY failure inside our replacement - an interop exception, a
    // broken scope stack, a camera error - returns true, which is Harmony's "run the original method". The
    // event is therefore never swallowed by us; the stock indicator simply stays for that one event.
    private static bool ShowHitIndicatorPrefix(Vector3 worldPos, bool isWeakspot, bool isFriendly, bool noDamage)
    {
        try
        {
            var hud = Instance;
            if (hud == null || isFriendly || !Enabled()) return true;
            // The part verdict is answered once per scope; the same scope still identifies the event, so the
            // paired death indicator of this very damage call resolves the same id (review F3).
            bool matched = hud._impacts.TryClaim(Time.frameCount, worldPos.x, worldPos.y, worldPos.z, noDamage,
                out HitKind scopeKind, out _);
            int identity = hud._impacts.TryIdentify(Time.frameCount, worldPos.x, worldPos.y, worldPos.z, out int impactId)
                ? impactId : 0;
            if (!HitMarkerPolicy.TryDecide(Enabled(), isFriendly, noDamage, matched, scopeKind, isWeakspot, out HitMarkerKind kind)) return true;
            if (matched)
            {
                hud._impacts.RememberPart(identity, kind);
                // A hit may arrive after its death, even when only the kill channel is enabled.
                for (int i = 0; i < hud._count; i++)
                    if (hud._markers[i].Identity == identity && hud._markers[i].Kind == HitMarkerKind.Kill)
                        hud._markers[i].Part = kind;
            }
            return !TryShow(worldPos, kind, identity);
        }
        catch (Exception error)
        {
            Report("hit-indicator", error.GetType().Name);
            return true;
        }
    }

    private static bool ShowDeathIndicatorPrefix(Vector3 worldPos)
    {
        NativeDeathVisualBridge.WrapperEnter();
        long receipt=0;int identity=0;bool replaced=false;
        try { if (Enabled()) replaced=TryShowKill(worldPos,out receipt,out identity); return !replaced; }
        catch (Exception error) { Report("kill-indicator", error.GetType().Name); return true; }
        finally { NativeDeathVisualBridge.WrapperDecision(worldPos,replaced,receipt,identity); }
    }

    internal static void ShutdownNativeDeath()
    {
        _runtimeActive=false;
        NativeDeathVisualBridge.Shutdown();
    }

    // Bounded diagnostics: a repeated failure must not turn into a log flood either.
    private static void Report(string stage, string detail)
    {
        var hud = Instance;
        if (hud == null || hud._warnings++ >= 5) return;
        Plugin.Instance?.Log.LogWarning("[HITMARKER] " + stage + " failed (detail: " + detail + ")" +
            (stage == "draw" ? "; frame skipped" : "; that event keeps the vanilla indicator"));
    }
}


