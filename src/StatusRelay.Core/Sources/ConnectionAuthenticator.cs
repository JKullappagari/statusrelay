using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Adds a connection's credentials to a request. Tokens from client-credentials sign-in are kept until
/// shortly before they expire. Errors name what went wrong but never quote a secret.
/// </summary>
public sealed class ConnectionAuthenticator(IHttpClientFactory httpFactory, IOptionsMonitor<StatusRelayOptions> options, TimeProvider clock)
{
    private sealed record Token(string Value, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, Token> _tokens = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="scope">The token scope an adapter needs, for connections that sign in with client credentials.</param>
    public async Task ApplyAsync(HttpRequestMessage request, string? connectionId, string? scope, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) return;

        var connection = options.CurrentValue.Connections.FirstOrDefault(c => string.Equals(c.EffectiveId, connectionId, StringComparison.OrdinalIgnoreCase))
            ?? throw new SourceFormatException($"There is no connection called '{connectionId}'.");

        switch (connection.Kind.Trim().ToLowerInvariant())
        {
            case ConnectionKinds.Bearer:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Required(connection, "token"));
                break;
            case ConnectionKinds.ApiKey:
                request.Headers.TryAddWithoutValidation(connection.Setting("header") ?? "X-Api-Key", Required(connection, "key"));
                break;
            case ConnectionKinds.Basic:
                var pair = Encoding.UTF8.GetBytes($"{Required(connection, "username")}:{Required(connection, "password")}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(pair));
                break;
            case ConnectionKinds.Entra:
                var tenant = Uri.EscapeDataString(Required(connection, "tenantId"));
                var entraScope = connection.Setting("scope") ?? scope ?? throw new SourceFormatException($"Connection '{connection.EffectiveId}' needs a 'scope' setting for this source.");
                var loginUrl = connection.Setting("authority")?.TrimEnd('/') ?? "https://login.microsoftonline.com";
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(connection, $"{loginUrl}/{tenant}/oauth2/v2.0/token", entraScope, ct));
                break;
            case ConnectionKinds.OAuth2:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(connection, Required(connection, "tokenUrl"), connection.Setting("scope") ?? scope, ct));
                break;
            default:
                throw new SourceFormatException($"Connection '{connection.EffectiveId}' has an unknown kind '{connection.Kind}'. Use entra, oauth2, bearer, apikey or basic.");
        }
    }

    /// <summary>A token from an entra or oauth2 connection, for protocols that are not HTTP, such as IMAP.</summary>
    public async Task<string> GetAccessTokenAsync(string connectionId, string scope, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://statusrelay.invalid/");
        await ApplyAsync(request, connectionId, scope, ct);
        return request.Headers.Authorization is { Scheme: "Bearer", Parameter: { } token }
            ? token
            : throw new SourceFormatException($"Connection '{connectionId}' does not provide a token. Use kind entra or oauth2.");
    }

    private async Task<string> GetTokenAsync(ConnectionDefinition connection, string tokenUrl, string? scope, CancellationToken ct)
    {
        var key = $"{connection.EffectiveId}|{tokenUrl}|{scope}";
        if (_tokens.TryGetValue(key, out var cached) && cached.ExpiresAt > clock.GetUtcNow()) return cached.Value;

        await _gate.WaitAsync(ct);
        try
        {
            if (_tokens.TryGetValue(key, out cached) && cached.ExpiresAt > clock.GetUtcNow()) return cached.Value;

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = Required(connection, "clientId"),
            };
            if (connection.Setting("certificateFile") is { } certificate)
            {
                form["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
                form["client_assertion"] = BuildAssertion(certificate, connection.Setting("certificatePassword"), form["client_id"], tokenUrl, clock.GetUtcNow());
            }
            else
            {
                form["client_secret"] = Required(connection, "clientSecret");
            }
            if (scope is not null) form["scope"] = scope;

            using var response = await httpFactory.CreateClient(AdapterSupport.HttpClientName).PostAsync(tokenUrl, new FormUrlEncodedContent(form), ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            string? value = null, error = null;
            var lifetime = 3600d;
            try
            {
                var json = JsonDocument.Parse(body).RootElement;
                value = json.Str("access_token");
                error = json.Str("error");
                if (double.TryParse(json.Str("expires_in"), out var seconds)) lifetime = seconds;
            }
            catch (JsonException)
            {
                // Handled below: there is no token.
            }

            if (!response.IsSuccessStatusCode || value is null)
                throw new SourceFormatException($"Sign-in for connection '{connection.EffectiveId}' failed ({(int)response.StatusCode}{(error is null ? "" : ", " + error)}).");

            // Renew a minute early, so a request never leaves with a token about to expire.
            _tokens[key] = new Token(value, clock.GetUtcNow().AddSeconds(Math.Max(0, lifetime - 60)));
            return value;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Proves who the app is with a certificate, as Entra prefers over a client secret. A signed token, good for ten minutes.</summary>
    internal static string BuildAssertion(string certificatePath, string? password, string clientId, string audience, DateTimeOffset now)
    {
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, password);
        using var key = certificate.GetRSAPrivateKey() ?? throw new SourceFormatException("The certificate has no RSA private key.");

        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        static string EncodeJson(object value) => Encode(JsonSerializer.SerializeToUtf8Bytes(value));

        var head = EncodeJson(new Dictionary<string, string> { ["alg"] = "PS256", ["typ"] = "JWT", ["x5t#S256"] = Encode(SHA256.HashData(certificate.RawData)) });
        var body = EncodeJson(new { aud = audience, iss = clientId, sub = clientId, jti = Guid.NewGuid().ToString(), nbf = now.ToUnixTimeSeconds(), exp = now.AddMinutes(10).ToUnixTimeSeconds() });
        var signature = key.SignData(Encoding.UTF8.GetBytes($"{head}.{body}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        return $"{head}.{body}.{Encode(signature)}";
    }

    private static string Required(ConnectionDefinition connection, string name) =>
        connection.Setting(name) ?? throw new SourceFormatException($"Connection '{connection.EffectiveId}' needs a '{name}' setting.");
}
