using Microsoft.Extensions.Configuration;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace StatusRelay.Core.Configuration;

/// <summary>Reads a YAML file into .NET configuration, so a deployment can keep its setup in version control.</summary>
public sealed class YamlConfigurationSource : FileConfigurationSource
{
    public override IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        EnsureDefaults(builder);
        return new YamlConfigurationProvider(this);
    }
}

public sealed class YamlConfigurationProvider(YamlConfigurationSource source) : FileConfigurationProvider(source)
{
    public override void Load(Stream stream)
    {
        using var reader = new StreamReader(stream);
        Data = YamlConfig.Flatten(reader.ReadToEnd());
    }
}

/// <summary>
/// Import and export of sources, channels and connections as YAML. An export is meant to be committed,
/// so anything that could be a secret is left out unless it is only a reference (env: or file:).
/// </summary>
public static class YamlConfig
{
    private static readonly string[] SecretWords = ["password", "secret", "token", "key", "url", "urls", "authorization", "username", "credential"];

    public static IConfigurationBuilder AddYamlFile(this IConfigurationBuilder builder, string path, bool optional, bool reloadOnChange)
    {
        var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;

        // The file watcher needs the folder to exist. With no folder, an optional file is simply not there.
        if (optional && !Directory.Exists(folder)) return builder;

        return builder.Add(new YamlConfigurationSource
        {
            Path = System.IO.Path.GetFileName(path),
            FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(folder),
            Optional = optional,
            ReloadOnChange = reloadOnChange,
        });
    }

    /// <summary>Turns YAML into configuration keys, such as "StatusRelay:Sources:0:Name".</summary>
    public static Dictionary<string, string?> Flatten(string yaml)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        object? root;
        try
        {
            root = new DeserializerBuilder().Build().Deserialize<object?>(yaml);
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new FormatException($"The YAML file could not be read at line {ex.Start.Line}: {ex.Message}", ex);
        }
        Walk(root, null, values);
        return values;
    }

    private static void Walk(object? node, string? prefix, Dictionary<string, string?> values)
    {
        switch (node)
        {
            case IDictionary<object, object?> map:
                foreach (var (key, value) in map) Walk(value, prefix is null ? key.ToString() : $"{prefix}:{key}", values);
                break;
            case IList<object?> list:
                for (var i = 0; i < list.Count; i++) Walk(list[i], $"{prefix}:{i}", values);
                break;
            case null:
                break;
            default:
                if (prefix is not null) values[prefix] = Convert.ToString(node, System.Globalization.CultureInfo.InvariantCulture);
                break;
        }
    }

    /// <summary>The current sources, channels, connections and advisory settings. Sign-in settings are never included.</summary>
    public static string Export(StatusRelayOptions options)
    {
        var document = new Dictionary<string, object?>
        {
            ["StatusRelay"] = new Dictionary<string, object?>
            {
                ["PublicUrl"] = options.PublicUrl,
                ["Sources"] = options.Sources.Select(s => Clean(new Dictionary<string, object?>
                {
                    ["Id"] = s.Id,
                    ["Name"] = s.Name,
                    ["Type"] = s.Type,
                    ["Url"] = s.Url,
                    ["Connection"] = s.Connection,
                    ["PollInterval"] = s.PollInterval?.ToString(),
                    ["Enabled"] = s.Enabled ? null : false,
                    ["Components"] = s.Components.Count > 0 ? s.Components : null,
                    ["Settings"] = PublicSettings(s.Settings),
                })).ToList(),
                ["Channels"] = options.Channels.Select(c => Clean(new Dictionary<string, object?>
                {
                    ["Id"] = c.Id,
                    ["Name"] = c.Name,
                    ["Type"] = c.Type,
                    ["Url"] = IsReference(c.Url) ? c.Url : null,
                    ["Enabled"] = c.Enabled ? null : false,
                    ["Sources"] = c.Sources.Count > 0 ? c.Sources : null,
                    ["Components"] = c.Components.Count > 0 ? c.Components : null,
                    ["MinimumImpact"] = c.MinimumImpact,
                    ["Events"] = c.Events.Count > 0 ? c.Events : null,
                    ["QuietHours"] = c.QuietHours is { } q ? new Dictionary<string, object?> { ["Start"] = q.Start, ["End"] = q.End, ["TimeZone"] = q.TimeZone, ["BelowImpact"] = q.BelowImpact } : null,
                    ["Title"] = c.Title,
                    ["Body"] = c.Body,
                    ["Settings"] = PublicSettings(c.Settings),
                })).ToList(),
                ["Connections"] = options.Connections.Select(c => Clean(new Dictionary<string, object?>
                {
                    ["Id"] = c.Id,
                    ["Name"] = c.Name,
                    ["Kind"] = c.Kind,
                    ["Settings"] = PublicSettings(c.Settings),
                })).ToList(),
                ["Advisories"] = new Dictionary<string, object?>
                {
                    ["Enabled"] = options.Advisories.Enabled,
                    ["IncludeHigh"] = options.Advisories.IncludeHigh,
                    ["IncludeMicrosoft"] = options.Advisories.IncludeMicrosoft,
                    ["MaxAgeDays"] = options.Advisories.MaxAgeDays,
                    ["VendorScores"] = options.Advisories.VendorScores,
                    ["Keywords"] = options.Advisories.Keywords,
                    ["NvdApiKey"] = IsReference(options.Advisories.NvdApiKey) ? options.Advisories.NvdApiKey : null,
                },
            },
        };
        return new SerializerBuilder()
            .WithNamingConvention(NullNamingConvention.Instance)
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
            .Build()
            .Serialize(document);
    }

    /// <summary>
    /// The setup a public read-only copy hands out, as a config/statusrelay.json someone can start their own copy with:
    /// its sources and advisory settings only. No channels, connections or sign-in, no env:/file: references (they point
    /// at the other machine), no secret-looking settings, and no user name or password inside an address.
    /// </summary>
    public static string ExportShared(StatusRelayOptions options)
    {
        var sources = options.Sources
            .Where(s => string.IsNullOrEmpty(s.Connection))
            .Select(s => Clean(new Dictionary<string, object?>
            {
                ["Id"] = s.Id,
                ["Name"] = s.Name,
                ["Type"] = s.Type,
                ["Url"] = WithoutUserInfo(s.Url),
                ["PollInterval"] = s.PollInterval?.ToString(),
                ["Enabled"] = s.Enabled ? null : false,
                ["Components"] = s.Components.Count > 0 ? s.Components : null,
                ["Settings"] = SharedSettings(s.Settings),
            })).ToList();
        var document = new Dictionary<string, object?>
        {
            ["StatusRelay"] = new Dictionary<string, object?>
            {
                ["Sources"] = sources,
                ["Advisories"] = new Dictionary<string, object?>
                {
                    ["Enabled"] = options.Advisories.Enabled,
                    ["IncludeHigh"] = options.Advisories.IncludeHigh,
                    ["IncludeMicrosoft"] = options.Advisories.IncludeMicrosoft,
                    ["MaxAgeDays"] = options.Advisories.MaxAgeDays,
                    ["VendorScores"] = options.Advisories.VendorScores,
                    ["Keywords"] = options.Advisories.Keywords,
                },
            },
        };
        return System.Text.Json.JsonSerializer.Serialize(document, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private static Dictionary<string, string>? SharedSettings(Dictionary<string, string> settings)
    {
        var kept = settings
            .Where(s => !string.IsNullOrEmpty(s.Value) && !IsReference(s.Value) && !LooksSecret(s.Key))
            .ToDictionary(s => s.Key, s => s.Value);
        return kept.Count > 0 ? kept : null;
    }

    private static string? WithoutUserInfo(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0
            ? new UriBuilder(uri) { UserName = "", Password = "" }.Uri.ToString()
            : url;

    /// <summary>Keeps what is safe to commit. References stay, because they hold no secret; literal values of secret-looking settings go.</summary>
    private static Dictionary<string, string>? PublicSettings(Dictionary<string, string> settings)
    {
        var kept = settings
            .Where(s => IsReference(s.Value) || !LooksSecret(s.Key))
            .ToDictionary(s => s.Key, s => s.Value);
        return kept.Count > 0 ? kept : null;
    }

    public static bool LooksSecret(string name) =>
        name.StartsWith("header:", StringComparison.OrdinalIgnoreCase) || SecretWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    public static bool IsReference(string? value) =>
        value is not null && (value.StartsWith("env:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("file:", StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, object?> Clean(Dictionary<string, object?> values) =>
        values.Where(v => v.Value is not null && v.Value is not "").ToDictionary(v => v.Key, v => v.Value);
}
