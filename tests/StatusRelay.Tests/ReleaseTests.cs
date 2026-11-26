using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StatusRelay.Core;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Sources;
using Xunit;

namespace StatusRelay.Tests;

/// <summary>Stands in for a contributor's plugin.</summary>
public sealed class SamplePluginAdapter : ISourceAdapter
{
    public string Type => "sample-plugin";
    public Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken) =>
        Task.FromResult(new SourceSnapshot { Overall = ServiceHealth.Operational });
}

public sealed class SamplePluginChannel : INotificationChannel
{
    public string Type => "sample-plugin";
    public string? FindProblem(ChannelDefinition channel) => null;
    public Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct) => Task.CompletedTask;
}

public sealed class PluginLoaderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("statusrelay-plugins-").FullName;

    [Fact]
    public void A_missing_folder_is_fine() =>
        Assert.Empty(PluginLoader.LoadInto(new ServiceCollection(), Path.Combine(_folder, "nothing-here")));

    [Fact]
    public void Source_types_and_channels_in_a_dll_are_registered()
    {
        File.Copy(typeof(SamplePluginAdapter).Assembly.Location, Path.Combine(_folder, "sample.dll"));
        var services = new ServiceCollection();

        var notes = PluginLoader.LoadInto(services, _folder);

        Assert.Contains(services, s => s.ServiceType == typeof(ISourceAdapter) && s.ImplementationType?.Name == nameof(SamplePluginAdapter));
        Assert.Contains(services, s => s.ServiceType == typeof(INotificationChannel) && s.ImplementationType?.Name == nameof(SamplePluginChannel));
        Assert.StartsWith("Loaded", Assert.Single(notes));
    }

    [Fact]
    public void A_broken_plugin_is_reported_and_does_not_stop_the_app()
    {
        File.WriteAllText(Path.Combine(_folder, "broken.dll"), "this is not a dll");
        var services = new ServiceCollection();

        var note = Assert.Single(PluginLoader.LoadInto(services, _folder));

        Assert.StartsWith("Could not load plugin broken.dll", note);
        Assert.Empty(services);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}

public class YamlConfigTests
{
    private static StatusRelayOptions Bind(string yaml) =>
        new ConfigurationBuilder().AddInMemoryCollection(YamlConfig.Flatten(yaml)).Build().GetSection("StatusRelay").Get<StatusRelayOptions>()!;

    [Fact]
    public void Yaml_binds_like_any_other_configuration()
    {
        var options = Bind("""
            StatusRelay:
              DefaultPollInterval: 00:03:00
              Sources:
                - Name: GitHub
                  Type: statuspage
                  Url: https://www.githubstatus.com
                  Enabled: false
                  Components: [ Actions, Pages ]
                - Name: Second
                  Url: https://x.example
                  Settings:
                    pageId: abc
              Channels:
                - Name: Ops
                  Type: slack
                  QuietHours: { Start: "22:00", End: "07:00" }
            """);

        Assert.Equal(TimeSpan.FromMinutes(3), options.DefaultPollInterval);
        Assert.Equal(2, options.Sources.Count);
        Assert.False(options.Sources[0].Enabled);
        Assert.Equal(new[] { "Actions", "Pages" }, options.Sources[0].Components);
        Assert.Equal("abc", options.Sources[1].Settings["pageId"]);
        Assert.Equal("22:00", options.Channels[0].QuietHours!.Start);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    [InlineData("environment")]
    public void Setting_names_with_a_colon_keep_their_full_name(string format)
    {
        var builder = new ConfigurationBuilder();
        switch (format)
        {
            case "json":
                builder.AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
                    { "StatusRelay": {
                        "Sources": [ { "Name": "Feed", "Type": "json", "Settings": { "itemsPath": "$", "header:Authorization": "Bearer a" } } ],
                        "Channels": [ { "Name": "Hook", "Type": "webhook", "Settings": { "header:X-Token": "env:HOOK_TOKEN" } } ],
                        "Connections": [ { "Name": "api", "Kind": "bearer", "Settings": { "header:X-Tenant": "t1" } } ] } }
                    """)));
                break;
            case "yaml":
                builder.AddInMemoryCollection(YamlConfig.Flatten("""
                    StatusRelay:
                      Sources:
                        - Name: Feed
                          Settings: { itemsPath: $, "header:Authorization": Bearer a }
                      Channels:
                        - Name: Hook
                          Settings: { "header:X-Token": "env:HOOK_TOKEN" }
                      Connections:
                        - Name: api
                          Settings: { "header:X-Tenant": t1 }
                    """));
                break;
            default:
                // StatusRelay__Sources__0__Settings__header__Authorization and so on.
                builder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["StatusRelay:Sources:0:Name"] = "Feed",
                    ["StatusRelay:Sources:0:Settings:itemsPath"] = "$",
                    ["StatusRelay:Sources:0:Settings:header:Authorization"] = "Bearer a",
                    ["StatusRelay:Channels:0:Name"] = "Hook",
                    ["StatusRelay:Channels:0:Settings:header:X-Token"] = "env:HOOK_TOKEN",
                    ["StatusRelay:Connections:0:Name"] = "api",
                    ["StatusRelay:Connections:0:Settings:header:X-Tenant"] = "t1",
                });
                break;
        }
        var section = builder.Build().GetSection("StatusRelay");
        var options = section.Get<StatusRelayOptions>()!;
        SettingKeys.Restore(options, section);

        Assert.Equal(new Dictionary<string, string> { ["itemsPath"] = "$", ["header:Authorization"] = "Bearer a" }, options.Sources[0].Settings);
        Assert.Equal(new Dictionary<string, string> { ["header:X-Token"] = "env:HOOK_TOKEN" }, options.Channels[0].Settings);
        Assert.Equal(new Dictionary<string, string> { ["header:X-Tenant"] = "t1" }, options.Connections[0].Settings);
    }

    [Fact]
    public void An_optional_file_in_a_missing_folder_is_not_an_error()
    {
        var configuration = new ConfigurationBuilder().AddYamlFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "x.yaml"), optional: true, reloadOnChange: true).Build();
        Assert.Empty(configuration.AsEnumerable());
    }

    [Fact]
    public void Bad_yaml_says_where()
    {
        var ex = Assert.Throws<FormatException>(() => YamlConfig.Flatten("a: [1, 2\nb: {"));
        Assert.Contains("line", ex.Message);
    }

    private static StatusRelayOptions Sample() => new()
    {
        PublicUrl = "https://status.example/",
        Sources =
        [
            new SourceDefinition
            {
                Name = "API", Type = "json", Url = "https://api.example/incidents", Connection = "api", Enabled = false,
                Components = ["Core"], PollInterval = TimeSpan.FromMinutes(3),
                Settings = { ["itemsPath"] = "data.items", ["header:Authorization"] = "Bearer LITERAL-HEADER", ["token"] = "LITERAL-TOKEN" },
            },
        ],
        Channels =
        [
            new ChannelDefinition { Name = "Literal", Type = "slack", Url = "https://hooks.slack.com/services/LITERAL-HOOK", MinimumImpact = "Degraded", Events = ["IncidentOpened"], QuietHours = new QuietHoursOptions { Start = "22:00", End = "07:00" } },
            new ChannelDefinition { Name = "Reference", Type = "teams", Url = "env:TEAMS_URL" },
            new ChannelDefinition { Name = "Mail", Type = "email", Settings = { ["host"] = "smtp.example", ["password"] = "LITERAL-PASSWORD", ["username"] = "LITERAL-USER" } },
        ],
        Connections =
        [
            new ConnectionDefinition { Id = "api", Kind = "entra", Settings = { ["tenantId"] = "t1", ["clientSecret"] = "LITERAL-SECRET" } },
            new ConnectionDefinition { Id = "ref", Kind = "bearer", Settings = { ["token"] = "file:/run/secrets/token" } },
        ],
        Advisories = new AdvisoryOptions { Enabled = true, Keywords = ["PHP"], NvdApiKey = "LITERAL-NVD" },
    };

    [Fact]
    public void Exports_leave_out_secrets_but_keep_references()
    {
        var yaml = YamlConfig.Export(Sample());

        Assert.DoesNotContain("LITERAL", yaml);
        Assert.Contains("env:TEAMS_URL", yaml);
        Assert.Contains("file:/run/secrets/token", yaml);
    }

    [Fact]
    public void An_export_can_be_imported_again()
    {
        var back = Bind(YamlConfig.Export(Sample()));

        var source = back.Sources.Single();
        Assert.Equal("API", source.Name);
        Assert.False(source.Enabled);
        Assert.Equal("api", source.Connection);
        Assert.Equal(TimeSpan.FromMinutes(3), source.PollInterval);
        Assert.Equal("data.items", source.Settings["itemsPath"]);

        Assert.Equal(3, back.Channels.Count);
        Assert.Equal("Degraded", back.Channels[0].MinimumImpact);
        Assert.Equal("22:00", back.Channels[0].QuietHours!.Start);
        Assert.Equal("env:TEAMS_URL", back.Channels[1].Url);
        Assert.Equal("smtp.example", back.Channels[2].Setting("host"));
        Assert.Equal("t1", back.Connections[0].Setting("tenantId"));
        Assert.True(back.Advisories.Enabled);
    }
}

public sealed class ExportEndpointTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _apps = [];

    private HttpClient Client(params (string, string)[] settings)
    {
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("StatusRelay:DataPath", _folder);
            b.UseSetting("StatusRelay:ConfigFile", Path.Combine(_folder, "none.json"));
            foreach (var (key, value) in settings) b.UseSetting(key, value);
        });
        _apps.Add(app);
        return app.CreateClient();
    }

    [Fact]
    public async Task Export_is_admin_only_and_holds_no_secrets()
    {
        var client = Client(
            ("StatusRelay:Auth:AdminKey", "k"),
            ("StatusRelay:Channels:0:Name", "Ops"),
            ("StatusRelay:Channels:0:Type", "slack"),
            ("StatusRelay:Channels:0:Url", "https://hooks.slack.com/services/SECRET"));

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/config/export")).StatusCode);

        client.DefaultRequestHeaders.Add("X-Admin-Key", "k");
        var response = await client.GetAsync("/api/config/export");
        var yaml = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Ops", yaml);
        Assert.DoesNotContain("SECRET", yaml);
        Assert.DoesNotContain("AdminKey", yaml);
    }

    [Fact]
    public async Task A_yaml_file_is_loaded_at_startup()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "setup.yaml");
        await File.WriteAllTextAsync(path, """
            StatusRelay:
              Sources:
                - Name: From yaml
                  Type: inbound
                  Url: https://example.com
                  Settings: { token: abc }
            """);

        var sources = await Client(("StatusRelay:YamlFile", path)).GetStringAsync("/api/sources");

        Assert.Contains("From yaml", sources);
    }

    public void Dispose()
    {
        foreach (var app in _apps) app.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
