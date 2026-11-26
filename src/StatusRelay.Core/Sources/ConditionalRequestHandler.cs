using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace StatusRelay.Core.Sources;

/// <summary>The last response for each request that can be revalidated. Outlives the handlers, which HttpClientFactory recycles.</summary>
public sealed class ResponseCache
{
    internal sealed record Entry(EntityTagHeaderValue? ETag, DateTimeOffset? LastModified, byte[] Body, MediaTypeHeaderValue? ContentType);

    internal ConcurrentDictionary<string, Entry> Entries { get; } = new();
}

/// <summary>
/// Sends If-None-Match and If-Modified-Since on repeat requests, which is lighter on providers' servers.
/// A 304 reply is turned back into a normal response with the saved body, so adapters need no changes.
/// </summary>
public sealed class ConditionalRequestHandler(ResponseCache cache) : DelegatingHandler
{
    private const int MaxCachedBytes = 5 * 1024 * 1024;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Signed-in requests are skipped: their token changes hourly, and each one would leave a saved copy behind.
        if (request.Method != HttpMethod.Get || request.Headers.Authorization is not null)
            return await base.SendAsync(request, cancellationToken);

        // Headers are part of the key: two sources can read one URL with different API keys.
        var key = $"{request.RequestUri}\n{request.Headers}";
        if (cache.Entries.TryGetValue(key, out var saved))
        {
            if (saved.ETag is not null) request.Headers.IfNoneMatch.Add(saved.ETag);
            if (saved.LastModified is not null) request.Headers.IfModifiedSince = saved.LastModified;
        }

        var response = await base.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotModified && saved is not null)
        {
            response.Dispose();
            var content = new ByteArrayContent(saved.Body);
            content.Headers.ContentType = saved.ContentType;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request };
        }

        if (response.IsSuccessStatusCode && (response.Headers.ETag is not null || response.Content.Headers.LastModified is not null))
        {
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (body.Length <= MaxCachedBytes)
                cache.Entries[key] = new ResponseCache.Entry(response.Headers.ETag, response.Content.Headers.LastModified, body, response.Content.Headers.ContentType);
            else
                cache.Entries.TryRemove(key, out _);
        }
        return response;
    }
}
