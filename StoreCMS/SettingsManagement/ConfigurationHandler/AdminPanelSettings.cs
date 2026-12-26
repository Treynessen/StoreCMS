using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Treynessen.TemplatesManagement;

namespace Treynessen.SettingsManagement;

internal sealed record SavedAdminPanelSettings(string RelativePath, bool RecommendationDismissed);

public partial class ConfigurationHandler
{
    private const string AdminPanelSection = "AdminPanelSettings";
    private const string RecommendationKey = "DefaultPathRecommendationDismissed";

    private JsonObject ReadDocument()
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonNode.Parse(input, documentOptions: new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        }) as JsonObject ?? throw new InvalidDataException("Ожидается JSON-объект настроек.");
    }

    internal SavedAdminPanelSettings ReadAdminPanelSettings() => ReadAdminPanelSettings(ReadDocument());

    private static SavedAdminPanelSettings ReadAdminPanelSettings(JsonObject root)
    {
        string segment = AdminPanelAddress.Default;
        if (!root.TryGetPropertyValue(ExistingName(root, AdminPanelSection), out var node))
            return new(segment, false);
        if (node is not JsonObject section)
            throw new InvalidDataException("Некорректный раздел AdminPanelSettings.");
        if (section.TryGetPropertyValue(ExistingName(section, "Path"), out var configured))
        {
            segment = configured is JsonValue value && value.TryGetValue<string>(out string text)
                ? AdminPanelAddress.Normalize(text) : null;
            if (segment is null) throw new InvalidDataException("Некорректный параметр AdminPanelSettings:Path.");
        }
        bool dismissed = section[ExistingName(section, RecommendationKey)] is JsonValue flag
            && flag.TryGetValue<bool>(out bool dismissedValue) && dismissedValue;
        return new(segment, dismissed);
    }

    internal bool DismissAdminPathRecommendation()
    {
        lock (WriteLock)
        {
            var root = ReadDocument();
            var saved = ReadAdminPanelSettings(root);
            if (saved.RelativePath != AdminPanelAddress.Default) return false;
            if (!saved.RecommendationDismissed)
            {
                var name = ExistingName(root, AdminPanelSection);
                var section = root[name] as JsonObject ?? new JsonObject();
                if (section.Parent is null) root[name] = section;
                section[ExistingName(section, RecommendationKey)] = true;
                WriteDocument(root);
            }
            return true;
        }
    }

    internal void ResetAdminPathRecommendation(string activeSegment)
    {
        if (activeSegment == AdminPanelAddress.Default) return;
        lock (WriteLock)
        {
            var root = ReadDocument();
            var saved = ReadAdminPanelSettings(root);
            if (saved.RelativePath != activeSegment || !saved.RecommendationDismissed) return;
            var section = (JsonObject)root[ExistingName(root, AdminPanelSection)];
            section.Remove(ExistingName(section, RecommendationKey));
            WriteDocument(root);
        }
    }

    private void WriteDocument(JsonObject root)
    {
        string content = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
        TemplatesManagementFunctions.WriteCompleteTextFile(path, content);
    }
}
