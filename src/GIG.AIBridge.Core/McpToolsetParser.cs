using System.Text.Json;
using System.Text.RegularExpressions;

namespace GIG.AIBridge.Core;

public sealed record ToolsetInfo(string Name, string Description);

/// <summary>Разбирает реальные ответы list_toolsets, не принимая элементы маркированных списков за имена.</summary>
public static partial class McpToolsetParser
{
    [GeneratedRegex("^\\s*(?:[-*]\\s*)?([A-Za-z0-9_]+(?:\\.[A-Za-z0-9_]+)+)\\s*:\\s*(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex ToolsetLineRegex();

    public static IReadOnlyList<ToolsetInfo> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<ToolsetInfo>();

        // Поддерживаем JSON-ответы в дополнение к известному многострочному текстовому формату.
        var trimmed = text.Trim();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                var jsonResults = ParseJson(document.RootElement);
                if (jsonResults.Count > 0) return jsonResults;
            }
            catch (JsonException) { /* Это может быть обычный текст, начинающийся с фигурной скобки. */ }
        }

        var results = new List<ToolsetInfo>();
        var descriptions = new List<string>();
        string? currentName = null;
        foreach (var rawLine in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var match = ToolsetLineRegex().Match(rawLine);
            if (match.Success)
            {
                AddCurrent();
                currentName = match.Groups[1].Value;
                descriptions.Add(match.Groups[2].Value.Trim());
                continue;
            }

            // Сохранить многострочное описание, но не выделять вложенные маркеры как отдельные наборы.
            if (currentName is not null && !string.IsNullOrWhiteSpace(rawLine))
                descriptions.Add(rawLine.Trim());
        }
        AddCurrent();
        return results;

        void AddCurrent()
        {
            if (currentName is null) return;
            results.Add(new ToolsetInfo(currentName, string.Join(Environment.NewLine, descriptions).Trim()));
            descriptions.Clear();
            currentName = null;
        }
    }

    private static List<ToolsetInfo> ParseJson(JsonElement root)
    {
        var output = new List<ToolsetInfo>();
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray()) Add(item);
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("toolsets", out var toolsets) && toolsets.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in toolsets.EnumerateArray()) Add(item);
            }
            else if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in content.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                        output.AddRange(Parse(text.GetString()));
            }
        }
        return output;

        void Add(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object) return;
            var name = item.TryGetProperty("name", out var nameNode) ? nameNode.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || !name.Contains(".", StringComparison.Ordinal)) return;
            var description = item.TryGetProperty("description", out var descNode) && descNode.ValueKind == JsonValueKind.String
                ? descNode.GetString() ?? string.Empty : string.Empty;
            output.Add(new ToolsetInfo(name, description));
        }
    }
}

public static class McpContentReader
{
    public static string GetText(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.String) return result.GetString() ?? string.Empty;
        var parts = new List<string>();
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    parts.Add(text.GetString() ?? string.Empty);
        }
        if (parts.Count > 0) return string.Join(Environment.NewLine, parts);
        return result.ValueKind == JsonValueKind.Undefined ? string.Empty : JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
    }
}
