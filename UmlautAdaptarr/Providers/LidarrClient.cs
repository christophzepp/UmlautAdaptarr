using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using UmlautAdaptarr.Models;
using UmlautAdaptarr.Options.ArrOptions.InstanceOptions;
using UmlautAdaptarr.Services;
using UmlautAdaptarr.Utilities;

namespace UmlautAdaptarr.Providers;

public class LidarrClient : ArrClientBase
{
    // Project the JSON stream into the few fields used for matching. No full response
    // strings, dynamic JSON trees or IMemoryCache entries survive an artist request.
    private sealed record Artist(int Id);
    private sealed record AlbumArtist(string? ArtistName);
    private sealed record Album(string? Title, AlbumArtist? Artist);

    private readonly CacheService _cacheService;
    private readonly IHttpClientFactory _clientFactory;
    private readonly ILogger<LidarrClient> _logger;
    private const string MediaType = "audio";

    public LidarrClient([ServiceKey] string instanceName,
        IHttpClientFactory clientFactory,
        CacheService cacheService,
        IMemoryCache cache, IOptionsMonitor<LidarrInstanceOptions> options,
        ILogger<LidarrClient> logger)
    {
        _clientFactory = clientFactory;
        _cacheService = cacheService;
        _logger = logger;
        InstanceName = instanceName;
        Options = options.Get(InstanceName);
    }

    public LidarrInstanceOptions Options { get; init; }

    public override Task<IEnumerable<SearchItem>> FetchAllItemsAsync() =>
        FetchAllItemsAsync(CancellationToken.None);

    public async Task<IEnumerable<SearchItem>> FetchAllItemsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var client = _clientFactory.CreateClient("Lidarr");
        var artists = await ReadArrayAsync<Artist>(client, "artist", cancellationToken);
        _logger.LogInformation("Fetched {Count} artists from Lidarr.", artists.Length);

        // Only hand the caller a complete candidate snapshot. A failed artist request
        // must never replace a previously successful catalogue with a partial one.
        var items = new List<SearchItem>();
        var seen = new HashSet<int>();
        foreach (var artist in artists)
        {
            if (artist is not { Id: > 0 } || !seen.Add(artist.Id))
                throw new InvalidDataException("Invalid or duplicate Lidarr artist ID.");

            var albums = await ReadArrayAsync<Album>(client, $"album?artistId={artist.Id}", cancellationToken);
            foreach (var album in albums)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var artistName = album?.Artist?.ArtistName;
                var title = album?.Title;
                if (string.IsNullOrWhiteSpace(artistName) || string.IsNullOrWhiteSpace(title))
                    throw new InvalidDataException($"Missing Lidarr artist name or album title for artist ID {artist.Id}.");

                var externalId = $"{artistName} {title}".GetLidarrTitleForExternalId();
                items.Add(new SearchItem(artist.Id, externalId, title, title, null, MediaType,
                    aliases: null, expectedAuthor: artistName));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        _logger.LogInformation("Fetched {Count} albums from Lidarr.", items.Count);
        return items;
    }

    private async Task<T[]> ReadArrayAsync<T>(HttpClient client, string resource, CancellationToken cancellationToken)
    {
        // With ResponseHeadersRead the normal HttpClient timeout ends at the headers.
        // Apply the same deadline to the body, independently for each request.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(client.Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Options.Host.TrimEnd('/')}/api/v1/{resource}");
            request.Headers.Add("X-Api-Key", Options.ApiKey);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("Unexpected Lidarr response.", null, response.StatusCode);

            return await response.Content.ReadFromJsonAsync<T[]>(deadline.Token)
                ?? throw new InvalidDataException("Null Lidarr response.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            // The background service logs exceptions. Do not retain request URLs or response contents.
            var status = ex.StatusCode is { } code ? $" (HTTP {(int)code})" : "";
            throw new HttpRequestException($"Lidarr {resource} request failed{status}.", null, ex.StatusCode);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"Lidarr {resource} request failed ({ex.GetType().Name}).");
        }
    }

    // An external ID here is a normalized search phrase, not a Lidarr record ID.
    // Unknown phrases fall through to the regular search until the next scheduled sync.
    public override Task<SearchItem?> FetchItemByExternalIdAsync(string externalId) =>
        Task.FromResult(_cacheService.GetSearchItemByExternalId(MediaType, externalId));

    public override Task<SearchItem?> FetchItemByTitleAsync(string title) =>
        Task.FromResult(_cacheService.SearchItemByTitle(MediaType, title));
}
