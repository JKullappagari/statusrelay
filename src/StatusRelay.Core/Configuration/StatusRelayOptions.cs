using System.Text.Json.Serialization;

namespace StatusRelay.Core.Configuration;

/// <summary>Root configuration, bound from the "StatusRelay" section.</summary>
public sealed class StatusRelayOptions
{
    public const string SectionName = "StatusRelay";

    /// <summary>Folder for persisted state and event history. Relative paths are resolved from the content root.</summary>
    public string DataPath { get; set; } = "data";

    /// <summary>Poll interval used when a source does not set its own.</summary>
    public TimeSpan DefaultPollInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Lowest interval allowed, to be polite to providers.</summary>
    public TimeSpan MinimumPollInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Timeout for a single HTTP request to a provider.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Largest response read from a provider or feed, in megabytes. Status pages are well under 1 MB; the largest
    /// feed, Microsoft's monthly security update document, is a few MB. A bigger answer fails, so a huge or broken
    /// page can't use up the server's memory.
    /// </summary>
    public int MaxResponseMegabytes { get; set; } = 32;

    /// <summary>How many sources may be polled at the same time.</summary>
    public int MaxConcurrentPolls { get; set; } = 4;

    /// <summary>Maximum number of events kept in history.</summary>
    public int MaxEvents { get; set; } = 5000;

    /// <summary>Sent with every request so providers can identify the traffic.</summary>
    public string UserAgent { get; set; } = "StatusRelay/0.1 (+https://github.com/statusrelay/statusrelay)";

    /// <summary>Allow the dashboard's "detect source type" helper to make outbound requests.</summary>
    public bool AllowSourceDetection { get; set; } = true;

    /// <summary>The address people reach the dashboard on. When set, notifications link to it.</summary>
    public string? PublicUrl { get; set; }

    public List<SourceDefinition> Sources { get; set; } = [];

    public List<ChannelDefinition> Channels { get; set; } = [];

    public List<ConnectionDefinition> Connections { get; set; } = [];

    public AdvisoryOptions Advisories { get; set; } = new();

    public DatabaseOptions Database { get; set; } = new();

    public MetricsOptions Metrics { get; set; } = new();

    /// <summary>Which save of the settings screen these options include. Set by ManagedConfig, not from configuration.</summary>
    public long ManagedVersion { get; set; }
}

/// <summary>Prometheus metrics at /metrics. Off unless turned on.</summary>
public sealed class MetricsOptions
{
    public bool Enabled { get; set; }

    /// <summary>When set, must be sent as a bearer token. Accepts env: and file:.</summary>
    public string? Token { get; set; }
}

/// <summary>Where state and history are kept. SQLite needs no setup.</summary>
public sealed class DatabaseOptions
{
    /// <summary>sqlite, postgres or sqlserver.</summary>
    public string Provider { get; set; } = "sqlite";

    /// <summary>For postgres and sqlserver. Accepts env: and file:, so the password can stay out of the file.</summary>
    public string? ConnectionString { get; set; }
}

/// <summary>The security advisory feed. Off unless turned on, because it reaches out to public services.</summary>
public sealed class AdvisoryOptions
{
    public bool Enabled { get; set; }

    /// <summary>Also show High severity, not only Critical. NVD publishes many of these.</summary>
    public bool IncludeHigh { get; set; }

    /// <summary>Text to look for, for example "PHP" or "OpenSSL". Matches are pinned to the top and can alert straight away.</summary>
    public List<string> Keywords { get; set; } = [];

    /// <summary>Older advisories are hidden and removed. Also how far back NVD is read.</summary>
    public int MaxAgeDays { get; set; } = 7;

    /// <summary>
    /// Until NVD has scored a CVE itself, which can take weeks, the only score is the one from the vendor that
    /// reported it. All (the default) uses it; Keywords uses it only for CVEs matching a keyword; Off waits for NVD.
    /// See <see cref="VendorScoreModes"/>.
    /// </summary>
    public string VendorScores { get; set; } = VendorScoreModes.All;

    /// <summary>A free key raises NVD's limit from 5 to 50 requests per 30 seconds. Accepts env: and file:.</summary>
    public string? NvdApiKey { get; set; }

    /// <summary>Also read the Microsoft Security Update Guide.</summary>
    public bool IncludeMicrosoft { get; set; }

    public TimeSpan NvdInterval { get; set; } = TimeSpan.FromHours(2);
    public TimeSpan KevInterval { get; set; } = TimeSpan.FromHours(6);

    /// <summary>The hour, in UTC, when the daily digest goes out.</summary>
    public int DigestHourUtc { get; set; } = 8;
}

/// <summary>Values of <see cref="AdvisoryOptions.VendorScores"/>.</summary>
public static class VendorScoreModes
{
    public const string All = "All";
    public const string Keywords = "Keywords";
    public const string Off = "Off";

    /// <summary>The canonical spelling, or null for an unknown value.</summary>
    public static string? Normalise(string? value) =>
        new[] { All, Keywords, Off }.FirstOrDefault(m => string.Equals(m, value?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Credentials a source signs in with, shareable between sources. These are app or service
/// credentials, not a person's login. Settings accept env: and file: so secrets stay out of the file.
/// </summary>
public sealed class ConnectionDefinition
{
    public string? Id { get; set; }
    public string Name { get; set; } = "";

    /// <summary>entra (tenantId, clientId, clientSecret), oauth2 (tokenUrl, clientId, clientSecret, scope), bearer (token), apikey (key, header) or basic (username, password).</summary>
    public string Kind { get; set; } = "";
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public string EffectiveId => string.IsNullOrWhiteSpace(Id) ? Slug.From(Name) : Id.Trim();

    public string? Setting(string key) =>
        Settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? SecretValue.Resolve(value) : null;
}

public static class ConnectionKinds
{
    public const string Entra = "entra";
    public const string OAuth2 = "oauth2";
    public const string Bearer = "bearer";
    public const string ApiKey = "apikey";
    public const string Basic = "basic";
    public const string Imap = "imap";

    /// <summary>A mail server to send email through: host, port, security, from, then optionally username with password or oauthConnection.</summary>
    public const string Smtp = "smtp";
}

/// <summary>One provider to watch.</summary>
public sealed class SourceDefinition
{
    /// <summary>Stable identifier used in URLs and storage. Defaults to a slug of the name.</summary>
    public string? Id { get; set; }

    public string Name { get; set; } = "";

    /// <summary>
    /// Adapter type: statuspage, statusio, incidentio, rss, json, or auto (detect from the URL).
    /// </summary>
    public string Type { get; set; } = SourceTypes.Auto;

    /// <summary>The status page or feed URL.</summary>
    public string Url { get; set; } = "";

    /// <summary>Id of the connection to sign in with, for sources that need one.</summary>
    public string? Connection { get; set; }

    public TimeSpan? PollInterval { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Optional component filter. When set, only components whose name (or "Group / Name") contains
    /// one of these values are shown, and overall health is worked out from those components only.
    /// </summary>
    public List<string> Components { get; set; } = [];

    /// <summary>Type-specific settings, for example field paths for the generic JSON adapter.</summary>
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public string EffectiveId => string.IsNullOrWhiteSpace(Id) ? Slug.From(Name) : Id.Trim();

    public string? Setting(string key) =>
        Settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}

public static class SourceTypes
{
    public const string Auto = "auto";
    public const string Statuspage = "statuspage";
    public const string StatusIo = "statusio";
    public const string IncidentIo = "incidentio";
    public const string AdminLabs = "adminlabs";
    public const string Rss = "rss";
    public const string Json = "json";
    public const string AzureDevOps = "azuredevops";
    public const string Zendesk = "zendesk";
    public const string Microsoft365 = "microsoft365";
    public const string AzureServiceHealth = "azureservicehealth";
    public const string HttpProbe = "httpprobe";
    public const string PageChange = "pagechange";
    public const string Email = "email";

    /// <summary>Pushed to StatusRelay rather than polled. See InboundWebhook.</summary>
    public const string Inbound = "inbound";
}

public static class Slug
{
    public static string From(string text)
    {
        var chars = text.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "source" : slug;
    }
}
