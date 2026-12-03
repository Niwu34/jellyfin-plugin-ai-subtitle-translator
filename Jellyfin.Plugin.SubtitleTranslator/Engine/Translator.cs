using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleTranslator.Engine;

/// <summary>What is known about the title being translated (helps the model: who is who, what kind of story).</summary>
public sealed class TitleInfo
{
    public string Title { get; set; } = string.Empty;

    public string Episode { get; set; } = string.Empty;

    public string Overview { get; set; } = string.Empty;

    public int? Year { get; set; }
}

/// <summary>What the model worked out about a series: carried from episode to episode so names stay the same.</summary>
public sealed class Glossary
{
    public string Summary { get; set; } = string.Empty;

    public string Style { get; set; } = string.Empty;

    public List<Person> Characters { get; set; } = [];

    public List<Term> Terms { get; set; } = [];

    public sealed class Person
    {
        public string Source { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string Gender { get; set; } = string.Empty;

        public string Notes { get; set; } = string.Empty;
    }

    public sealed class Term
    {
        public string Source { get; set; } = string.Empty;

        public string Target { get; set; } = string.Empty;
    }
}

public sealed class TranslateOptions
{
    /// <summary>Gets or sets the target language as an English name: "English", "German".</summary>
    public string TargetLanguage { get; set; } = "English";

    public string SourceLanguage { get; set; } = "Korean";

    public int ChunkSize { get; set; } = 70;

    public int MaxCharsPerLine { get; set; } = 42;
}

/// <summary>
/// Translates a whole subtitle file in three steps:
/// 1. read the entire episode once: who the characters are (name, gender, how they talk to each other), recurring terms;
/// 2. translate in blocks, each with that cast list, the lines before (already translated) and the lines after;
/// 3. check every line came back, redo what is missing, lay the text out for reading.
/// Translating line by line without 1. is what makes machine subtitles unreadable (wrong he/she, names that change).
/// </summary>
public sealed partial class Translator(LlmClient llm, TranslateOptions options, Action<string>? log = null)
{
    public async Task<Glossary> AnalyseAsync(IReadOnlyList<Cue> cues, TitleInfo info, Glossary? known, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Title: {info.Title}{(info.Year is { } y ? $" ({y})" : string.Empty)}");
        if (info.Episode.Length > 0)
        {
            sb.AppendLine($"Episode: {info.Episode}");
        }

        if (info.Overview.Length > 0)
        {
            sb.AppendLine($"Synopsis: {info.Overview}");
        }

        if (known is { Characters.Count: > 0 } || known is { Terms.Count: > 0 })
        {
            sb.AppendLine().AppendLine("Already established in earlier episodes (keep these renderings exactly, add what is new):");
            sb.AppendLine(JsonSerializer.Serialize(new { characters = known!.Characters, terms = known.Terms }, JsonOpts));
        }

        sb.AppendLine().AppendLine($"The complete {options.SourceLanguage} subtitles of this episode:");
        foreach (var c in cues)
        {
            sb.Append(c.Text.Replace('\n', ' ')).Append('\n');
        }

        var system = $$"""
            You prepare a professional subtitle translation from {{options.SourceLanguage}} into {{options.TargetLanguage}}.
            Read the whole episode and work out what a translator must know before starting. Answer with JSON only:
            {
              "summary": "3-5 sentences: what happens, the setting, the tone (comedy, thriller, period drama...)",
              "style": "1-3 sentences on register: how formal the speech is, slang, period language, anything special",
              "characters": [
                {"source": "name as written in the subtitles", "name": "name as it should appear in {{options.TargetLanguage}} subtitles",
                 "gender": "male|female|unknown",
                 "notes": "who they are, relationships, how they address others and are addressed (titles, nicknames, formal/informal)"}
              ],
              "terms": [{"source": "recurring term, place, organisation, title or form of address", "target": "fixed rendering in {{options.TargetLanguage}}"}]
            }
            Rules:
            - Names: use the official/common spelling if the title is known to you; otherwise a consistent romanisation
              (Korean: Revised Romanization, family name first, e.g. "Kim Min-jun").
            - Work out gender and relationships from the dialogue (forms of address like oppa/hyung/noona/eonni, sunbae,
              job titles). Languages that drop the subject need this to get he/she right.
            - For forms of address decide once how they are rendered (usually the person's name, or a natural equivalent
              like "sir", "boss", "Mom"; do not leave "oppa", "sunbae" untranslated unless it is the point of the line).
            - Only list what really occurs. Up to about 25 characters and 40 terms.
            """;
        var j = await llm.JsonAsync(system, sb.ToString(), ct).ConfigureAwait(false);
        var g = j.Deserialize<Glossary>(JsonOpts) ?? new Glossary();
        if (known is not null)
        {
            Merge(g, known);
        }

        log?.Invoke($"analysis: {g.Characters.Count} characters, {g.Terms.Count} terms");
        return g;
    }

    /// <summary>What earlier episodes fixed stays fixed; this episode only adds.</summary>
    private static void Merge(Glossary g, Glossary known)
    {
        foreach (var k in known.Characters)
        {
            var same = g.Characters.FirstOrDefault(c => c.Source == k.Source);
            if (same is null)
            {
                g.Characters.Add(k);
            }
            else
            {
                same.Name = k.Name;
                if (same.Gender is "" or "unknown")
                {
                    same.Gender = k.Gender;
                }
            }
        }

        foreach (var k in known.Terms)
        {
            var same = g.Terms.FirstOrDefault(c => c.Source == k.Source);
            if (same is null)
            {
                g.Terms.Add(k);
            }
            else
            {
                same.Target = k.Target;
            }
        }
    }

    /// <summary>The part of a glossary that the next episode of the series should start from.</summary>
    public static Glossary ForSeries(Glossary g) => new()
    {
        Characters = g.Characters.Take(60).ToList(),
        Terms = g.Terms.Take(120).ToList(),
    };

    public async Task<List<Cue>> TranslateAsync(IReadOnlyList<Cue> cues, TitleInfo info, Glossary glossary, IProgress<double>? progress, CancellationToken ct)
    {
        var done = new Dictionary<int, string>();
        var system = SystemPrompt(info, glossary);
        for (int at = 0; at < cues.Count; at += options.ChunkSize)
        {
            var chunk = cues.Skip(at).Take(options.ChunkSize).ToList();
            await TranslateChunkAsync(system, cues, at, chunk, done, ct).ConfigureAwait(false);
            progress?.Report((double)Math.Min(at + options.ChunkSize, cues.Count) / cues.Count);
        }

        // what did not come back, or came back untranslated: once more in small blocks, then give up on those lines
        var missing = cues.Where(c => !done.ContainsKey(c.Id)).ToList();
        if (missing.Count > 0)
        {
            log?.Invoke($"{missing.Count} lines missing after the first pass; asking again");
            foreach (var block in missing.Chunk(20))
            {
                await TranslateChunkAsync(system, cues, cues.ToList().IndexOf(block[0]), block.ToList(), done, ct).ConfigureAwait(false);
            }
        }

        await CondenseAsync(cues, done, ct).ConfigureAwait(false);

        int failed = 0;
        var result = new List<Cue>(cues.Count);
        foreach (var c in cues)
        {
            if (!done.TryGetValue(c.Id, out var text))
            {
                failed++;
                text = c.Text;   // (better the original than a hole)
            }

            result.Add(new Cue { Id = c.Id, Start = c.Start, End = c.End, Italic = c.Italic, PositionTag = c.PositionTag, Text = Srt.Layout(text, options.MaxCharsPerLine) });
        }

        if (failed > cues.Count / 10)
        {
            throw new LlmAnswerException($"{failed} of {cues.Count} lines could not be translated; nothing was written");
        }

        if (failed > 0)
        {
            log?.Invoke($"{failed} lines stayed in the original language");
        }

        return result;
    }

    /// <summary>
    /// Lines that are on screen too briefly for their length (more than ~20 characters a second) are given back to
    /// the model once to be said shorter. Nobody can read them otherwise.
    /// </summary>
    private async Task CondenseAsync(IReadOnlyList<Cue> cues, Dictionary<int, string> done, CancellationToken ct)
    {
        var dense = new List<(Cue Cue, int Max)>();
        foreach (var c in cues)
        {
            var sec = (c.End - c.Start).TotalSeconds;
            if (sec <= 0 || !done.TryGetValue(c.Id, out var t))
            {
                continue;
            }

            int len = Flat(t).Length;
            int max = Math.Max(14, (int)(sec * 17));
            if (len > 18 && len / sec > 20 && len > max)
            {
                dense.Add((c, max));
            }
        }

        if (dense.Count == 0)
        {
            return;
        }

        log?.Invoke($"{dense.Count} lines are too long for the time they are shown; shortening them");
        var system = $$"""
            You edit {{options.TargetLanguage}} subtitles. Each line below is on screen too briefly to be read at its length.
            Rewrite each one shorter, at most "max" characters, keeping the essential meaning and the speaker's tone:
            drop filler, names already obvious, repetitions; use shorter words and contractions. Stay natural - never
            telegram style, never cut a sentence off. "source" is the original line for reference. If a line cannot be
            made shorter without losing what matters, return it unchanged. A line with two speakers keeps both
            ("- ...\n- ...").
            Answer with JSON only: {"lines": [{"i": same number, "t": "shortened line"}, ...]}
            """;
        foreach (var block in dense.Chunk(60))
        {
            var arr = new JsonArray();
            foreach (var (c, max) in block)
            {
                arr.Add(new JsonObject { ["i"] = c.Id, ["t"] = done[c.Id], ["max"] = max, ["source"] = Flat(c.Text) });
            }

            JsonNode j;
            try
            {
                j = await llm.JsonAsync(system, arr.ToJsonString(JsonOpts), ct).ConfigureAwait(false);
            }
            catch (LlmAnswerException)
            {
                continue;   // (the long version stays)
            }

            var ids = block.ToDictionary(b => b.Cue.Id, b => b.Max);
            foreach (var l in (j is JsonArray a ? a : j["lines"] as JsonArray) ?? [])
            {
                if (l is JsonObject o && o["i"]?.GetValueKind() == JsonValueKind.Number && o["t"]?.GetValueKind() == JsonValueKind.String)
                {
                    int id = o["i"]!.GetValue<int>();
                    var t = o["t"]!.GetValue<string>().Trim();
                    // only take it if it really is shorter, is not empty, and did not turn into something else entirely
                    if (ids.ContainsKey(id) && t.Length >= 2 && Flat(t).Length < Flat(done[id]).Length && !Cjk().IsMatch(t))
                    {
                        done[id] = t;
                    }
                }
            }
        }
    }

    private async Task TranslateChunkAsync(string system, IReadOnlyList<Cue> all, int at, List<Cue> chunk, Dictionary<int, string> done, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var before = all.Skip(Math.Max(0, at - 12)).Take(Math.Min(12, at)).ToList();
        if (before.Count > 0)
        {
            sb.AppendLine("Context: the lines just before (for reference only, do NOT output them):");
            foreach (var c in before)
            {
                sb.Append("  ").Append(Flat(c.Text));
                if (done.TryGetValue(c.Id, out var t))
                {
                    sb.Append("  =>  ").Append(Flat(t));
                }

                sb.Append('\n');
            }

            sb.AppendLine();
        }

        sb.AppendLine("Translate these lines:");
        var arr = new JsonArray();
        foreach (var c in chunk)
        {
            var o = new JsonObject { ["i"] = c.Id, ["t"] = c.Text };
            var sec = (c.End - c.Start).TotalSeconds;
            if (sec > 0)
            {
                o["sec"] = Math.Round(sec, 1);
            }

            arr.Add(o);
        }

        sb.AppendLine(arr.ToJsonString(JsonOpts));
        var after = all.Skip(at + chunk.Count).Take(6).ToList();
        if (after.Count > 0)
        {
            sb.AppendLine().AppendLine("Context: the lines that follow (for reference only, do NOT output them):");
            foreach (var c in after)
            {
                sb.Append("  ").Append(Flat(c.Text)).Append('\n');
            }
        }

        JsonNode j;
        try
        {
            j = await llm.JsonAsync(system, sb.ToString(), ct).ConfigureAwait(false);
        }
        catch (LlmAnswerException e)
        {
            log?.Invoke($"block at line {chunk[0].Id}: {e.Message}");
            return;
        }

        var lines = j is JsonArray a ? a : j["lines"] as JsonArray;
        if (lines is null)
        {
            return;
        }

        var wanted = chunk.ToDictionary(c => c.Id);
        bool needsLatin = options.SourceLanguage is "Korean" or "Japanese" or "Chinese";
        foreach (var l in lines)
        {
            if (l is not JsonObject o || o["i"] is null || o["t"] is null)
            {
                continue;
            }

            int id;
            try
            {
                id = o["i"]!.GetValueKind() == JsonValueKind.String ? int.Parse(o["i"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) : o["i"]!.GetValue<int>();
            }
            catch (Exception e) when (e is FormatException or InvalidOperationException)
            {
                continue;
            }

            var t = o["t"]!.GetValueKind() == JsonValueKind.String ? o["t"]!.GetValue<string>().Trim() : string.Empty;
            if (!wanted.ContainsKey(id) || t.Length == 0)
            {
                continue;
            }

            if (needsLatin && Cjk().IsMatch(t))
            {
                continue;   // (still in the source language: will be asked again)
            }

            done[id] = t;
        }
    }

    private static string Flat(string s) => s.Replace('\n', ' ');

    [GeneratedRegex(@"[가-힯぀-ヿ一-鿿]")]
    private static partial Regex Cjk();

    private string SystemPrompt(TitleInfo info, Glossary g)
    {
        var sb = new StringBuilder();
        sb.AppendLine($$"""
            You are a professional subtitle translator ({{options.SourceLanguage}} to {{options.TargetLanguage}}) writing subtitles
            that read as if the show had been written in {{options.TargetLanguage}}. Viewers read them in a second or two.

            How to translate:
            - Translate meaning and tone, not words. Natural, idiomatic spoken {{options.TargetLanguage}}; contractions; the register of
              the speaker (a teenager, a CEO and a grandmother do not sound alike).
            - Keep it short. Each line has "sec" (how long it is on screen): aim for at most ~17 characters per second and
              at most {{options.MaxCharsPerLine * 2}} characters. Drop filler words before dropping meaning.
            - {{options.SourceLanguage}} often leaves out the subject: work out from the context and the cast list who is meant and
              use the right pronoun (he/she/they/you). Never guess a gender that the cast list contradicts.
            - Names and terms: exactly as in the cast list and glossary below. Forms of address (oppa, hyung, noona, sunbae,
              -nim, -ssi, job titles) become what a native speaker would say: usually the name, or "sir", "boss", "Mom"...
            - Idioms, jokes and wordplay: an equivalent that works, not a literal rendering. Swearing as strong as the original.
            - Sound descriptions and speaker labels for the hard of hearing ("[sighs]", "(phone rings)") stay in brackets, translated.
              Song lyrics stay lyrics. On-screen text and signs: translate plainly.
            - A sentence that runs over several lines must still read as one sentence across those lines: split it at a
              natural point, do not finish it in the first line and repeat it in the next.
            """);
        if (options.TargetLanguage == "German")
        {
            sb.AppendLine("""
                - German: decide "du" or "Sie" per pair of characters from the Korean speech level and relationship
                  (banmal, friends, family, lovers, to younger people: du; jondaetmal to strangers, superiors, elders: Sie)
                  and keep it consistent for that pair until the relationship changes. Natural spoken German, no anglicisms
                  that a German subtitle would not use.
                """);
        }

        sb.AppendLine($$"""

            Format (strict):
            - You get a JSON array of lines {"i": number, "t": text, "sec": seconds}. Answer with JSON only:
              {"lines": [{"i": same number, "t": "translation"}, ...]}
            - Exactly one output line per input line, same "i", same order. Never merge, split, drop or renumber lines,
              even if a line is only a name or a sound.
            - A line with two speakers ("- ...\n- ...") keeps both speakers, each starting with "- " on its own line (\n).
            - Otherwise do not put line breaks in; they are added later.
            """);
        sb.AppendLine().AppendLine($"About this title: {info.Title}{(info.Year is { } y ? $" ({y})" : string.Empty)}{(info.Episode.Length > 0 ? ", " + info.Episode : string.Empty)}");
        if (g.Summary.Length > 0)
        {
            sb.AppendLine("Summary of this episode: " + g.Summary);
        }

        if (g.Style.Length > 0)
        {
            sb.AppendLine("Style: " + g.Style);
        }

        if (g.Characters.Count > 0)
        {
            sb.AppendLine().AppendLine("Cast list:");
            foreach (var c in g.Characters)
            {
                sb.AppendLine($"- {c.Source} = {c.Name} ({c.Gender}): {c.Notes}");
            }
        }

        if (g.Terms.Count > 0)
        {
            sb.AppendLine().AppendLine("Glossary:");
            foreach (var t in g.Terms)
            {
                sb.AppendLine($"- {t.Source} = {t.Target}");
            }
        }

        return sb.ToString();
    }

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
