using System.Text.Json;

namespace StatusRelay.Core.Sources;

/// <summary>
/// A small path syntax for picking values out of JSON: dot-separated property names with optional
/// array indexes, for example "data.incidents", "result.status[0].name" or "items[*]".
/// "$" or an empty path means the element itself.
/// </summary>
public static class JsonPath
{
    public static JsonElement? Select(JsonElement element, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Trim() is "$" or "$.") return element;

        var current = element;
        foreach (var rawSegment in path.Trim().TrimStart('$').TrimStart('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var segment = rawSegment;
            var indexes = new List<int>();
            var bracket = segment.IndexOf('[');
            if (bracket >= 0)
            {
                foreach (var part in segment[bracket..].Split(['[', ']'], StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(part, out var index)) indexes.Add(index);
                segment = segment[..bracket];
            }

            if (segment.Length > 0)
            {
                if (current.ValueKind != JsonValueKind.Object || !TryGetPropertyIgnoreCase(current, segment, out current))
                    return null;
            }

            foreach (var index in indexes)
            {
                if (current.ValueKind != JsonValueKind.Array || index < 0 || index >= current.GetArrayLength()) return null;
                current = current[index];
            }
        }
        return current;
    }

    public static string? SelectString(JsonElement element, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return Select(element, path) is { } value
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => null,
            }
            : null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
