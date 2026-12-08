using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Advisories;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Polling;
using StatusRelay.Core.Sources;
using StatusRelay.Core.Storage;

namespace StatusRelay.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers adapters, storage, the poller and their configuration.</summary>
    public static IServiceCollection AddStatusRelay(this IServiceCollection services, IConfiguration configuration, string contentRoot)
    {
        services.Configure<StatusRelayOptions>(configuration.GetSection(StatusRelayOptions.SectionName));
        services.Configure<StatusRelayOptions>(options => SettingKeys.Restore(options, configuration.GetSection(StatusRelayOptions.SectionName)));

        // Worked out here rather than from the options, because these settings feed into the options.
        var dataPath = configuration[$"{StatusRelayOptions.SectionName}:DataPath"] ?? "data";
        var managedPath = Path.Combine(Path.IsPathRooted(dataPath) ? dataPath : Path.GetFullPath(Path.Combine(contentRoot, dataPath)), "managed-config.json");
        services.AddDataProtection();
        services.AddSingleton(sp => new ManagedConfig(managedPath, sp.GetRequiredService<IDataProtectionProvider>(), () => sp.GetRequiredService<IOptionsMonitor<StatusRelayOptions>>()));
        services.AddSingleton<IPostConfigureOptions<StatusRelayOptions>>(sp => sp.GetRequiredService<ManagedConfig>());
        services.AddSingleton<IOptionsChangeTokenSource<StatusRelayOptions>>(sp => sp.GetRequiredService<ManagedConfig>());
        services.AddSingleton(TimeProvider.System);

        services.AddSingleton<IDataFolder>(sp =>
        {
            var path = sp.GetRequiredService<IOptions<StatusRelayOptions>>().Value.DataPath;
            return new DataFolder(Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(contentRoot, path)));
        });

        services.AddSingleton<ResponseCache>();
        services.AddTransient<ConditionalRequestHandler>();
        services.AddHttpClient(AdapterSupport.HttpClientName, (sp, client) =>
            {
                var options = sp.GetRequiredService<IOptions<StatusRelayOptions>>().Value;
                client.Timeout = options.RequestTimeout;
                client.MaxResponseContentBufferSize = MaxResponseBytes(options);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
                client.DefaultRequestHeaders.Accept.ParseAdd("application/json, application/rss+xml, application/atom+xml, text/xml, text/html;q=0.8, */*;q=0.5");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                MaxAutomaticRedirections = 5,
            })
            .AddHttpMessageHandler<ConditionalRequestHandler>();

        // For detection asked for through the API: every connection, redirects included, must go to a public
        // address. No proxy, because the check has to see the real destination rather than the proxy.
        services.AddHttpClient(SourceTypeDetector.PublicHttpClientName, (sp, client) =>
            {
                var options = sp.GetRequiredService<IOptions<StatusRelayOptions>>().Value;
                client.Timeout = options.RequestTimeout;
                client.MaxResponseContentBufferSize = MaxResponseBytes(options);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
                client.DefaultRequestHeaders.Accept.ParseAdd("application/json, application/rss+xml, application/atom+xml, text/xml, text/html;q=0.8, */*;q=0.5");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                MaxAutomaticRedirections = 5,
                UseProxy = false,
                ConnectCallback = PublicAddresses.ConnectAsync,
            });

        services.AddSingleton<RssAdapter>();
        services.AddSingleton<ISourceAdapter>(sp => sp.GetRequiredService<RssAdapter>());
        services.AddSingleton<ISourceAdapter, StatuspageAdapter>();
        services.AddSingleton<ISourceAdapter, StatusIoAdapter>();
        services.AddSingleton<ISourceAdapter, IncidentIoAdapter>();
        services.AddSingleton<ISourceAdapter, AdminLabsAdapter>();
        services.AddSingleton<ISourceAdapter, JsonFeedAdapter>();
        services.AddSingleton<ConnectionAuthenticator>();
        services.AddSingleton<ISourceAdapter, AzureDevOpsAdapter>();
        services.AddSingleton<ISourceAdapter, ZendeskAdapter>();
        services.AddSingleton<ISourceAdapter, Microsoft365Adapter>();
        services.AddSingleton<ISourceAdapter, AzureServiceHealthAdapter>();
        services.AddHttpClient(HttpProbeAdapter.HttpClientName, (sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<StatusRelayOptions>>().Value;
            client.Timeout = options.RequestTimeout;
            client.MaxResponseContentBufferSize = MaxResponseBytes(options);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
        });
        services.AddSingleton<ISourceAdapter, HttpProbeAdapter>();
        services.AddSingleton<ISourceAdapter, PageChangeAdapter>();
        services.AddSingleton<ImapMailboxReader>();
        services.AddSingleton<IMailboxReader>(sp => sp.GetRequiredService<ImapMailboxReader>());
        services.AddSingleton<ISourceAdapter, EmailAdapter>();
        services.AddSingleton<SourceTypeDetector>();

        services.AddSingleton<SqlStatusStore>(sp =>
        {
            // A mistake here stops the app, rather than quietly writing to the wrong place.
            var database = sp.GetRequiredService<IOptions<StatusRelayOptions>>().Value.Database;
            switch (database.Provider.Trim().ToLowerInvariant())
            {
                case "sqlite":
                    return ActivatorUtilities.CreateInstance<SqliteStatusStore>(sp);
                case "postgres":
                case "sqlserver":
                    if (string.IsNullOrWhiteSpace(database.ConnectionString))
                        throw new InvalidOperationException($"StatusRelay:Database:Provider is {database.Provider}, but there is no ConnectionString.");
                    return database.Provider.Trim().Equals("postgres", StringComparison.OrdinalIgnoreCase)
                        ? ActivatorUtilities.CreateInstance<PostgresStatusStore>(sp)
                        : ActivatorUtilities.CreateInstance<SqlServerStatusStore>(sp);
                default:
                    throw new InvalidOperationException($"StatusRelay:Database:Provider '{database.Provider}' is not valid. Use sqlite, postgres or sqlserver.");
            }
        });
        services.AddSingleton<IStatusStore>(sp => sp.GetRequiredService<SqlStatusStore>());
        services.AddSingleton<INotificationLog>(sp => sp.GetRequiredService<SqlStatusStore>());
        services.AddSingleton<IStatusEventSink, LoggingEventSink>();
        services.AddSingleton<IStatusEventSink, NotificationRouter>();

        services.AddHttpClient(HttpChannel.HttpClientName, (sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<StatusRelayOptions>>().Value;
            client.Timeout = options.RequestTimeout;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
        });
        services.AddSingleton<INotificationChannel, EmailChannel>();
        services.AddSingleton<INotificationChannel, TeamsChannel>();
        services.AddSingleton<INotificationChannel, SlackChannel>();
        services.AddSingleton<INotificationChannel, DiscordChannel>();
        services.AddSingleton<INotificationChannel, NtfyChannel>();
        services.AddSingleton<INotificationChannel, GenericWebhookChannel>();
        services.AddSingleton<INotificationChannel, AppriseChannel>();
        services.AddSingleton<INotificationChannel, GoogleChatChannel>();
        services.AddSingleton<INotificationChannel, TelegramChannel>();
        services.AddSingleton<INotificationChannel, GotifyChannel>();
        services.AddSingleton<INotificationChannel, MatrixChannel>();
        services.AddSingleton<INotificationChannel, PagerDutyChannel>();
        services.AddSingleton<ChannelRegistry>();
        services.AddSingleton<NotificationDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<NotificationDispatcher>());

        services.AddSingleton<ILeaseStore>(sp => sp.GetRequiredService<SqlStatusStore>());
        services.AddSingleton<InstanceLease>();
        services.AddSingleton<IAdvisoryStore>(sp => sp.GetRequiredService<SqlStatusStore>());
        services.AddSingleton<AdvisoryFeeds>();
        services.AddSingleton<AdvisoryService>();
        services.AddHostedService(sp => sp.GetRequiredService<AdvisoryService>());

        services.AddHostedService<EmailIdleService>();

        services.AddSingleton<PollingService>();
        services.AddHostedService(sp => sp.GetRequiredService<PollingService>());
        return services;
    }

    internal static long MaxResponseBytes(StatusRelayOptions options) => Math.Max(1, options.MaxResponseMegabytes) * 1024L * 1024L;
}
