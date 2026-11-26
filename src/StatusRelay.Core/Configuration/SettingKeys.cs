using Microsoft.Extensions.Configuration;

namespace StatusRelay.Core.Configuration;

/// <summary>
/// Puts back setting names that contain a colon, such as <c>header:Authorization</c>. The configuration system reads a
/// colon as a level (in JSON, YAML and environment variables alike), so binding alone turns that setting into an empty
/// <c>header</c> entry. This rebuilds the full name from the configuration it came from.
/// </summary>
public static class SettingKeys
{
    public static void Restore(StatusRelayOptions options, IConfiguration section)
    {
        Restore(section.GetSection("Sources"), options.Sources.Select(s => s.Settings).ToList());
        Restore(section.GetSection("Channels"), options.Channels.Select(c => c.Settings).ToList());
        Restore(section.GetSection("Connections"), options.Connections.Select(c => c.Settings).ToList());
    }

    private static void Restore(IConfigurationSection list, List<Dictionary<string, string>> bound)
    {
        var items = list.GetChildren().ToList();
        // The binder adds one entry per child, in this order; if that doesn't hold, leave the settings alone.
        if (items.Count != bound.Count) return;
        for (var i = 0; i < items.Count; i++)
            foreach (var setting in items[i].GetSection("Settings").GetChildren())
            {
                var nested = Flatten(setting, setting.Key).ToList();
                if (nested.Count == 0) continue;
                if (string.IsNullOrEmpty(bound[i].GetValueOrDefault(setting.Key))) bound[i].Remove(setting.Key);
                foreach (var (key, value) in nested) bound[i][key] = value;
            }
    }

    private static IEnumerable<(string Key, string Value)> Flatten(IConfigurationSection section, string name)
    {
        foreach (var child in section.GetChildren())
        {
            var key = name + ":" + child.Key;
            if (child.Value is not null) yield return (key, child.Value);
            foreach (var deeper in Flatten(child, key)) yield return deeper;
        }
    }
}
