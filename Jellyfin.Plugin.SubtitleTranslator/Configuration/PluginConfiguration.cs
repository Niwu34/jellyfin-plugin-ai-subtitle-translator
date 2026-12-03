using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SubtitleTranslator.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the API kind: 0 = Google Gemini, 1 = OpenAI-compatible, 2 = Anthropic Claude.</summary>
    public int Provider { get; set; }

    /// <summary>Gets or sets which entry of the settings page's service list was chosen (gemini, claude, openai, openrouter, groq, ollama, custom).</summary>
    public string Service { get; set; } = "gemini";

    public string ApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    /// <summary>Gets or sets the model used when the first one is overloaded; empty = none.</summary>
    public string FallbackModel { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    public int RequestsPerMinute { get; set; } = 8;

    /// <summary>Gets or sets the languages to translate FROM, comma separated ISO codes ("kor" or "kor,jpn").</summary>
    public string SourceLanguages { get; set; } = "kor";

    /// <summary>Gets or sets the language to translate TO: "en" or "de".</summary>
    public string TargetLanguage { get; set; } = "en";

    /// <summary>Gets or sets how many titles one run of the task translates at most (free API tiers have daily limits).</summary>
    public int MaxItemsPerRun { get; set; } = 4;

    /// <summary>Gets or sets the names of the libraries to work on; empty = all.</summary>
    public string[] Libraries { get; set; } = [];

    /// <summary>Gets or sets the label of the subtitle track in Jellyfin (part of the file name).</summary>
    public string TrackLabel { get; set; } = "AI";

    /// <summary>Gets or sets when the task runs by itself: "off", "interval" (every IntervalHours) or "daily" (at DailyHour).</summary>
    public string Schedule { get; set; } = "daily";

    public int IntervalHours { get; set; } = 6;

    public int DailyHour { get; set; } = 3;
}
