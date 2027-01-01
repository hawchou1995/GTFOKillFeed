using System;
using System.IO;
using Gear;

namespace HawChow.GTFOKillFeed;

// Read-only bridge to the game's own generated gear icon API. It is called on the event thread
// when a lethal attribution is captured; all disk probing/decoding stays in IconPipeline.
internal static class GearIconApi
{
    internal static uint Checksum(ItemEquippable item)
    {
        if (item == null) return 0u;
        try { return item.GearIDRange?.GetChecksum() ?? 0u; }
        catch { return 0u; }
    }

    internal static uint Checksum(GearIDRange range)
    {
        if (range == null) return 0u;
        try { return range.GetChecksum(); }
        catch { return 0u; }
    }

    internal static string Path(uint checksum)
        => GearIconPolicy.ResolvePath(checksum, ResolveGamePath);

    private static string ResolveGamePath(uint checksum)
        => GearIconRendering.TryGetGearIconFilePath(checksum, out string path) ? path : null;

    // The game renders gear icons through GearManager's async icon jobs. If the lethal evidence
    // already has a readable file this is a no-op; otherwise ask the game to queue that gear's icon
    // so a later HUD tick can resolve the file path. All failures stay non-fatal (placeholder kept).
    internal static void RequestIcon(ItemEquippable item)
    {
        try { RequestIcon(item?.GearIDRange); }
        catch { }
    }

    internal static void RequestIcon(GearIDRange range)
    {
        if (range == null) return;
        uint checksum = Checksum(range);
        RequestIcon(range, checksum, Path(checksum));
    }

    internal static void RequestIcon(GearIDRange range, uint checksum, string path)
    {
        if (range == null) return;
        try
        {
            if (!GearIconPolicy.ShouldRequestGeneration(checksum, path)) return;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) return;
            GearManager.PostIconJobs(range);
        }
        catch { }
    }
}
