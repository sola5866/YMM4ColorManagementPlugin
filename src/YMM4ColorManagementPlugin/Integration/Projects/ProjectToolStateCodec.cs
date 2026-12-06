using System.IO;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.ColorPipeline.Projects.Serialization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.Projects
{
    internal static class ProjectToolStateCodec
    {
        internal const string PolicyKey = "YMM4ColorManagement.ProjectColor";

        internal static (ProjectColorSettings Settings, ProjectColorDefinitionSnapshot Definitions) Read(
            IReadOnlyDictionary<string, SerializableToolState>? states, ProjectColorSettings defaults,
            ProjectColorDefinitionSnapshot defaultDefinitions)
        {
            if (states is null || !states.TryGetValue(PolicyKey, out var saved))
            {
                return (ProjectColorSettingsNormalizer.Clone(defaults), defaultDefinitions);
            }

            try
            {
                var json = saved?.SavedState ?? throw new InvalidDataException("Project color settings are absent.");
                return (ProjectColorSettingsJson.Read(json, defaults, defaultDefinitions), defaultDefinitions);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException
                or FormatException or NotSupportedException or OverflowException)
            {
                Log.Default.Write("Color Management: Project color settings are invalid; using new Project defaults.", error);
                var fallback = ProjectColorSettingsNormalizer.Clone(defaults);
                fallback.SettingsReadError = error.Message;
                return (fallback, defaultDefinitions);
            }
        }

        internal static SerializableToolState Prepare(ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions)
            => new()
            {
                Title = "Project Color Settings",
                SavedState = ProjectColorSettingsJson.Write(settings, definitions),
            };
    }
}
