using System;
using System.IO;
using System.Linq.Expressions;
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
    private static readonly HitMarkerFallbackBudget FallbackBudget = new();
    private static readonly SentryMarkerBudget SentryBudget = new();
    private static readonly string[] FallbackReasonNames =
    {
        "disabled", "friendly", "no-armor-scope", "channel", "icon", "projection", "queue", "exception", "hud"
    };
    private static readonly string[] SentryReasonNames =
    {
        "none", "accepted", "no-armor-proof", "offscreen", "disabled", "friendly", "channel", "icon", "projection", "queue", "exception", "hud-missing"
    };
    [ThreadStatic] private static HitMarkerFallbackReason _lastReject;
    [ThreadStatic] private static HitMarkerVerdict _lastVerdict;
    [ThreadStatic] private static SentryMarkerReason _lastSentryReason;
    [ThreadStatic] private static bool _eventSentryLocal;
    [ThreadStatic] private static LimbIndicatorScopeStack _limbScopes;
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

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static bool Enabled()
        => _runtimeActive && Plugin.MasterEnabled && (Plugin.HitMarkerEnabled == null || Plugin.HitMarkerEnabled.Value);

    internal static int Fired => Instance != null ? Instance._fired : 0;
    internal static int ActiveMarkers => Instance != null ? Instance._count : 0;

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static void Reset(string reason)
    {
        FallbackBudget.Reset();
        SentryBudget.Reset();
        SentryFireSourcePatch.Reset();
        _limbScopes?.Reset();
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
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static int BeginImpact(Vector3 world, HitKind kind, bool local, long limb = 0)
    {
        var hud = Instance;
        if (hud == null || !local || !Plugin.MasterEnabled) return 0;
        return hud._impacts.Push(world.x, world.y, world.z, kind, Time.frameCount, limb);
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static void EndImpact(int id)
    {
        var hud = Instance;
        if (hud != null) hud._impacts.Pop(id);
    }

    // ---- same-call limb indicator evidence (1.2.59) ------------------------------------------------
    // Published by the Dam_EnemyDamageLimb.ShowHitIndicator prefix and popped by its finalizer. It keeps the
    // exact hitArmor/willDie/position and the verified client sentry evidence for the GUI call inside it.
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static int BeginLimbIndicator(bool valid, bool hitWeakspot, bool willDie, Vector3 position, bool hitArmor, long limb)
    {
        try
        {
            SentryFireSource directSource = SentryFireSourcePatch.Current(out bool directLocal);
            bool sentryLocal = directLocal;
            SentryFireSource sentrySource = directLocal ? directSource : SentryFireSource.None;
            if (!sentryLocal)
            {
                bool pluginFlag = KifSentryFlag.Read(out bool verified);
                if (verified && pluginFlag)
                {
                    DamageRoot activeRoot = KillTracker.ActiveRoot;
                    bool localDamageScope = activeRoot != null && activeRoot.LocalSource;
                    GearOrigin origin = CardAttribution.Active.Origin;
                    bool otherLocalWeapon = origin != GearOrigin.Unknown && origin != GearOrigin.Sentry;
                    if (SentryMarkerPolicy.ClientFlagEvidence(IsClient(), pluginFlag, localDamageScope, otherLocalWeapon))
                    {
                        sentryLocal = true;
                        sentrySource = SentryFireSource.ClientDispatch;
                    }
                }
            }
            var stack = _limbScopes ??= new LimbIndicatorScopeStack();
            return stack.Push(valid, hitWeakspot, willDie, position.x, position.y, position.z, hitArmor, sentryLocal, sentrySource);
        }
        catch { return 0; }
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static void EndLimbIndicator(int token)
    {
        try { if (token != 0) _limbScopes?.Pop(token); } catch { }
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private bool MatchLimb(bool wantDeath, Vector3 world, out LimbProof proof)
    {
        proof = default;
        var stack = _limbScopes;
        return stack != null && stack.Match(wantDeath, world.x, world.y, world.z, out proof);
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private static bool IsClient()
    {
        try { return !SNetwork.SNet.IsMaster; } catch { return false; }
    }

    // ---- event entry points (called by the Harmony prefixes) -------------------------------------
    // Returns true only when this exact event was replaced, i.e. when the vanilla indicator may be skipped.
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static bool TryShow(Vector3 world, HitMarkerKind kind, int identity)
        => Instance != null && Enabled() && Instance.Submit(world, kind, kind, identity);

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static bool TryShowKill(Vector3 world) => TryShowKill(world, out _, out _);

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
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

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static int NativeImpactIdentity(Vector3 world)
    {
        var hud=Instance;
        return hud!=null&&hud._impacts.TryIdentify(Time.frameCount,world.x,world.y,world.z,out int identity)?identity:0;
    }
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static void ConfirmArmor(Vector3 world, long limb)
    {
        var hud = Instance;
        if (hud == null) return;
        try { hud._impacts.ConfirmArmor(Time.frameCount, world.x, world.y, world.z, limb); } catch { }
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static bool NativeDeathDrawable(long receipt)
    {
        var hud=Instance;
        if(hud==null||!Enabled()||!Plugin.MarkerChannel(HitMarkerKind.Kill)||receipt<=0||!hud.IconReady(HitMarkerKind.Kill))return false;
        float now=Time.unscaledTime;
        for(int i=0;i<hud._count;i++)
        {
            var marker=hud._markers[i];
            if(marker.Receipt==receipt&&marker.Kind==HitMarkerKind.Kill&&now>=marker.At&&now-marker.At<HitMarkerPolicy.Lifetime(marker.Kind))
                return TryProject(marker.World,out _,out _);
        }
        return false;
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private bool Submit(Vector3 world, HitMarkerKind kind, HitMarkerKind part, int identity)
        => Submit(world,kind,part,identity,out _);

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private bool Submit(Vector3 world, HitMarkerKind kind, HitMarkerKind part, int identity,out long receipt)
    {
        receipt=0;
        _lastVerdict=HitMarkerVerdict.KeepVanilla;
        _lastSentryReason=SentryMarkerReason.None;
        bool sentryLocal=_eventSentryLocal;
        if (!HitMarkerPolicy.AcceptsSubmission(Plugin.MarkerChannel(kind), kind)){_lastReject=HitMarkerFallbackReason.Channel;_lastSentryReason=SentryMarkerReason.Channel;if(kind==HitMarkerKind.Kill)NativeDeathVisualBridge.Trace(NativeDeathTraceReason.SubmitChannel);return false;}
        if (!IconReady(kind)){_lastReject=HitMarkerFallbackReason.Icon;_lastSentryReason=SentryMarkerReason.Icon;if(kind==HitMarkerKind.Kill)NativeDeathVisualBridge.Trace(NativeDeathTraceReason.SubmitIcon);return false;}
        ProjectionVerdict projection;
        if (!TryProject(world, out _, out projection))
        {
            if (sentryLocal)
            {
                HitMarkerVerdict blocked=SentryMarkerPolicy.Projection(true,projection,out SentryMarkerReason preason);
                _lastSentryReason=preason;
                if(blocked==HitMarkerVerdict.BlockNoDraw){_lastVerdict=HitMarkerVerdict.BlockNoDraw;return false;}
            }
            _lastReject=HitMarkerFallbackReason.Projection;_lastSentryReason=SentryMarkerReason.Projection;if(kind==HitMarkerKind.Kill)NativeDeathVisualBridge.Trace(NativeDeathTraceReason.SubmitProjection);return false;
        }
        HitMarkerAction action = Resolve(world, kind, part, identity, Time.unscaledTime, out receipt);
        if (action == HitMarkerAction.Dropped){_lastReject=HitMarkerFallbackReason.Queue;_lastSentryReason=SentryMarkerReason.Queue;if(kind==HitMarkerKind.Kill)NativeDeathVisualBridge.Trace(NativeDeathTraceReason.SubmitDropped);return false;}
        _lastReject=HitMarkerFallbackReason.Disabled;
        _lastSentryReason=SentryMarkerReason.Accepted;
        _lastVerdict=HitMarkerVerdict.Draw;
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
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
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

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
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
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private static bool TryProject(Vector3 world, out Vector3 screen, out ProjectionVerdict verdict)
    {
        screen = default;
        verdict = ProjectionVerdict.Invalid;
        if (!HitMarkerPolicy.IsFinite(world.x) || !HitMarkerPolicy.IsFinite(world.y) || !HitMarkerPolicy.IsFinite(world.z)) return false;
        try
        {
            Camera camera = CameraManager.GetCurrentCamera();
            if (camera == null) return false;
            screen = camera.WorldToScreenPoint(world);
        }
        catch (Exception) { return false; }
        float y = Screen.height - screen.y;
        bool onScreen = HitMarkerPolicy.IsProjectable(screen.z, screen.x, y, Screen.width, Screen.height, 0f);
        verdict = onScreen ? ProjectionVerdict.OnScreen : HitMarkerPolicy.ClassifyProjection(screen.z, screen.x, y, Screen.width, Screen.height, 0f);
        return onScreen;
    }

    // Projection verdict for a sentry decision: camera lookup stays inside TryProject's guard, and an explicit
    // finite off-screen/behind result is kept distinct from an invalid camera/non-finite failure.
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private static ProjectionVerdict Classify(Vector3 world)
    {
        TryProject(world, out _, out ProjectionVerdict verdict);
        return verdict;
    }

    // ---- icons (custom-raster override only) ------------------------------------------------------
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private static int SlotFor(HitMarkerKind kind)
        => kind == HitMarkerKind.Weakspot ? 1 : kind == HitMarkerKind.Armor ? 2 : kind == HitMarkerKind.Kill ? 3 : 0;

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private Texture2D IconFor(HitMarkerKind kind)
        => kind == HitMarkerKind.Weakspot ? _weak
            : kind == HitMarkerKind.Armor ? _armor
            : kind == HitMarkerKind.Kill ? _kill
            : _normal;

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private bool IconReady(HitMarkerKind kind)
        => IconFor(kind) != null && (UseSprite(kind) || Texture2D.whiteTexture != null);

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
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

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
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
        // Read both screen dimensions once per Repaint; the per-marker loop used to hit the engine three
        // more times per marker (y flip + two IsProjectable arguments).
        int screenW = Screen.width, screenH = Screen.height;
        // The display resolution still scales the marker, exactly like the sprite painter did.
        float resolution = Mathf.Clamp(screenH / 1080f, 0.75f, 1.6f);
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
                float y = screenH - screen.y;
                if (!HitMarkerPolicy.IsProjectable(screen.z, screen.x, y, screenW, screenH, 0f)) continue;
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
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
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
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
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
            // Equivalent to TRS(mid, Euler(0, 0, atan2(dy, dx) * Rad2Deg), (k, k, 1)): the unit axis
            // (dx, dy) / length is already (cos, sin), so the angle and quaternion round trips are skipped.
            float inv = 1f / length;
            float cos = dx * inv * k;
            float sin = dy * inv * k;
            float midX = x + (s.X1 + s.X2) * 0.5f * k;
            float midY = y + (s.Y1 + s.Y2) * 0.5f * k;
            Matrix4x4 m = default;
            m.m00 = cos; m.m01 = -sin; m.m03 = midX;
            m.m10 = sin; m.m11 = cos; m.m13 = midY;
            m.m22 = 1f; m.m33 = 1f;
            GUI.matrix = m;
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
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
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
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static void ApplyPatches(Harmony harmony, ManualLogSource log)
    {
        // Off until every entry point installed: a half-attached set would mask vanilla feedback it cannot draw.
        _runtimeActive = false;
        MethodInfo hit = null, death = null;
        try
        {
            Type layer = AccessTools.TypeByName("CrosshairGuiLayer");
            if (layer == null)
            {
                log?.LogWarning("[HITMARKER] CrosshairGuiLayer not found; the vanilla indicators stay visible");
                return;
            }
            int patched = 0;
            hit = AccessTools.Method(layer, "ShowHitIndicator", new[] { typeof(Vector3), typeof(bool), typeof(bool), typeof(bool) });
            death = AccessTools.Method(layer, "ShowDeathIndicator", new[] { typeof(Vector3) });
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
            if (patched == 0)
            {
                log?.LogWarning("[HITMARKER] no world-position entry point found; the vanilla indicators stay visible");
                return;
            }
            NativeDeathVisualBridge.Install(harmony,log);
            HitArmorProofPatch.Install(harmony,log);
            KifSentryFlag.Install(log);
            SentryFireSourcePatch.Install(harmony,log);
            _runtimeActive = true;
            log?.LogInfo(patched == 2
                ? "[HITMARKER] vanilla hit/kill indicators replaced on 2 world-position entry points (anchor=impact)"
                : "[HITMARKER] only " + patched + " of 2 world-position entry points could be replaced; the rest stays vanilla");
        }
        catch (Exception error)
        {
            _runtimeActive = false;
            try
            {
                if (hit != null) harmony.Unpatch(hit, HarmonyPatchType.All, harmony.Id);
                if (death != null) harmony.Unpatch(death, HarmonyPatchType.All, harmony.Id);
            }
            catch { }
            NativeDeathVisualBridge.Shutdown();
            KifSentryFlag.Shutdown();
            SentryFireSourcePatch.Shutdown();
            log?.LogWarning("[HITMARKER] vanilla indicator replacement unavailable (" + error.GetType().Name + "); the stock indicators stay visible");
        }
    }

    // Harmony binds prefix parameters by NAME: these must stay identical to the interop parameter names.
    // The impact scope published by the KillTracker prefix (frame + position + limb kind), or the exact
    // same-call limb hitArmor proof, is what tells an armour hit apart; noDamage events are replaced ONLY by
    // such a confirmed local armour proof, while friendly fire, an unconfirmed noDamage event, a lost/expired
    // scope or an undrawable marker keep the vanilla indicator. A proven local sentry additionally blocks
    // vanilla on a finite off-screen/behind projection and on an unproved direct noDamage event.
    //
    // Both prefixes are total (review F2): ANY failure inside our replacement - an interop exception, a
    // broken scope stack, a camera error - returns true, which is Harmony's "run the original method".
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private static bool ShowHitIndicatorPrefix(Vector3 worldPos, bool isWeakspot, bool isFriendly, bool noDamage)
    {
        bool sentryLocal=false;SentryFireSource source=SentryFireSource.None;
        try
        {
            source=SentryFireSourcePatch.Current(out sentryLocal);
            var hud = Instance;
            if (hud == null) { if (sentryLocal) LogSentry(source,false,false,false,SentryMarkerReason.Hud); else Fallback(HitMarkerFallbackReason.Hud,false,source); return true; }
            if (!Enabled()) { if (sentryLocal) LogSentry(source,false,false,false,SentryMarkerReason.Disabled); else Fallback(HitMarkerFallbackReason.Disabled,false,source); return true; }
            if (isFriendly) { if (sentryLocal) LogSentry(source,false,false,false,SentryMarkerReason.Friendly); else Fallback(HitMarkerFallbackReason.Friendly,false,source); return true; }
            // The part verdict is answered once per scope; the same scope id is the event identity, so the
            // paired death indicator resolves the same id. A noDamage event that could not claim its own
            // scope never borrows an identity from a different (inner/outer) scope.
            bool matched = hud._impacts.TryClaim(Time.frameCount, worldPos.x, worldPos.y, worldPos.z, noDamage,
                out HitKind scopeKind, out int claimedId);
            int identity = matched ? claimedId
                : (!noDamage && hud._impacts.TryIdentify(Time.frameCount, worldPos.x, worldPos.y, worldPos.z, out int impactId)
                    ? impactId : 0);
            bool limbMatched = hud.MatchLimb(false, worldPos, out LimbProof limbProof);
            // Exact same-call limb evidence is authoritative when present: a nested non-sentry limb call must
            // never inherit an enclosing local sentry context. Without limb evidence only the direct sentry
            // fire scope can prove a local sentry.
            SentryMarkerPolicy.EffectiveSource(sentryLocal, source, limbMatched, limbProof, out sentryLocal, out source);
            // 1.2.59: the no-DamageScope limb hitArmor fallback is enabled ONLY for a proven local sentry
            // (including client-dispatch). Ordinary/unknown weapons keep the original KillTracker scope +
            // ConfirmArmor path and its existing fallback/vanilla behavior.
            bool limbArmorProof = SentryMarkerPolicy.SentryLimbArmorProof(sentryLocal, limbMatched, noDamage, limbProof.HitArmor);
            bool scopeMatched = matched || limbArmorProof;
            HitKind decideKind = (matched && scopeKind == HitKind.Armor) || limbArmorProof ? HitKind.Armor : scopeKind;
            bool decided = HitMarkerPolicy.TryDecide(Enabled(), isFriendly, noDamage, scopeMatched, decideKind, isWeakspot, out HitMarkerKind kind);
            _eventSentryLocal = sentryLocal;
            if (sentryLocal)
            {
                ProjectionVerdict projection = Classify(worldPos);
                bool armorProved = (matched && scopeKind == HitKind.Armor) || limbArmorProof;
                bool channelOn = Plugin.MarkerChannel(HitMarkerKind.Normal);
                bool hudReady = decided ? hud.IconReady(kind) : hud.IconReady(HitMarkerKind.Normal);
                HitMarkerVerdict gate = SentryMarkerPolicy.Hit(Enabled(), isFriendly, noDamage, armorProved, channelOn, hudReady, projection, out SentryMarkerReason reason);
                if (gate != HitMarkerVerdict.Draw)
                {
                    LogSentry(source, false, gate == HitMarkerVerdict.BlockNoDraw, false, reason);
                    return gate == HitMarkerVerdict.KeepVanilla;
                }
            }
            if (!decided)
            {
                if (sentryLocal) LogSentry(source, false, false, false, SentryMarkerReason.NoArmorProof);
                else Fallback(noDamage ? HitMarkerFallbackReason.NoArmorScope : HitMarkerFallbackReason.Disabled, false, source);
                return true;
            }
            if (matched)
            {
                hud._impacts.RememberPart(identity, kind);
                // A hit may arrive after its death, even when only the kill channel is enabled.
                for (int i = 0; i < hud._count; i++)
                    if (hud._markers[i].Identity == identity && hud._markers[i].Kind == HitMarkerKind.Kill)
                        hud._markers[i].Part = kind;
            }
            bool replaced = TryShow(worldPos, kind, identity);
            if (sentryLocal)
            {
                if (replaced) { LogSentry(source, false, true, true, SentryMarkerReason.Accepted); return false; }
                bool blockedNoDraw = _lastVerdict == HitMarkerVerdict.BlockNoDraw;
                LogSentry(source, false, blockedNoDraw, false, _lastSentryReason);
                return !blockedNoDraw;
            }
            if (!replaced) Fallback(_lastReject, false, source);
            return !replaced;
        }
        catch (Exception error)
        {
            if (sentryLocal) LogSentry(source,false,false,false,SentryMarkerReason.Exception);
            else Fallback(HitMarkerFallbackReason.Exception,false,source);
            Report("hit-indicator", error.GetType().Name);
            return true;
        }
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private static bool ShowDeathIndicatorPrefix(Vector3 worldPos)
    {
        NativeDeathVisualBridge.WrapperEnter();
        long receipt=0;int identity=0;bool replaced=false;bool sentryLocal=false;bool blockedNoDraw=false;SentryFireSource source=SentryFireSource.None;
        try
        {
            source=SentryFireSourcePatch.Current(out sentryLocal);
            var hud=Instance;
            if (hud == null) { if (sentryLocal) LogSentry(source,true,false,false,SentryMarkerReason.Hud); else Fallback(HitMarkerFallbackReason.Hud,true,source); return true; }
            if (!Enabled()) { if (sentryLocal) LogSentry(source,true,false,false,SentryMarkerReason.Disabled); else Fallback(HitMarkerFallbackReason.Disabled,true,source); return true; }
            bool limbDeath=hud.MatchLimb(true,worldPos,out LimbProof limbProof);
            SentryMarkerPolicy.EffectiveSource(sentryLocal,source,limbDeath,limbProof,out sentryLocal,out source);
            _eventSentryLocal=sentryLocal;
            replaced=TryShowKill(worldPos,out receipt,out identity);
            if (sentryLocal)
            {
                if (replaced) { LogSentry(source,true,true,true,SentryMarkerReason.Accepted); return false; }
                blockedNoDraw = _lastVerdict == HitMarkerVerdict.BlockNoDraw;
                LogSentry(source,true,blockedNoDraw,false,_lastSentryReason);
                return !blockedNoDraw;
            }
            if (!replaced) Fallback(_lastReject,true,source);
            return !replaced;
        }
        catch (Exception error)
        {
            if (sentryLocal) LogSentry(source,true,false,false,SentryMarkerReason.Exception);
            else Fallback(HitMarkerFallbackReason.Exception,true,source);
            Report("kill-indicator", error.GetType().Name);
            return true;
        }
        finally
        {
            NativeDeathWrapperOutcome outcome = replaced ? NativeDeathWrapperOutcome.Accepted
                : (blockedNoDraw ? NativeDeathWrapperOutcome.Blocked : NativeDeathWrapperOutcome.Retained);
            NativeDeathVisualBridge.WrapperDecision(worldPos,outcome,receipt,identity);
        }
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    internal static void ShutdownNativeDeath()
    {
        _runtimeActive=false;
        KifSentryFlag.Shutdown();
        SentryFireSourcePatch.Shutdown();
        NativeDeathVisualBridge.Shutdown();
    }

    // Identity-free and low frequency: frame, source, kind, blocked flag and reason only.
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private static void Fallback(HitMarkerFallbackReason reason, bool kill, SentryFireSource source)
    {
        try
        {
            if (!FallbackBudget.TryTake(reason)) return;
            int i = (int)reason;
            string name = i >= 0 && i < FallbackReasonNames.Length ? FallbackReasonNames[i] : "unknown";
            Plugin.Instance?.Log.LogInfo("[HITMARKER] fallback;reason=" + name + ";kind=" + (kill ? "kill" : "hit")
                + ";frame=" + Time.frameCount + ";source=" + SentryMarkerPolicy.SourceName(source, false) + ";blocked=false");
        }
        catch { }
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private static void LogSentry(SentryFireSource source, bool kill, bool blocked, bool drawn, SentryMarkerReason reason)
    {
        try
        {
            if (!SentryBudget.TryTake(reason)) return;
            int i = (int)reason;
            string name = i >= 0 && i < SentryReasonNames.Length ? SentryReasonNames[i] : "unknown";
            Plugin.Instance?.Log.LogInfo("[HITMARKER] sentry;frame=" + Time.frameCount + ";source=" + SentryMarkerPolicy.SourceName(source, true)
                + ";kind=" + (kill ? "kill" : "hit") + ";blocked=" + (blocked ? "true" : "false")
                + ";drawn=" + (drawn ? "true" : "false") + ";reason=" + name);
        }
        catch { }
    }

    // Bounded diagnostics: a repeated failure must not turn into a log flood either.
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    private static void Report(string stage, string detail)
    {
        var hud = Instance;
        if (hud == null || hud._warnings++ >= 5) return;
        Plugin.Instance?.Log.LogWarning("[HITMARKER] " + stage + " failed (detail: " + detail + ")" +
            (stage == "draw" ? "; frame skipped" : "; that event keeps the vanilla indicator"));
    }
}

// 1.2.59: call-scoped sentry fire source. Both proven native sentry fire entry points push a short-lived
// scope on the firing thread and pop it in a Harmony finalizer, so any GUI indicator triggered synchronously
// by that call can be attributed to this exact call (never to timing, distance, or a previous shot).
internal static class SentryFireSourcePatch
{
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    [ThreadStatic] private static SentryFireScopeStack _scopes;
    private static SentryFireScopeStack Scopes => _scopes ??= new SentryFireScopeStack();
    private static Harmony _harmony;

    internal static SentryFireSource Current(out bool local)
    {
        var scopes = _scopes;
        if (scopes == null || scopes.Depth == 0) { local = false; return SentryFireSource.None; }
        local = scopes.CurrentLocal;
        return scopes.CurrentSource;
    }

    internal static void Reset() { _scopes?.Reset(); }

    internal static void Shutdown()
    {
        try
        {
            if (_harmony != null)
            {
                MethodInfo fire = FireTarget();
                MethodInfo shotgun = ShotgunTarget();
                if (fire != null) _harmony.Unpatch(fire, HarmonyPatchType.All, _harmony.Id);
                if (shotgun != null) _harmony.Unpatch(shotgun, HarmonyPatchType.All, _harmony.Id);
            }
        }
        catch { }
        _harmony = null;
    }

    private static MethodInfo FireTarget()
        => AccessTools.Method(typeof(SentryGunInstance_Firing_Bullets), "FireBullet", new[] { typeof(bool), typeof(bool) });
    private static MethodInfo ShotgunTarget()
        => AccessTools.Method(typeof(SentryGunInstance_Firing_Bullets), "UpdateFireShotgunSemi", new[] { typeof(bool), typeof(bool) });

    internal static void Install(Harmony harmony, ManualLogSource log)
    {
        try
        {
            _harmony = harmony;
            MethodInfo fire = FireTarget();
            MethodInfo shotgun = ShotgunTarget();
            MethodInfo firePrefix = typeof(SentryFireSourcePatch).GetMethod(nameof(FirePrefix), AnyStatic);
            MethodInfo fireFinalizer = typeof(SentryFireSourcePatch).GetMethod(nameof(FireFinalizer), AnyStatic);
            MethodInfo shotgunPrefix = typeof(SentryFireSourcePatch).GetMethod(nameof(ShotgunPrefix), AnyStatic);
            MethodInfo shotgunFinalizer = typeof(SentryFireSourcePatch).GetMethod(nameof(ShotgunFinalizer), AnyStatic);
            int attached = 0;
            if (fire != null && firePrefix != null && fireFinalizer != null
                && harmony.Patch(fire, prefix: new HarmonyMethod(firePrefix), finalizer: new HarmonyMethod(fireFinalizer)) != null) attached++;
            else log?.LogWarning("[HITMARKER] sentry fire source unavailable: FireBullet");
            if (shotgun != null && shotgunPrefix != null && shotgunFinalizer != null
                && harmony.Patch(shotgun, prefix: new HarmonyMethod(shotgunPrefix), finalizer: new HarmonyMethod(shotgunFinalizer)) != null) attached++;
            else log?.LogWarning("[HITMARKER] sentry fire source unavailable: UpdateFireShotgunSemi");
            log?.LogInfo("[HITMARKER] sentry fire source attached on " + attached + " of 2 entry points (owner-local read only)");
        }
        catch (Exception error) { log?.LogWarning("[HITMARKER] sentry fire source refused: " + error.GetType().Name); }
    }

    private static int Enter(SentryGunInstance_Firing_Bullets gun, SentryFireSource source)
    {
        try
        {
            bool locallyOwned = false, netKnown = false, netLocal = false;
            try
            {
                var core = gun != null ? gun.m_core : null;
                var owner = core != null ? core.Owner : null;
                if (owner != null)
                {
                    locallyOwned = owner.IsLocallyOwned;
                    var net = owner.Owner;
                    if (net != null) { netKnown = true; netLocal = net.IsLocal; }
                }
            }
            catch { locallyOwned = false; netKnown = false; netLocal = false; }
            return Scopes.Push(SentryMarkerPolicy.LocalSentry(locallyOwned, netKnown, netLocal), source);
        }
        catch { return 0; }
    }

    private static void Exit(int token)
    {
        try { if (token != 0) Scopes.Pop(token); } catch { }
    }

    private static void FirePrefix(SentryGunInstance_Firing_Bullets __instance, out int __state)
    { __state = 0; try { __state = Enter(__instance, SentryFireSource.FireBullet); } catch { } }
    private static Exception FireFinalizer(int __state, Exception __exception)
    { Exit(__state); return __exception; }

    private static void ShotgunPrefix(SentryGunInstance_Firing_Bullets __instance, out int __state)
    { __state = 0; try { __state = Enter(__instance, SentryFireSource.ShotgunSemi); } catch { } }
    private static Exception ShotgunFinalizer(int __state, Exception __exception)
    { Exit(__state); return __exception; }
}

// 1.2.59: optional KillIndicatorFix (randomuserhi 0.1.4) client sentry packet path. Its verified static flag
// is set only around its direct Dam_EnemyDamageLimb.ShowHitIndicator call on the receiving client. Resolve
// the type/field read-only by reflection, cache the getter, never write the field, never patch receive logic.
internal static class KifSentryFlag
{
    private const string AssemblyName = "KillIndicatorFix";
    private const string KillTypeName = "KillIndicatorFix.Patches.Kill";
    private const string NetworkTypeName = "KillIndicatorFix.Patches.Network";
    private static readonly BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static FieldInfo _field;
    private static Func<bool> _read;
    private static bool _verified;
    private static bool _resolved;
    private static bool _subscribed;
    private static readonly object Gate = new();
    private static ManualLogSource _log;

    internal static void Install(ManualLogSource log)
    {
        _log = log;
        // Subscribe BEFORE the first scan: if KillIndicatorFix loads between the scan and the subscription the
        // AssemblyLoad event still resolves it; if it loaded before Install the scan sees it immediately.
        if (!_subscribed)
        {
            try { AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad; _subscribed = true; } catch { }
        }
        TryResolve();
    }

    internal static void Shutdown()
    {
        if (_subscribed) { try { AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad; } catch { } }
        _subscribed = false;
    }

    private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
    {
        try
        {
            if (!_resolved && args?.LoadedAssembly != null
                && string.Equals(args.LoadedAssembly.GetName().Name, AssemblyName, StringComparison.Ordinal))
                TryResolve();
        }
        catch { }
    }

    // Hot path: read only the cached getter/FieldInfo. Resolution happens only at Install and when the optional
    // target assembly loads, never by enumerating AppDomain assemblies per hit.
    internal static bool Read(out bool verified)
    {
        verified = _verified;
        if (!_verified) return false;
        try { return _read != null ? _read() : _field != null && (bool)_field.GetValue(null); }
        catch { return false; }
    }

    private static void TryResolve()
    {
        lock (Gate)
        {
            try
            {
                if (_resolved) return;
                Assembly asm = null;
                foreach (Assembly candidate in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        if (string.Equals(candidate.GetName().Name, AssemblyName, StringComparison.Ordinal)) { asm = candidate; break; }
                    }
                    catch { }
                }
                if (asm == null) return;   // keep the AssemblyLoad subscription for a late load
                Type kill = asm.GetType(KillTypeName, false);
                Type network = asm.GetType(NetworkTypeName, false);
                FieldInfo field = kill?.GetField("sentryShot", AnyStatic);
                bool fieldOk = field != null && field.FieldType == typeof(bool) && field.IsStatic && !field.IsInitOnly;
                bool dispatchOk = false;
                MethodInfo dispatch = network?.GetMethod("RecieveBytes_Prefix", AnyStatic);
                if (dispatch != null && dispatch.ReturnType == typeof(bool))
                {
                    ParameterInfo[] ps = dispatch.GetParameters();
                    if (ps.Length == 3 && ps[1].ParameterType == typeof(uint) && ps[2].ParameterType == typeof(ulong)
                        && ps[0].ParameterType.Name == "Il2CppStructArray`1")
                    {
                        foreach (CustomAttributeData ca in dispatch.GetCustomAttributesData())
                        {
                            try
                            {
                                if (ca.AttributeType.FullName != "HarmonyLib.HarmonyPatch") continue;
                                if (ca.ConstructorArguments.Count >= 2
                                    && ca.ConstructorArguments[0].Value is Type target
                                    && target.FullName == "SNetwork.SNet_Replication"
                                    && string.Equals(ca.ConstructorArguments[1].Value as string, "RecieveBytes", StringComparison.Ordinal))
                                    dispatchOk = true;
                            }
                            catch { }
                        }
                    }
                }
                bool typeOk = kill != null && network != null;
                bool verified = SentryMarkerPolicy.VerifiedClientDispatch(asm.GetName().Name == AssemblyName, typeOk, fieldOk, dispatchOk);
                _field = verified ? field : null;
                _read = null;
                if (verified)
                {
                    try { _read = Expression.Lambda<Func<bool>>(Expression.Field(null, field)).Compile(); } catch { _read = null; }
                }
                _verified = verified;
                _resolved = true;
                if (verified) _log?.LogInfo("[HITMARKER] optional KillIndicatorFix sentry field verified (client limb evidence only, read-only)");
                else _log?.LogWarning("[HITMARKER] optional KillIndicatorFix sentry field not verified; client sentry packet feedback keeps ordinary behavior");
            }
            catch
            {
                _verified = false; _field = null; _read = null; _resolved = true;
            }
            finally
            {
                if (_resolved && _subscribed)
                {
                    try { AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad; } catch { }
                    _subscribed = false;
                }
            }
        }
    }
}

// 1.2.58: the game's own hitArmor flag (1.0 > m_armorDamageMulti) is the authoritative armor verdict of the exact
// limb hit. 1.2.59: the prefix/finalizer also keeps the exact same-call hitWeakspot/willDie/position/hitArmor and
// the verified client sentry evidence for the GUI indicator inside this call; the original method is untouched.
internal static class HitArmorProofPatch
{
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    internal static void Install(Harmony harmony, ManualLogSource log)
    {
        try
        {
            MethodInfo limb = AccessTools.Method(typeof(Dam_EnemyDamageLimb), "ShowHitIndicator", new[] { typeof(bool), typeof(bool), typeof(Vector3), typeof(bool) });
            MethodInfo prefix = typeof(HitArmorProofPatch).GetMethod(nameof(Prefix), AnyStatic);
            MethodInfo finalizer = typeof(HitArmorProofPatch).GetMethod(nameof(Finalizer), AnyStatic);
            if (limb == null || prefix == null || finalizer == null) { log?.LogWarning("[HITMARKER] limb hit-armor proof unavailable; unconfirmed armor keeps vanilla"); return; }
            if (harmony.Patch(limb, prefix: new HarmonyMethod(prefix), finalizer: new HarmonyMethod(finalizer)) == null) throw new InvalidOperationException("patch refused");
            log?.LogInfo("[HITMARKER] limb hit-armor proof attached (same-call hitArmor only)");
        }
        catch (Exception error) { log?.LogWarning("[HITMARKER] limb hit-armor proof refused: " + error.GetType().Name); }
    }
    private static void Prefix(Dam_EnemyDamageLimb __instance, bool hitWeakspot, bool willDie, Vector3 position, bool hitArmor, out int __state)
    {
        __state = 0;
        try
        {
            bool valid = __instance != null && !__instance.WasCollected;
            long limb = 0;
            if (valid)
            {
                IntPtr pointer = __instance.Pointer;
                if (pointer != IntPtr.Zero) limb = pointer.ToInt64(); else valid = false;
            }
            __state = HitMarkerHud.BeginLimbIndicator(valid, hitWeakspot, willDie, position, hitArmor, limb);
            if (valid && hitArmor && limb != 0) HitMarkerHud.ConfirmArmor(position, limb);
        }
        catch { __state = 0; }
    }
    private static Exception Finalizer(int __state, Exception __exception)
    {
        try { if (__state != 0) HitMarkerHud.EndLimbIndicator(__state); } catch { }
        return __exception;
    }
}



