using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Engine;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator;

/// <summary>Finds titles that need a translation, gets their subtitles out, has them translated, writes the .srt.</summary>
public sealed class TranslationService(
    ILibraryManager libraryManager,
    IMediaEncoder mediaEncoder,
    IProviderManager providerManager,
    IFileSystem fileSystem,
    IHttpClientFactory httpClientFactory,
    ILogger<TranslationService> logger)
{
    private static readonly string[] TextCodecs = ["subrip", "srt", "ass", "ssa", "webvtt", "vtt", "mov_text", "text"];

    private static readonly Dictionary<string, string[]> LanguageCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Korean"] = ["kor", "ko"], ["Japanese"] = ["jpn", "ja"], ["Chinese"] = ["chi", "zho", "zh", "cmn", "yue"],
        ["English"] = ["eng", "en"], ["German"] = ["ger", "deu", "de"], ["French"] = ["fre", "fra", "fr"],
        ["Spanish"] = ["spa", "es"], ["Italian"] = ["ita", "it"], ["Thai"] = ["tha", "th"], ["Turkish"] = ["tur", "tr"],
        ["Russian"] = ["rus", "ru"], ["Portuguese"] = ["por", "pt"], ["Vietnamese"] = ["vie", "vi"], ["Indonesian"] = ["ind", "id"],
        ["Hindi"] = ["hin", "hi"], ["Arabic"] = ["ara", "ar"], ["Polish"] = ["pol", "pl"], ["Dutch"] = ["dut", "nld", "nl"],
        ["Swedish"] = ["swe", "sv"], ["Danish"] = ["dan", "da"], ["Norwegian"] = ["nor", "nob", "no", "nb"], ["Finnish"] = ["fin", "fi"],
    };

    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ConcurrentDictionary<Guid, int> _failures = new();

    /// <summary>Gets what is being worked on right now (for the settings page), or null.</summary>
    public string? Current { get; private set; }

    /// <summary>Gets how far the current title is, 0-100.</summary>
    public double Progress { get; private set; }

    private CancellationTokenSource? _cancel;

    /// <summary>Stops the title being translated (nothing is written for it).</summary>
    public void Cancel() => _cancel?.Cancel();

    public List<string> LibraryNames() => libraryManager.GetVirtualFolders().Select(f => f.Name).OrderBy(n => n).ToList();

    public IEnumerable<string> RecentLog => _log;

    private static PluginConfiguration Config => Plugin.Instance!.Configuration;

    private void Log(string message)
    {
        logger.LogInformation("{Message}", message);
        _log.Enqueue($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}");
        while (_log.Count > 200)
        {
            _log.TryDequeue(out _);
        }
    }

    public static string LanguageName(string code)
    {
        code = code.Trim();
        foreach (var (name, codes) in LanguageCodes)
        {
            if (codes.Contains(code, StringComparer.OrdinalIgnoreCase) || name.Equals(code, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return code;
    }

    private static bool Is(string? streamLanguage, string languageName) =>
        !string.IsNullOrWhiteSpace(streamLanguage) && LanguageName(streamLanguage) == languageName;

    /// <summary>The subtitle to translate from: text (not a picture), in a source language; the plain one before SDH or forced.</summary>
    private static MediaStream? SourceStream(BaseItem item, IReadOnlyList<string> sources, string target, bool evenIfTargetExists = false)
    {
        var subs = item.GetMediaStreams().Where(s => s.Type == MediaStreamType.Subtitle).ToList();
        if (!evenIfTargetExists && subs.Any(s => Is(s.Language, target)))
        {
            return null;   // (already has subtitles in the language wanted)
        }

        return subs
            .Where(s => sources.Any(src => Is(s.Language, src)) && TextCodecs.Contains(s.Codec ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            .OrderBy(s => s.IsForced ? 1 : 0)
            .ThenBy(s => s.IsHearingImpaired || (s.Title ?? string.Empty).Contains("SDH", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(s => sources.ToList().FindIndex(src => Is(s.Language, src)))
            .FirstOrDefault();
    }

    private static List<string> Sources() => Config.SourceLanguages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(LanguageName).Distinct().ToList();

    private static string Target() => LanguageName(Config.TargetLanguage);

    private static string TargetCode() => Target() switch { "German" => "de", "English" => "en", _ => Config.TargetLanguage.Trim().ToLowerInvariant() };

    private static string OutputPath(BaseItem item)
    {
        var label = string.Concat((Config.TrackLabel ?? string.Empty).Where(ch => char.IsLetterOrDigit(ch) || ch is ' ' or '-'));
        var stem = Path.Combine(Path.GetDirectoryName(item.Path)!, Path.GetFileNameWithoutExtension(item.Path));
        return label.Length > 0 ? $"{stem}.{label}.{TargetCode()}.srt" : $"{stem}.{TargetCode()}.srt";
    }

    /// <summary>The titles that have a subtitle to translate and none in the target language, newest first.</summary>
    public List<BaseItem> Candidates(int limit)
    {
        var sources = Sources();
        var target = Target();
        var roots = libraryManager.GetVirtualFolders()
            .Where(f => Config.Libraries.Length == 0 || Config.Libraries.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
            .SelectMany(f => f.Locations ?? []).ToList();
        var items = libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            IsVirtualItem = false,
            Recursive = true,
        }).OrderByDescending(i => i.DateCreated);   // (newest first: what was just added is what people watch)
        var found = new List<BaseItem>();
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.Path) || !File.Exists(item.Path) || !roots.Any(r => item.Path.StartsWith(r, StringComparison.Ordinal)))
            {
                continue;
            }

            if (_failures.TryGetValue(item.Id, out var n) && n >= 2)
            {
                continue;   // (failed twice since the server started: not again until the next restart)
            }

            if (File.Exists(OutputPath(item)) || SourceStream(item, sources, target) is null)
            {
                continue;
            }

            found.Add(item);
            if (found.Count >= limit)
            {
                break;
            }
        }

        return found;
    }

    private List<BaseItem> _cached = [];
    private DateTime _cachedAt = DateTime.MinValue;
    private Task? _refreshing;

    /// <summary>
    /// The same list for the settings page, which asks every few seconds: going through a big library takes a while,
    /// so this answers at once with what was found last and looks again in the background when that is older than 10 minutes.
    /// </summary>
    public (List<BaseItem> Items, bool Searching) CandidatesCached()
    {
        if (DateTime.UtcNow - _cachedAt > TimeSpan.FromMinutes(10) && (_refreshing is null || _refreshing.IsCompleted))
        {
            _refreshing = Task.Run(() =>
            {
                try
                {
                    _cached = Candidates(25);
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "Could not list the titles to translate");
                }

                _cachedAt = DateTime.UtcNow;
            });
        }

        return (_cached, _refreshing is { IsCompleted: false });
    }

    public void ForgetCandidates() => _cachedAt = DateTime.MinValue;

    public BaseItem? Find(Guid id) => libraryManager.GetItemById(id);

    /// <summary>Translates one title. Returns a sentence saying what happened.</summary>
    public async Task<string> TranslateAsync(BaseItem item, IProgress<double>? progress, CancellationToken ct, bool evenIfTargetExists = false)
    {
        var cfg = Config;
        if (string.IsNullOrWhiteSpace(cfg.Model) || (cfg.Provider != (int)LlmProvider.OpenAiCompatible && string.IsNullOrWhiteSpace(cfg.ApiKey)))
        {
            throw new InvalidOperationException("No model or API key is set in the plugin's settings.");
        }

        await _one.WaitAsync(ct).ConfigureAwait(false);
        var label = Label(item);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = cancel.Token;
        var outer = progress;
        progress = new Progress<double>(p =>
        {
            Progress = p;
            outer?.Report(p);
        });
        try
        {
            Current = label;
            Progress = 0;
            _cancel = cancel;
            var sources = Sources();
            var target = Target();
            var stream = SourceStream(item, sources, target, evenIfTargetExists)
                ?? throw new InvalidOperationException($"no text subtitle in {string.Join("/", sources)} to translate, or {target} subtitles already exist");
            var sourceName = LanguageName(stream.Language!);
            Log($"{label}: reading the {sourceName} subtitles");
            var cues = Srt.Parse(await ExtractAsync(item, stream, ct).ConfigureAwait(false));
            if (cues.Count < 5)
            {
                throw new InvalidOperationException("the subtitle track is empty");
            }

            using var http = httpClientFactory.CreateClient();
            http.Timeout = TimeSpan.FromMinutes(10);
            var llm = new LlmClient(http, new LlmSettings
            {
                Provider = (LlmProvider)cfg.Provider, ApiKey = cfg.ApiKey, Model = cfg.Model, FallbackModel = cfg.FallbackModel ?? string.Empty, BaseUrl = cfg.BaseUrl, RequestsPerMinute = cfg.RequestsPerMinute,
            }, m => Log($"{label}: {m}"));
            var translator = new Translator(llm, new TranslateOptions { SourceLanguage = sourceName, TargetLanguage = target }, m => Log($"{label}: {m}"));
            var info = Info(item);
            var seriesFile = item is Episode ep ? GlossaryFile(ep.SeriesId, target) : null;
            Glossary? known = null;
            if (seriesFile is not null && File.Exists(seriesFile))
            {
                known = JsonSerializer.Deserialize<Glossary>(await File.ReadAllTextAsync(seriesFile, ct).ConfigureAwait(false), Translator.JsonOpts);
            }

            Log($"{label}: {cues.Count} lines; reading the episode (characters, names)");
            var glossary = await translator.AnalyseAsync(cues, info, known, ct).ConfigureAwait(false);
            progress?.Report(8);
            var result = await translator.TranslateAsync(cues, info, glossary, new Progress<double>(p => progress?.Report(8 + (p * 90))), ct).ConfigureAwait(false);

            var path = OutputPath(item);
            await File.WriteAllTextAsync(path + ".tmp", Srt.Write(result), new System.Text.UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(path + ".tmp", path, true);
            if (seriesFile is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(seriesFile)!);
                await File.WriteAllTextAsync(seriesFile, JsonSerializer.Serialize(Translator.ForSeries(glossary), new JsonSerializerOptions(Translator.JsonOpts) { WriteIndented = true }), ct).ConfigureAwait(false);
            }

            providerManager.QueueRefresh(item.Id, new MetadataRefreshOptions(new DirectoryService(fileSystem)), RefreshPriority.Normal);
            progress?.Report(100);
            ForgetCandidates();
            var done = $"{label}: done, {result.Count} lines in {target} ({llm.Requests} API requests, {llm.ActiveModel}) -> {Path.GetFileName(path)}";
            Log(done);
            return done;
        }
        catch (OperationCanceledException)
        {
            Log($"{label}: stopped");
            throw;
        }
        catch (Exception e)
        {
            _failures.AddOrUpdate(item.Id, 1, (_, n) => n + 1);
            Log($"{label}: FAILED: {e.Message}");
            throw;
        }
        finally
        {
            _cancel = null;
            Current = null;
            _one.Release();
        }
    }

    private static string Label(BaseItem item) => item is Episode e
        ? $"{e.SeriesName} S{e.ParentIndexNumber ?? 0:00}E{e.IndexNumber ?? 0:00}"
        : $"{item.Name}{(item.ProductionYear is { } y ? $" ({y})" : string.Empty)}";

    private static TitleInfo Info(BaseItem item) => new()
    {
        Title = item is Episode e ? e.SeriesName ?? item.Name : item.Name,
        Episode = item is Episode e2 ? $"S{e2.ParentIndexNumber ?? 0:00}E{e2.IndexNumber ?? 0:00} - {e2.Name}" : string.Empty,
        Overview = (item.Overview ?? (item as Episode)?.Series?.Overview ?? string.Empty).Trim(),
        Year = item.ProductionYear,
    };

    private static string GlossaryFile(Guid seriesId, string target) =>
        Path.Combine(Plugin.Instance!.DataFolderPath, "glossaries", $"{seriesId:N}.{target.ToLowerInvariant()}.json");

    /// <summary>Any text subtitle (in the video file or next to it) as .srt text, converted by Jellyfin's ffmpeg.</summary>
    private async Task<string> ExtractAsync(BaseItem item, MediaStream stream, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(mediaEncoder.EncoderPath)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in new[] { "-v", "error", "-nostdin" })
        {
            psi.ArgumentList.Add(a);
        }

        if (stream.IsExternal && !string.IsNullOrEmpty(stream.Path))
        {
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(stream.Path);
        }
        else
        {
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(item.Path);
            // Jellyfin's stream numbers count subtitle files lying next to the video too (they come first), so its
            // number is not ffmpeg's. What stays true: the order of the subtitle tracks inside the file.
            int nth = item.GetMediaStreams().Count(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal && s.Index < stream.Index);
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add($"0:s:{nth}");
        }

        foreach (var a in new[] { "-c:s", "srt", "-f", "srt", "pipe:1" })
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start ffmpeg");
        var err = p.StandardError.ReadToEndAsync(ct);
        var text = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        if (p.ExitCode != 0 || text.Length == 0)
        {
            throw new InvalidOperationException("ffmpeg could not read the subtitle track: " + (await err.ConfigureAwait(false)).Trim());
        }

        return text;
    }

    /// <summary>
    /// Checks a key: asks for the list of models and, if a model is named, has it answer one tiny question.
    /// Throws with the service's own words if the key (or the model) is not accepted.
    /// </summary>
    public async Task<List<string>> TestAsync(int provider, string apiKey, string baseUrl, string model, CancellationToken ct)
    {
        using var http = httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(60);
        var settings = new LlmSettings { Provider = (LlmProvider)provider, ApiKey = apiKey, BaseUrl = baseUrl, Model = model, RequestsPerMinute = 600, MaxRetries = 0 };
        var llm = new LlmClient(http, settings);
        var models = await llm.ListModelsAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(model))
        {
            await llm.JsonAsync("Answer with JSON only.", "Return exactly this JSON: {\"ok\": true}", ct).ConfigureAwait(false);
        }

        return models;
    }

    public async Task<List<string>> ModelsAsync(int provider, string apiKey, string baseUrl, CancellationToken ct)
    {
        using var http = httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(30);
        return await new LlmClient(http, new LlmSettings { Provider = (LlmProvider)provider, ApiKey = apiKey, BaseUrl = baseUrl }).ListModelsAsync(ct).ConfigureAwait(false);
    }
}
