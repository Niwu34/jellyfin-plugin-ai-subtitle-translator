using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.SubtitleTranslator;

/// <summary>The scheduled task: every night, translate up to N titles that still need it.</summary>
public sealed class TranslateTask(TranslationService service) : IScheduledTask
{
    public string Name => "Translate subtitles (AI)";

    public string Key => "AiSubtitleTranslator";

    public string Description => "Translates subtitles of titles that have none in your language (see the plugin's settings).";

    public string Category => "AI Subtitle Translator";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var cfg = Plugin.Instance!.Configuration;
        var items = service.Candidates(Math.Max(1, cfg.MaxItemsPerRun));
        for (int i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = i;
            try
            {
                await service.TranslateAsync(items[i], new Progress<double>(p => progress.Report(((n * 100) + p) / items.Count)), cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException e) when (e.Message.Contains("daily", StringComparison.OrdinalIgnoreCase))
            {
                break;   // (quota used up: tomorrow)
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // (logged by the service; the next title may still work)
            }
        }

        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Triggers(Plugin.Instance!.Configuration);

    /// <summary>The task's triggers for a schedule setting ("off" = none: the task then only runs when started by hand).</summary>
    public static TaskTriggerInfo[] Triggers(Configuration.PluginConfiguration cfg) => cfg.Schedule switch
    {
        "off" => [],
        "interval" => [new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(Math.Clamp(cfg.IntervalHours, 1, 168)).Ticks }],
        _ => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(Math.Clamp(cfg.DailyHour, 0, 23)).Ticks }],
    };
}
