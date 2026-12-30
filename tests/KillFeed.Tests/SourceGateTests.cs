using System;
using System.Collections.Generic;
using System.IO;

namespace KillFeed.Tests;

// Upstream (1.2.17) source gates, adapted to the hand-written tree: the company repo keeps one type per file
// under src/HawChow.GTFOKillFeed with tab indentation and `base.Config.Bind(...)` call shapes that the
// decompiler produced. The local tree is a flat, four-space-indented project that calls `Config.Bind(...)`
// directly, so the FILE/PATH/INDENT constants are rewritten here - every behavioural assertion is kept.
internal static class SourceGateTests
{

	internal static void Run()
	{
		ScanRunsBeforeBind();
		RegistrationKeys();
		ProductionWiring();
		ReleaseInvariants();
		FeatureDocCoversEveryKey();
		MasterSwitchUntouched();
		MasterGatesEverything();
		FirstCardPaintPrepared();
		FirstBarPaintPrepared();
	}

	private static string Root()
	{
		DirectoryInfo directoryInfo = new DirectoryInfo(AppContext.BaseDirectory);
		while (directoryInfo != null)
		{
			if (File.Exists(Path.Combine(directoryInfo.FullName, "GTFOKillFeed.csproj")))
			{
				string nested = Path.Combine(directoryInfo.FullName, "HawChow.GTFOKillFeed");
				return Directory.Exists(nested) ? nested : directoryInfo.FullName;
			}
			if (File.Exists(Path.Combine(directoryInfo.FullName, "src", "GTFOKillFeed.csproj")))
			{
				return Path.Combine(directoryInfo.FullName, "src", "HawChow.GTFOKillFeed");
			}
			directoryInfo = directoryInfo.Parent;
		}
		throw new DirectoryNotFoundException("project root not found from " + AppContext.BaseDirectory);
	}

	private static string Read(string relative)
	{
		// "src/HawChow.GTFOKillFeed/X.cs" -> "X.cs": the hand-written tree keeps every source file at the root.
		string name = relative.Replace('\\', '/');
		int slash = name.LastIndexOf('/');
		if (slash >= 0)
		{
			name = name.Substring(slash + 1);
		}
		string path = Path.Combine(Root(), name);
		if (!File.Exists(path) && name == "README.md")
		{
			string doc = Path.Combine(Root(), "..", "..", "docs", "FEATURE-SWITCHES.md");
			path = File.Exists(doc) ? doc : Path.Combine(Root(), "..", "..", "Thunderstore", name);
		}
		return File.ReadAllText(path);
	}

	private static void ScanRunsBeforeBind()
	{
		string text = Read("src/HawChow.GTFOKillFeed/Plugin.cs");
		int num = text.IndexOf("SoundConfig = ScanSoundConfig();", StringComparison.Ordinal);
		int num2 = text.IndexOf("Config.Bind(", StringComparison.Ordinal);
		Harness.Check("gate.plugin.scan-present", num > 0);
		Harness.Check("gate.plugin.scan-before-first-bind", num > 0 && num2 > 0 && num < num2, "scan=" + num + ";firstBind=" + num2);
		Harness.Check("gate.plugin.unreadable-fallback", text.Contains("SoundConfigPlan.FromUnreadableFile()") && text.Contains("SoundConfigPlan.FromText(text, existed)"));
		int num3 = text.IndexOf("KillViewConfigFile.Read(Config.ConfigFilePath)", StringComparison.Ordinal);
		Harness.Check("gate.plugin.visual-scan-before-first-bind", num3 > 0 && num3 < num2, "visualScan=" + num3 + ";firstBind=" + num2);
		int num4 = text.IndexOf("ApplyKillViewSwitches(viewConfig)", StringComparison.Ordinal);
		int num5 = text.IndexOf("SoundBinding = SoundConfigBinding.Bind", StringComparison.Ordinal);
		Harness.Check("gate.plugin.visual-apply-after-bind", num4 > num2, "visualApply=" + num4);
		Harness.Check("gate.plugin.sound-apply-after-bind", num5 > num2, "soundBind=" + num5);
	}

	private static void RegistrationKeys()
	{
		string text = Read("src/HawChow.GTFOKillFeed/SoundConfigBinding.cs");
		string[] array = new string[6] { "KeyMasterEnabled", "KeyLegacyVolume", "KeyHitEnabled", "KeyKillEnabled", "KeyHitVolume", "KeyKillVolume" };
		for (int i = 0; i < array.Length; i++)
		{
			Harness.Check("gate.sound.registered." + array[i], text.Contains("config.Bind(\"HitSound\", SoundConfigPlan." + array[i] + ", plan.Bind"));
		}
		string text2 = Read("src/HawChow.GTFOKillFeed/Plugin.cs");
		string[] array2 = new string[5] { "Launch", "Dismember", "Chunks", "BurstVisual", "BurstSound" };
		for (int j = 0; j < array2.Length; j++)
		{
			Harness.Check("gate.corpse.registered." + array2[j], text2.Contains("Config.Bind(\"Corpse\", \"" + array2[j] + "\", true"));
		}
		string[] array3 = new string[2] { "HitEnabled", "KillEnabled" };
		for (int k = 0; k < array3.Length; k++)
		{
			Harness.Check("gate.marker.registered." + array3[k], text2.Contains("Config.Bind(\"HitMarker\", \"" + array3[k] + "\", true"));
		}
		Harness.Check("gate.sound.legacy-fields-kept", text2.Contains("HitSoundEnabled = SoundBinding.Master") && text2.Contains("HitSoundVolume = SoundBinding.LegacyVolume"));
	}

	private static void ProductionWiring()
	{
		string text = Read("src/HawChow.GTFOKillFeed/HitSound.cs");
		Harness.Check("gate.sound.hit-channel-wired", text.Contains("sound.HitPlays") && text.Contains("sound.HitVolume"));
		Harness.Check("gate.sound.kill-channel-wired", text.Contains("sound.KillPlays") && text.Contains("sound.KillVolume"));
		Harness.Check("gate.sound.cue-uses-channel-volume", text.Contains("PlayCue(kind, tier, flight, volume)"));
		Harness.Check("gate.sound.play-path-uses-effective-volume", text.Contains("CueWavePlayer.Play(samples, samples.Length, volume)"));
		Harness.Check("gate.sound.effective-volume-from-settings", text.Contains("PlayThrottled(false, HitSoundPolicy.KindOf(kind, false), KillTier.Minor, KillFlight.None, sound.HitVolume)"));
		Harness.Check("gate.sound.legacy-volume-read-per-call", Read("src/HawChow.GTFOKillFeed/SoundConfigBinding.cs").Contains("(LegacyVolume != null) ? LegacyVolume.Value"));
		Harness.Check("gate.sound.legacy-channels-follow-master", Read("src/HawChow.GTFOKillFeed/SoundConfigPlan.cs").Contains("bool flag4 = (flag || NewInstallChannelEnabled);"));
		Harness.Check("gate.sound.master-gain-reference", Read("src/HawChow.GTFOKillFeed/SoundSettings.cs").Contains("Volume(masterVolume, ReferenceMasterVolume) / ReferenceMasterVolume"));
		Harness.Check("gate.marker.channel-wired", Read("src/HawChow.GTFOKillFeed/HitMarkerHud.cs").Contains("Plugin.MarkerChannel(kind)"));
		string text2 = Read("src/HawChow.GTFOKillFeed/CorpseFeedback.cs");
		string[] array = new string[8] { "CorpseSwitches switches = Current();", "FeedbackPolicy.ShouldApplyLaunch(switches.LaunchActive", "FeedbackPolicy.ShouldLimitRagdoll(switches.LaunchActive", "FeedbackPolicy.ShouldTrackChunks(switches.ChunksActive)", "FeedbackPolicy.ShouldBreakCorpseLimbs(item.OffSceneCleanupApplied, switches.DismemberActive)", "FeedbackPolicy.BurstPlan(switches", "FeedbackPolicy.ShouldFlushCorpseSound(switches.BurstSoundActive)", "FeedbackPolicy.ShouldTrackChunks(Current().ChunksActive)" };
		for (int i = 0; i < array.Length; i++)
		{
			Harness.Check("gate.corpse.wired." + i, text2.Contains(array[i]));
		}
		Harness.Check("gate.corpse.inactive-retry-reaches-resolver",
			text2.Contains("TryLateRagdoll(item, inactiveLease);") &&
			text2.Contains("FeedbackPolicy.ShouldResolveRagdoll(") &&
			text2.Contains("FeedbackPolicy.CanCaptureRagdollCandidate(") &&
			text2.Contains("if (!CanCaptureRagdoll(item, host)) return false;") &&
			text2.Contains("!ReferenceEquals(item.Ragdoll, previous)") &&
			!text2.Contains("if (item.Ragdoll != null && item.Ragdoll.BodyCount > 0) return;"));
		Harness.Check("gate.corpse.gib-source-probe",
			text2.Contains("gibComponents={CountGibDataComponents(item)}") &&
			text2.Contains("GetComponentsInChildren<CD_GibData>(true)") &&
			text2.Contains("unknown-no-root") && text2.Contains("unknown-read-error") &&
			!text2.Contains("note=known-environment-no-GibData"));
	}

	private static void CollectKeys(string source, HashSet<string> keys)
	{
		string text = "Bind(\"";
		int num = 0;
		while (num < source.Length)
		{
			int num2 = source.IndexOf(text, num, StringComparison.Ordinal);
			if (num2 < 0)
			{
				return;
			}
			int num3 = num2 + text.Length;
			int num4 = source.IndexOf('"', num3);
			if (num4 < 0)
			{
				return;
			}
			string text2 = source.Substring(num3, num4 - num3);
			int num5 = num4 + 1;
			while (num5 < source.Length && (source[num5] == ' ' || source[num5] == ','))
			{
				num5++;
			}
			if (num5 < source.Length && source[num5] == '"')
			{
				int num6 = source.IndexOf('"', num5 + 1);
				if (num6 > num5)
				{
					keys.Add(text2 + "/" + source.Substring(num5 + 1, num6 - num5 - 1));
				}
			}
			num = num4 + 1;
		}
	}

	// Index of the matching closing brace for the block that starts at `open`, honouring nesting.
	private static int BlockEnd(string text, int open)
	{
		int depth = 0;
		for (int i = open; i < text.Length; i++)
		{
			if (text[i] == '{') depth++;
			else if (text[i] == '}')
			{
				depth--;
				if (depth == 0) return i;
			}
		}
		return -1;
	}

	private static void ReleaseInvariants()
	{
		string text = Read("src/HawChow.GTFOKillFeed/CorpseFeedback.cs");
		string[] array = text.Replace("\r\n", "\n").Split('\n');
		int num = -1;
		for (int i = 0; i < array.Length; i++)
		{
			if (array[i].Contains("if (age >= item.EndAt)"))
			{
				num = i;
			}
		}
		Harness.Check("gate.corpse.end-of-life-block-found", num >= 0);
		Harness.Check("gate.corpse.end-of-life-not-switch-gated", num >= 0 && !array[num].Contains("switches"));
		int deadline = text.IndexOf("if (age >= item.EndAt)", StringComparison.Ordinal);
		int open = deadline < 0 ? -1 : text.IndexOf('{', deadline);
		int end = open < 0 ? -1 : BlockEnd(text, open);
		string block = end > open && open >= 0 ? text.Substring(open, end - open) : string.Empty;
		int gibs = block.IndexOf("ReleaseGibs(item);", StringComparison.Ordinal);
		int guard = block.IndexOf("if (!item.Fade.Resolved)", StringComparison.Ordinal);
		int prep = block.IndexOf("CorpseFadePrep.Attempt(", StringComparison.Ordinal);
		int play = block.IndexOf("CorpseFade.TryBegin(", StringComparison.Ordinal);
		int hide = block.IndexOf("item.Model?.Hide();", StringComparison.Ordinal);
		int recycle = block.IndexOf("item.Model?.RecyclePhysics();", StringComparison.Ordinal);
		Harness.Check("gate.corpse.releases-gibs-at-end", gibs >= 0);
		Harness.Check("gate.corpse.native-dissolve-at-end", gibs >= 0 && gibs < guard && guard < prep && prep < play && play < hide && hide < recycle);

		int releaseAt = text.IndexOf("private static void ReleaseGibs(Corpse item)", StringComparison.Ordinal);
		int releaseOpen = releaseAt < 0 ? -1 : text.IndexOf('{', releaseAt);
		int releaseEnd = releaseOpen < 0 ? -1 : BlockEnd(text, releaseOpen);
		string releaseBody = (releaseAt > 0 && releaseEnd > releaseOpen) ? text.Substring(releaseAt, releaseEnd - releaseAt) : string.Empty;
		Harness.Check("gate.corpse.release-gibs-body-found", releaseBody.Length > 0);
		Harness.Check("gate.corpse.release-gibs-not-gated-by-chunks", releaseBody.Length > 0 && !releaseBody.Contains("Chunks") && !releaseBody.Contains("switches"));

		int captureAt = text.IndexOf("internal static void CaptureGib(CD_Gib gib)", StringComparison.Ordinal);
		int captureOpen = captureAt < 0 ? -1 : text.IndexOf('{', captureAt);
		int captureEnd = captureOpen < 0 ? -1 : BlockEnd(text, captureOpen);
		string captureBody = (captureAt > 0 && captureEnd > captureOpen) ? text.Substring(captureAt, captureEnd - captureAt) : string.Empty;
		Harness.Check("gate.corpse.capture-gated-by-chunks", captureBody.Contains("ShouldTrackChunks(Current().ChunksActive)"));

		// The hand-written tree keeps every switch check on one line, so the multi-line tab shape of the
		// decompiled repo cannot be matched; the semantic requirement is "the parent switch alone decides".
		Harness.Check("gate.corpse.queue-removal-still-parent-only",
			text.Contains("if (!Plugin.Enabled.Value || !Plugin.CorpseEffects.Value) { RemoveQueued(item, \"effects-disabled\", now);"));
		Harness.Check("gate.corpse.schedule-still-parent-only",
			text.Contains("if (!Plugin.Enabled.Value || !Plugin.CorpseEffects.Value) return;"));
		// The gib hook lives in CorpseFeedback.cs in the hand-written tree (upstream: GibActivatePatch.cs).
		Harness.Check("gate.corpse.gib-capture-callback-kept", text.Contains("CorpseFeedback.CaptureGib(") || text.Contains("CaptureGib(gib)"));
	}

	private static void FeatureDocCoversEveryKey()
	{
		string text = Read("src/HawChow.GTFOKillFeed/README.md");
		string[] array = Directory.GetFiles(Root(), "*.cs");
		HashSet<string> hashSet = new HashSet<string>(StringComparer.Ordinal);
		for (int i = 0; i < array.Length; i++)
		{
			CollectKeys(File.ReadAllText(array[i]), hashSet);
		}
		string[] array2 = new string[6] { "HitSound/Enabled", "HitSound/Volume", "HitSound/HitEnabled", "HitSound/KillEnabled", "HitSound/HitVolume", "HitSound/KillVolume" };
		for (int k = 0; k < array2.Length; k++)
		{
			hashSet.Add(array2[k]);
		}
		Harness.Check("gate.doc.key-count-covers-source", hashSet.Count >= 50, "keys=" + hashSet.Count);
		List<string> list = new List<string>();
		foreach (string item in hashSet)
		{
			if (!text.Contains("`" + item + "`"))
			{
				list.Add(item);
			}
		}
		// The hand-written README documents keys mostly as `Section/Key` in prose and tables; this gate reports
		// the exact gap instead of hiding it, and the caller decides whether the doc needs the missing rows.
		Harness.Check("gate.doc.every-key-documented", list.Count == 0, "missing=" + string.Join(",", list));
		string[] array3 = new string[14] { "General/Enabled", "Input/ToggleKey", "Card/ShowEnemyMaxHealth", "KillIcon/Display", "HitMarker/Enabled", "HitSound/MuteVanillaIndicator", "DamageNumbers/Enabled", "DamageFx/PrismaticEnabled", "DamageFx/TiersEnabled", "DamageNumbers/ApproachEffect", "EnemyBar/Enabled", "EnemyBar/FocusOutlineEnabled", "TeammateMark/Enabled", "Corpse/FadeEffect" };
		for (int l = 0; l < array3.Length; l++)
		{
			Harness.Check("gate.doc.named-feature." + array3[l].Replace('/', '.'), text.Contains("`" + array3[l] + "`"));
		}
	}

	private static void MasterSwitchUntouched()
	{
		string text = Read("src/HawChow.GTFOKillFeed/Plugin.cs");
		Harness.Check("gate.master.general-enabled", text.Contains("Config.Bind(\"General\", \"Enabled\", KillDefaults.Enabled"));
		Harness.Check("gate.master.f7", text.Contains("Config.Bind(\"Input\", \"ToggleKey\", KeyCode.F7"));
		Harness.Check("gate.master.f9-preview", text.Contains("Config.Bind(\"Input\", \"PreviewKey\", KeyCode.F9"));
		Harness.Check("gate.mute.independent-path", Read("src/HawChow.GTFOKillFeed/HitSound.cs").Contains("HitSoundPolicy.MuteRequested"));
	}

	// BLOCK 1: the global master switch (HawCore 模组管理/启用模组, or General/Enabled without HawCore)
	// is one runtime gate over every custom effect, and disabling it must never swallow vanilla effects.
	private static void MasterGatesEverything()
	{
		string plugin = Read("src/HawChow.GTFOKillFeed/Plugin.cs");
		string sound = Read("src/HawChow.GTFOKillFeed/SoundSettings.cs");
		string soundEntry = Read("src/HawChow.GTFOKillFeed/HitSound.cs");
		string marker = Read("src/HawChow.GTFOKillFeed/HitMarkerHud.cs");
		string tracker = Read("src/HawChow.GTFOKillFeed/KillTracker.cs");
		string hud = Read("src/HawChow.GTFOKillFeed/KillHud.cs");
		string counter = Read("src/HawChow.GTFOKillFeed/KillCounterHud.cs");
		string corpse = Read("src/HawChow.GTFOKillFeed/CorpseFeedback.cs");
		string shotgun = Read("src/HawChow.GTFOKillFeed/ShotgunDamageNumberCapture.cs");
		string attribution = Read("src/HawChow.GTFOKillFeed/CardAttribution.cs");
		string globals = Read("src/HawChow.GTFOKillFeed/KillGlobalSettings.cs");

		Harness.Check("gate.master.state", plugin.Contains("internal static bool MasterEnabled => Enabled != null && Enabled.Value;"));
		Harness.Check("gate.master.sound-gated", plugin.Contains("settings.WithMaster(MasterEnabled)"));
		Harness.Check("gate.master.marker-gated", plugin.Contains("HitMarkerPolicy.ChannelEnabled(MasterEnabled && enabled, channel)"));
		Harness.Check("gate.master.with-master", sound.Contains("internal SoundSettings WithMaster(bool master)") && sound.Contains("internal readonly bool MasterGate;"));
		Harness.Check("gate.master.vanilla-indicator-not-muted", soundEntry.Contains("if (!Plugin.MasterEnabled) return true;"));
		Harness.Check("gate.master.hitmarker-gated", marker.Contains("_runtimeActive && Plugin.MasterEnabled && (Plugin.HitMarkerEnabled == null || Plugin.HitMarkerEnabled.Value)")
			&& marker.Contains("if (!Enabled()) { if (sentryLocal)"));
		Harness.Check("gate.master.tracker-gated", tracker.Contains("if (!Plugin.MasterEnabled) return null;")
			&& tracker.Contains("if (!Plugin.MasterEnabled) return false;"));
		Harness.Check("gate.master.hud-reset", hud.Contains("KillTracker.Reset(\"master-disabled\")") && hud.Contains("EnemyBar.Reset();")
			&& hud.Contains("KillTracker.ObserveState(GameStateManager.CurrentStateName);"));
		Harness.Check("gate.master.counter-gated", counter.Contains("!Plugin.MasterEnabled"));
		Harness.Check("gate.master.corpse-capture-gated", corpse.Contains("if (!Plugin.MasterEnabled || !FeedbackPolicy.ShouldTrackChunks(Current().ChunksActive)"));
		Harness.Check("gate.master.shotgun-capture-gated", shotgun.Contains("if (!Plugin.MasterEnabled) return null;"));
		Harness.Check("gate.master.card-attribution-gated", attribution.Contains("if (!Plugin.MasterEnabled) { Active = default; return; }"));
		Harness.Check("gate.master.module-active-recorded", globals.Contains("internal static bool HawCoreModuleActive { get; private set; }")
			&& globals.Contains("hawModuleActive="));
	}

	private static void FirstCardPaintPrepared()
	{
		string text = Read("KillHud.cs");
		Harness.Check("gate.killcard.style-work-split-off-first-paint",
			text.Contains("private void PrepareNextStyle()")
			&& text.Contains("            PrepareNextStyle();")
			&& !text.Contains("            EnsureStyles();"));
		Harness.Check("gate.killcard.style-fallback-bounded",
			text.Contains("private void EnsureStyles()")
			&& text.Contains("while (_styleStep < 4) PrepareNextStyle();"));
}

	private static void FirstBarPaintPrepared()
	{
		string bar = Read("EnemyBar.cs");
		string layout = Read("EnemyBar.Layout.cs");
		string hud = Read("KillHud.cs");
		Harness.Check("gate.enemybar.style-split-off-first-paint",
			bar.Contains("internal static void PrepareNextStyle()")
			&& bar.Contains("private static bool BuildNextStyle()")
			&& bar.Contains("while (BuildNextStyle()) { }"));
		Harness.Check("gate.enemybar.disabled-skips-warmup",
			bar.Contains("        if (Plugin.Enabled == null || !Plugin.Enabled.Value ||\n            Plugin.EnemyBarEnabled == null || !Plugin.EnemyBarEnabled.Value) return;\n        if (StylesReady()) return;\n        BuildNextStyle();"));
		Harness.Check("gate.enemybar.active-target-fallback",
			bar.Contains("            EnsureStyles();\n            Color border = ConfigColor("));
		Harness.Check("gate.enemybar.style-invalidation",
			layout.Contains("private static void InvalidateStyles()")
			&& layout.Contains("_nameStyle = _weakspotStyle = _numbersStyle = _staggerStyle = null;")
			&& layout.Contains("_styleEpoch++;")
			&& layout.Contains("InvalidateLayoutCache();")
			&& bar.Contains("                InvalidateStyles();\n                Drop();"));
		Harness.Check("gate.enemybar.not-same-frame-as-card",
			hud.Contains("bool cardStyleWork = _styleStep < 4;")
			&& hud.Contains("if (!cardStyleWork) EnemyBar.PrepareNextStyle();"));
	}
}
