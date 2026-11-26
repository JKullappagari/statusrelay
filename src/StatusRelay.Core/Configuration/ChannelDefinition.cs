using System.Text.Json.Serialization;

namespace StatusRelay.Core.Configuration;

/// <summary>
/// One place to send notifications, with its own routing rules. Severities and event types are plain
/// text here, so a typing mistake shows up as a problem on the channel rather than stopping the app.
/// </summary>
public sealed class ChannelDefinition
{
    public string? Id { get; set; }
    public string Name { get; set; } = "";

    /// <summary>One of <see cref="ChannelTypes"/>.</summary>
    public string Type { get; set; } = "";

    /// <summary>Webhook or server address. Accepts "env:NAME" and "file:PATH", like every setting.</summary>
    public string Url { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Source ids or names to relay. Empty means all.</summary>
    public List<string> Sources { get; set; } = [];

    /// <summary>Only relay events that mention one of these components (part of the name is enough). Empty means all.</summary>
    public List<string> Components { get; set; } = [];

    /// <summary>Lowest severity to relay: Maintenance, Degraded, PartialOutage or MajorOutage. Empty means all.</summary>
    public string? MinimumImpact { get; set; }

    /// <summary>Event types to relay. Empty means the defaults in NotificationRules.</summary>
    public List<string> Events { get; set; } = [];

    public QuietHoursOptions? QuietHours { get; set; }

    /// <summary>Optional message templates. See MessageRenderer for the placeholders.</summary>
    public string? Title { get; set; }
    public string? Body { get; set; }

    /// <summary>Settings specific to the channel type.</summary>
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public string EffectiveId => string.IsNullOrWhiteSpace(Id) ? Slug.From(Name) : Id.Trim();

    /// <summary>The real address. Never saved: that would write an env: secret to disk in plain text.</summary>
    [JsonIgnore]
    public string ResolvedUrl => SecretValue.Resolve(Url).Trim();

    public string? Setting(string key) =>
        Settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? SecretValue.Resolve(value) : null;
}

/// <summary>During these hours, lower-severity events are held and sent as one summary when the hours end.</summary>
public sealed class QuietHoursOptions
{
    /// <summary>Local start and end times, for example "22:00" and "07:00".</summary>
    public string Start { get; set; } = "";
    public string End { get; set; } = "";

    /// <summary>Time zone id. Defaults to UTC.</summary>
    public string? TimeZone { get; set; }

    /// <summary>Events at this severity or worse are still sent straight away.</summary>
    public string BelowImpact { get; set; } = "PartialOutage";
}

public static class ChannelTypes
{
    public const string Email = "email";
    public const string Teams = "teams";
    public const string Slack = "slack";
    public const string Discord = "discord";
    public const string Ntfy = "ntfy";
    public const string Webhook = "webhook";
    public const string Apprise = "apprise";
    public const string GoogleChat = "googlechat";
    public const string Telegram = "telegram";
    public const string Gotify = "gotify";
    public const string Matrix = "matrix";
    public const string PagerDuty = "pagerduty";
}

/// <summary>Lets a secret stay out of the config file: "env:NAME" reads an environment variable, "file:PATH" reads a file such as a Docker secret.</summary>
public static class SecretValue
{
    /// <summary>Stands in for a saved secret that can no longer be decrypted.</summary>
    public const string UnreadablePrefix = "unreadable:";

    public static string Resolve(string value)
    {
        if (value.StartsWith(UnreadablePrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("A saved secret can't be read, because the keys in the data folder changed. Enter it again.");
        if (value.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            var name = value[4..];
            return Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"The environment variable {name} is not set.");
        }
        if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            var path = value[5..];
            return File.Exists(path) ? File.ReadAllText(path).Trim() : throw new InvalidOperationException($"The file {path} does not exist.");
        }
        return value;
    }
}
