using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleTranslator.Engine;

/// <summary>One subtitle: when it shows and what it says.</summary>
public sealed class Cue
{
    public int Id { get; set; }

    public TimeSpan Start { get; set; }

    public TimeSpan End { get; set; }

    /// <summary>Gets or sets the text without formatting tags; line breaks as \n.</summary>
    public string Text { get; set; } = string.Empty;

    public bool Italic { get; set; }

    /// <summary>Gets or sets the ASS/SRT position tag ({\an8} = top of the screen), kept as it was.</summary>
    public string PositionTag { get; set; } = string.Empty;
}

/// <summary>Reads and writes .srt files and lays translated text out so it reads well.</summary>
public static partial class Srt
{
    [GeneratedRegex(@"(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})")]
    private static partial Regex TimeLine();

    [GeneratedRegex(@"\{\\an\d\}")]
    private static partial Regex PosTag();

    [GeneratedRegex(@"\{\\[^}]*\}|</?(?:i|b|u|font)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex AnyTag();

    public static List<Cue> Parse(string content)
    {
        var cues = new List<Cue>();
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('﻿').Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            var m = TimeLine().Match(lines[i]);
            if (!m.Success)
            {
                i++;
                continue;
            }

            var cue = new Cue { Start = Time(m, 1), End = Time(m, 5) };
            i++;
            var text = new List<string>();
            while (i < lines.Length && lines[i].Trim().Length > 0)
            {
                // (a number line followed by a time line belongs to the next cue: a file without blank lines)
                if (i + 1 < lines.Length && int.TryParse(lines[i].Trim(), out _) && TimeLine().IsMatch(lines[i + 1]))
                {
                    break;
                }

                text.Add(lines[i]);
                i++;
            }

            var raw = string.Join("\n", text);
            var pos = PosTag().Match(raw);
            cue.PositionTag = pos.Success ? pos.Value : string.Empty;
            cue.Italic = raw.Contains("<i>", StringComparison.OrdinalIgnoreCase) || raw.Contains("{\\i1}", StringComparison.Ordinal);
            cue.Text = string.Join("\n", AnyTag().Replace(raw, string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
            if (cue.Text.Length > 0)
            {
                cue.Id = cues.Count + 1;
                cues.Add(cue);
            }
        }

        return cues;
    }

    private static TimeSpan Time(Match m, int g) => new(
        0,
        int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture),
        int.Parse(m.Groups[g + 1].Value, CultureInfo.InvariantCulture),
        int.Parse(m.Groups[g + 2].Value, CultureInfo.InvariantCulture),
        int.Parse(m.Groups[g + 3].Value.PadRight(3, '0'), CultureInfo.InvariantCulture));

    public static string Write(IEnumerable<Cue> cues)
    {
        var sb = new StringBuilder();
        int n = 1;
        foreach (var c in cues)
        {
            if (string.IsNullOrWhiteSpace(c.Text))
            {
                continue;
            }

            sb.Append(n++).Append('\n');
            sb.Append(Stamp(c.Start)).Append(" --> ").Append(Stamp(c.End)).Append('\n');
            var text = c.Italic ? "<i>" + c.Text + "</i>" : c.Text;
            sb.Append(c.PositionTag).Append(text).Append("\n\n");
        }

        return sb.ToString();
    }

    private static string Stamp(TimeSpan t) => string.Format(
        CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00},{3:000}", (int)t.TotalHours, t.Minutes, t.Seconds, t.Milliseconds);

    /// <summary>
    /// Lays a translated subtitle out: at most <paramref name="maxChars"/> characters a line, two lines if it fits,
    /// broken where a reader would pause (after punctuation, before a conjunction), both lines about the same length.
    /// A dialogue of two speakers ("- ...\n- ...") keeps one speaker per line.
    /// </summary>
    public static string Layout(string text, int maxChars = 42)
    {
        text = text.Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\N", "\n", StringComparison.Ordinal).Trim();
        var parts = text.Split('\n').Select(p => WhiteSpace().Replace(p, " ").Trim()).Where(p => p.Length > 0).ToList();
        if (parts.Count == 0)
        {
            return string.Empty;
        }

        bool dialogue = parts.Count > 1 && parts.All(p => p.StartsWith('-') || p.StartsWith('–'));
        if (dialogue && parts.All(p => p.Length <= maxChars + 6))
        {
            return string.Join("\n", parts);
        }

        var flat = string.Join(" ", parts);
        if (flat.Length <= maxChars)
        {
            return flat;
        }

        var best = BestBreak(flat, maxChars);
        if (best > 0)
        {
            return flat[..best].TrimEnd() + "\n" + flat[best..].TrimStart();
        }

        // too long for two lines: fill lines greedily (rare; the translator is asked to keep it short)
        var words = flat.Split(' ');
        var linesOut = new List<string>();
        var cur = new StringBuilder();
        foreach (var w in words)
        {
            if (cur.Length > 0 && cur.Length + 1 + w.Length > maxChars)
            {
                linesOut.Add(cur.ToString());
                cur.Clear();
            }

            if (cur.Length > 0)
            {
                cur.Append(' ');
            }

            cur.Append(w);
        }

        linesOut.Add(cur.ToString());
        return string.Join("\n", linesOut);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();

    private static readonly HashSet<string> BreakBefore = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "but", "or", "because", "that", "which", "who", "when", "if", "so", "to", "with", "for", "than", "while", "before", "after",
        "und", "aber", "oder", "weil", "dass", "der", "die", "das", "wenn", "als", "ob", "um", "mit", "für", "denn", "damit", "bevor", "nachdem", "sondern",
    };

    private static int BestBreak(string s, int maxChars)
    {
        int best = -1;
        double bestScore = double.MaxValue;
        for (int i = 1; i < s.Length - 1; i++)
        {
            if (s[i] != ' ')
            {
                continue;
            }

            int a = i, b = s.Length - i - 1;
            if (a > maxChars || b > maxChars)
            {
                continue;
            }

            double score = Math.Abs(a - b);
            char prev = s[i - 1];
            if (prev is '.' or '!' or '?' or '…')
            {
                score -= 14;
            }
            else if (prev is ',' or ';' or ':' or '—' or '–')
            {
                score -= 9;
            }
            else
            {
                int end = s.IndexOf(' ', i + 1);
                var next = s[(i + 1)..(end < 0 ? s.Length : end)];
                if (BreakBefore.Contains(next))
                {
                    score -= 5;
                }
            }

            if (score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }

        return best;
    }
}
