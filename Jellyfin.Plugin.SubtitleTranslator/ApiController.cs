using System.ComponentModel.DataAnnotations;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.AspNetCore.Authorization;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SubtitleTranslator;

/// <summary>What the settings page talks to (administrators only).</summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("AiSubtitleTranslator")]
public sealed class ApiController(TranslationService service, ITaskManager taskManager) : ControllerBase
{
    public sealed class ModelsRequest
    {
        public int Provider { get; set; }

        public string ApiKey { get; set; } = string.Empty;

        public string BaseUrl { get; set; } = string.Empty;

        public string Model { get; set; } = string.Empty;
    }

    /// <summary>Is the key accepted (and does the model answer)? Returns the models the key can use.</summary>
    [HttpPost("Test")]
    public async Task<ActionResult<object>> Test([FromBody] ModelsRequest request, CancellationToken ct)
    {
        try
        {
            var models = await service.TestAsync(request.Provider, request.ApiKey.Trim(), request.BaseUrl.Trim(), request.Model, ct).ConfigureAwait(false);
            return new { ok = true, models };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException or Engine.LlmAnswerException)
        {
            return new { ok = false, message = e.Message, models = Array.Empty<string>() };
        }
    }

    /// <summary>Puts the schedule from the saved settings on the scheduled task (call after saving the settings).</summary>
    [HttpPost("Schedule")]
    public ActionResult Schedule()
    {
        var worker = taskManager.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask is TranslateTask);
        if (worker is null)
        {
            return NotFound();
        }

        worker.Triggers = TranslateTask.Triggers(Plugin.Instance!.Configuration);
        return NoContent();
    }

    /// <summary>Starts the scheduled task now (translates the next titles waiting).</summary>
    [HttpPost("RunNow")]
    public ActionResult RunNow()
    {
        taskManager.QueueScheduledTask<TranslateTask>();
        return Accepted();
    }

    /// <summary>Stops the title being translated.</summary>
    [HttpPost("Cancel")]
    public ActionResult Cancel()
    {
        service.Cancel();
        var worker = taskManager.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask is TranslateTask);
        if (worker is not null && worker.State == TaskState.Running)
        {
            taskManager.Cancel(worker);
        }

        return NoContent();
    }

    /// <summary>The models the given key can use.</summary>
    [HttpPost("Models")]
    public async Task<ActionResult<List<string>>> Models([FromBody] ModelsRequest request, CancellationToken ct)
    {
        try
        {
            return await service.ModelsAsync(request.Provider, request.ApiKey, request.BaseUrl, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            return BadRequest(e.Message);
        }
    }

    /// <summary>What is running, what would be translated next, the last log lines.</summary>
    [HttpGet("Status")]
    public ActionResult<object> Status()
    {
        var (items, searching) = service.CandidatesCached();
        var next = items.Select(i => new { id = i.Id, name = NameOf(i) }).ToList();
        return new { current = service.Current, progress = Math.Round(service.Progress), searching, next, libraries = service.LibraryNames(), log = service.RecentLog.Reverse().Take(60).ToList() };
    }

    private static string NameOf(MediaBrowser.Controller.Entities.BaseItem i) =>
        i is Episode e ? $"{e.SeriesName} S{e.ParentIndexNumber ?? 0:00}E{e.IndexNumber ?? 0:00} {e.Name}" : $"{i.Name} ({i.ProductionYear})";

    /// <summary>Translate one title now (runs in the background; watch Status). force: even if it already has subtitles in the target language.</summary>
    [HttpPost("Translate")]
    public ActionResult Translate([FromQuery, Required] Guid itemId, [FromQuery] bool force = false)
    {
        var item = service.Find(itemId);
        if (item is null)
        {
            return NotFound();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await service.TranslateAsync(item, null, CancellationToken.None, force).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // (in the log)
            }
        });
        return Accepted();
    }
}
