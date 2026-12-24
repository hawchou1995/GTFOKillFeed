using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace HawChow.GTFOKillFeed;

// Parse once when the event is credited. No raw markup reaches IMGUI or the width calculation.
internal sealed class GearNameText
{
    internal readonly struct Run
    {
        internal readonly string Text;
        internal readonly uint? Rgba;
        internal Run(string text, uint? rgba) { Text = text; Rgba = rgba; }
    }

    internal readonly string Plain;
    internal readonly Run[] Runs;
    internal readonly int BadgeIndex;
    private GearNameText(string text, Run[] runs, int badgeIndex)
    { Plain = text; Runs = runs; BadgeIndex = badgeIndex; }

    // CombatPanel.ResolveWeapon uses the local archetype, then the public item label. Only a short
    // bracketed variant may come from the model name, never the manufacturer's full model string.
    internal static string DisplayName(string archetype, string publicName, string model)
    {
        string label = archetype?.Trim();
        GearNameText local = Parse(label);
        if (string.IsNullOrEmpty(local?.Plain ?? label))
        {
            label = publicName?.Trim();
            local = Parse(label);
        }
        if (string.IsNullOrEmpty(local?.Plain ?? label)) return null;
        var source = BadgeSource(model) ?? BadgeSource(publicName);
        if (source == null) return label;
        string badge = source.Plain.Substring(BadgeStart(source.Plain));
        if ((local?.Plain ?? label).Contains(badge, StringComparison.OrdinalIgnoreCase))
        {
            if (local == null || local.BadgeIndex < 0 || local.ColouredBadge() || !source.ColouredBadge()
                || !local.Plain.EndsWith(badge, StringComparison.OrdinalIgnoreCase)) return label;
            label = local.Markup(0, local.BadgeIndex).TrimEnd();
        }
        return label + " " + source.Markup(source.BadgeIndex, source.Runs.Length);
    }

    private static GearNameText BadgeSource(string raw)
    {
        if (string.IsNullOrEmpty(raw) || !raw.Contains('[')) return null;
        var parsed = Parse(raw);
        return parsed != null && parsed.BadgeIndex >= 0 ? parsed : null;
    }

    private bool ColouredBadge()
    {
        for (int i = BadgeIndex; i < Runs.Length; i++) if (Runs[i].Rgba.HasValue) return true;
        return false;
    }

    // Rebuild only the selected visible runs. Model text outside the badge is never copied.
    private string Markup(int start, int end)
    {
        var result = new StringBuilder();
        for (int i = start; i < end; i++)
        {
            Run run = Runs[i];
            if (run.Rgba.HasValue) result.Append("<color=#").Append(run.Rgba.Value.ToString("X8", CultureInfo.InvariantCulture)).Append('>');
            result.Append(run.Text);
            if (run.Rgba.HasValue) result.Append("</color>");
        }
        return result.ToString();
    }

    private static int BadgeStart(string text)
    {
        if (!text.EndsWith("]", StringComparison.Ordinal)) return -1;
        int i = text.LastIndexOf('[');
        if (i < 0 || text.Length - i < 3 || text.Length - i > 16) return -1;
        for (int j = i + 1; j < text.Length - 1; j++)
            if (text[j] == ']' || char.IsWhiteSpace(text[j])) return -1;
        return i;
    }

    internal static GearNameText Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || (raw.IndexOf('<') < 0 && raw.IndexOf('[') < 0)) return null;
        string input = raw.Length > 1024 ? raw.Substring(0, 1024) : raw;
        var text = new StringBuilder(128);
        var runs = new List<Run>();
        var stack = new Stack<uint?>();
        uint? color = null;
        int start = 0;
        void Flush()
        {
            if (text.Length == start) return;
            runs.Add(new Run(text.ToString(start, text.Length - start), color));
            start = text.Length;
        }
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '<' && i + 1 < input.Length && (char.IsLetter(input[i + 1]) || input[i + 1] == '#' || input[i + 1] == '/'))
            {
                int close = input.IndexOf('>', i + 1);
                if (close < 0) break;
                string tag = input.Substring(i + 1, close - i - 1).Trim();
                i = close;
                if (tag.Equals("/color", StringComparison.OrdinalIgnoreCase))
                {
                    Flush(); color = stack.Count > 0 ? stack.Pop() : null;
                }
                else if (tag.StartsWith("color=", StringComparison.OrdinalIgnoreCase) || tag.StartsWith("#", StringComparison.Ordinal))
                {
                    Flush(); stack.Push(color);
                    string value = tag[0] == '#' ? tag : tag.Substring(6).Trim().Trim('"', '\'');
                    color = ParseColor(value) ?? color;
                }
                continue;
            }
            if (char.IsWhiteSpace(c) || char.IsControl(c)) c = ' ';
            if (text.Length == 0 && c == ' ') continue;
            if (char.IsHighSurrogate(c) && (i + 1 == input.Length || !char.IsLowSurrogate(input[i + 1]))) continue;
            if (char.IsLowSurrogate(c) && (i == 0 || !char.IsHighSurrogate(input[i - 1]))) continue;
            text.Append(c);
        }
        Flush();
        string plain = text.ToString().TrimEnd();
        int badge = BadgeStart(plain);
        int body = badge < 0 ? plain.Length : badge;
        int limit = plain.Length <= 128 ? body : 127 - (plain.Length - body);
        if (limit > 0 && char.IsHighSurrogate(plain[limit - 1])) limit--;
        var visible = new List<Run>(runs.Count + 1);
        int offset = 0, badgeIndex = -1;
        foreach (Run run in runs)
        {
            int end = Math.Min(plain.Length, offset + run.Text.Length);
            if (offset < limit)
            {
                int stop = Math.Min(end, limit);
                string part = plain.Substring(offset, stop - offset);
                if (stop == limit && limit < body) part += "…";
                visible.Add(new Run(part, run.Rgba));
            }
            if (end > body)
            {
                if (badgeIndex < 0) badgeIndex = visible.Count;
                int from = Math.Max(body, offset);
                visible.Add(new Run(plain.Substring(from, end - from), run.Rgba));
            }
            offset = end;
            if (offset >= plain.Length) break;
        }
        if (limit < body) plain = plain.Substring(0, limit) + "…" + plain.Substring(body);
        return new GearNameText(plain, visible.ToArray(), badgeIndex);
    }

    private static uint? ParseColor(string value)
    {
        if (value.Length == 0) return null;
        if (value[0] != '#') return value.ToLowerInvariant() switch
        {
            "red" => 0xFF0000FFu, "green" => 0x008000FFu, "lime" => 0x00FF00FFu,
            "blue" => 0x0000FFFFu, "yellow" => 0xFFFF00FFu, "orange" => 0xFFA500FFu,
            "cyan" or "aqua" => 0x00FFFFFFu, "magenta" or "fuchsia" => 0xFF00FFFFu,
            "white" => 0xFFFFFFFFu, "black" => 0x000000FFu, "grey" or "gray" => 0x808080FFu,
            _ => null
        };
        string hex = value.Substring(1);
        if (hex.Length == 3 || hex.Length == 4)
        {
            var expanded = new StringBuilder(8);
            foreach (char digit in hex) expanded.Append(digit).Append(digit);
            hex = expanded.ToString();
        }
        if (hex.Length != 6 && hex.Length != 8) return null;
        if (!uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgba)) return null;
        return hex.Length == 6 ? (rgba << 8) | 255u : rgba;
    }
}
