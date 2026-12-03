using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.SubtitleTranslator;

/// <summary>AI Subtitle Translator: translates the subtitles a title has into the language you read.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "AI Subtitle Translator";

    public override Guid Id => Guid.Parse("d851c79b-9e0d-4c92-b016-4504924ce753");

    public override string Description => "Translates existing subtitles (e.g. Korean) into English or German with a language model, in readable quality.";

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo { Name = Name, EmbeddedResourcePath = GetType().Namespace + ".Configuration.config.html" },
    ];
}
