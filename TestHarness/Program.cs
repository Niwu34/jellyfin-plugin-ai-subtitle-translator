// Runs the translation engine on one .srt without Jellyfin:
//   TestHarness in.srt out.srt "Title" "Episode" "Overview" English|German [glossary-in.json]
// env: LLM_PROVIDER=gemini|openai, LLM_KEY, LLM_MODEL, LLM_BASE, LLM_RPM
using System.Text.Json;
using Jellyfin.Plugin.SubtitleTranslator.Engine;

var settings = new LlmSettings
{
    Provider = Environment.GetEnvironmentVariable("LLM_PROVIDER") == "gemini" ? LlmProvider.Gemini : LlmProvider.OpenAiCompatible,
    ApiKey = Environment.GetEnvironmentVariable("LLM_KEY") ?? string.Empty,
    Model = Environment.GetEnvironmentVariable("LLM_MODEL") ?? string.Empty,
    BaseUrl = Environment.GetEnvironmentVariable("LLM_BASE") ?? string.Empty,
    RequestsPerMinute = int.Parse(Environment.GetEnvironmentVariable("LLM_RPM") ?? "30"),
};
using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
void Log(string s) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {s}");
var llm = new LlmClient(http, settings, Log);
var cues = Srt.Parse(File.ReadAllText(args[0]));
Log($"{cues.Count} lines");
var info = new TitleInfo { Title = args[2], Episode = args[3], Overview = args[4] };
var tr = new Translator(llm, new TranslateOptions { TargetLanguage = args[5] }, Log);
Glossary? known = args.Length > 6 && File.Exists(args[6]) ? JsonSerializer.Deserialize<Glossary>(File.ReadAllText(args[6]), Translator.JsonOpts) : null;
var g = await tr.AnalyseAsync(cues, info, known, CancellationToken.None);
File.WriteAllText(args[1] + ".glossary.json", JsonSerializer.Serialize(g, new JsonSerializerOptions(Translator.JsonOpts) { WriteIndented = true }));
var outCues = await tr.TranslateAsync(cues, info, g, new Progress<double>(p => Console.Write($"\r{p:P0}  ")), CancellationToken.None);
File.WriteAllText(args[1], Srt.Write(outCues));
Log($"done, {llm.Requests} requests");
