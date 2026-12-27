using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UmlautAdaptarr.Interfaces;
using UmlautAdaptarr.Options;
using UmlautAdaptarr.Options.ArrOptions.InstanceOptions;
using UmlautAdaptarr.Providers;
using UmlautAdaptarr.Services;
using UmlautAdaptarr.Services.Factory;
using UmlautAdaptarr.Utilities;

// All HTTP responses are generated in memory. No running Arr services are required.
using var http = new Fixture();
using var memory = new MemoryCache(new MemoryCacheOptions());
var cache = new CacheService(memory);
var music = new LidarrClient("music", http, cache, memory,
    Settings<LidarrInstanceOptions>("music"), NullLogger<LidarrClient>.Instance);
var books = new ReadarrClient("books", http, cache, memory,
    Settings<ReadarrInstanceOptions>("books"), NullLogger<ReadarrClient>.Instance);
var musicOnly = Factory(music);
var lookup = new SearchItemLookupService(cache, musicOnly);
using var sync = new ArrSyncBackgroundService(musicOnly, cache, NullLogger<ArrSyncBackgroundService>.Instance);
using var bookSync = new ArrSyncBackgroundService(Factory(books), cache, NullLogger<ArrSyncBackgroundService>.Instance);
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = deadline.Token;

var oldId = "Müller Grüne Träume".GetLidarrTitleForExternalId();
var newId = "Müller Früher Morgen".GetLidarrTitleForExternalId();
for (int pass = 1; pass <= 3; pass++)
{
    Check(await sync.FetchAndUpdateDataAsync(token), "Lidarr-only sync failed");
    Check(http.Requests == pass * 4, "Expected one artist list and one request per artist, including empty ones");
    Check(cache.GetSearchItemByExternalId("audio", oldId)?.ArrId == 1, "Missing external ID");
    Check(cache.SearchItemByTitle("audio", "Mueller.Gruene.Traeume.FLAC")?.Title == "Grüne Träume",
        "Missing umlaut variant");
}
int afterRefresh = http.Requests;
Check(await sync.FetchAndUpdateDataAsync(token, scheduled: true) && http.Requests == afterRefresh,
    "Retry reloaded a recently successful catalogue");
Check(memory.Count == 0, "Lidarr left entries in the shared response cache");

var matching = new TitleMatchingService(cache, NullLogger<TitleMatchingService>.Instance,
    Options.Create(new GlobalOptions()));
const string feed = """
    <rss><channel>
      <item><category>3000</category><title>Mueller.Gruene.Traeume.FLAC</title></item>
      <item><category>3000</category><title>Unrelated.Release</title></item>
    </channel></rss>
    """;
var titles = XDocument.Parse(matching.RenameTitlesInContent(feed, null))
    .Descendants("title").Select(t => t.Value).ToArray();
Check(titles[0] == "Müller - Grüne Träume-[FLAC]" && titles[1] == "Unrelated.Release", "RSS title rewrite failed");

var items = (await music.FetchAllItemsAsync(token)).ToList();
var stats = cache.ReplaceAudioIndex(items);
Check(stats.Items == 2 && stats.Variants > 0, "Unexpected initial index size");
Check(cache.ReplaceAudioIndex(items.Concat(items)) == stats, "Duplicated releases enlarged the index");

http.NewEdition = true;
foreach (var failure in new[] { "http", "partial", "truncated", "invalid", "empty", "noAlbums" })
{
    http.Failure = failure;
    Check(!await sync.FetchAndUpdateDataAsync(token), $"Accepted {failure} response");
    Check(cache.GetSearchItemByExternalId("audio", oldId) != null &&
          cache.GetSearchItemByExternalId("audio", newId) == null, $"Published partial index on {failure}");
}
http.Failure = null;
try
{
    await sync.FetchAndUpdateDataAsync(new CancellationToken(canceled: true));
    throw new InvalidOperationException("Caller cancellation was swallowed");
}
catch (OperationCanceledException)
{
    Check(cache.GetSearchItemByExternalId("audio", oldId) != null, "Lost index on cancellation");
}

// Hold the second artist while the first artist already has a new release.
http.Pause = true;
var refresh = sync.FetchAndUpdateDataAsync(token);
await http.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
try
{
    int before = http.Requests;
    Check(!await sync.FetchAndUpdateDataAsync(token).WaitAsync(TimeSpan.FromSeconds(5)),
        "Ran two refreshes concurrently");
    await Parallel.ForEachAsync(Enumerable.Range(1, 64), token, async (i, _) =>
    {
        Check(await lookup.GetOrFetchSearchItemByExternalId("audio", oldId) != null, "Lost previous index");
        Check(await lookup.GetOrFetchSearchItemByExternalId("audio", newId) == null, "Leaked partial index");
        Check(await lookup.GetOrFetchSearchItemByExternalId("audio", $"unknown{i}") == null, "Unexpected match");
    });
    Check(http.Requests == before, "A query miss triggered catalog traffic");
}
finally
{
    http.Resume.TrySetResult();
}
Check(await refresh, "Replacement sync failed");
Check(cache.GetSearchItemByExternalId("audio", oldId) == null &&
      cache.SearchItemByTitle("audio", "Mueller.Gruene.Traeume") == null &&
      cache.GetSearchItemByExternalId("audio", newId)?.Title == "Früher Morgen", "Stale or missing release");

int previous = http.Requests;
Check(await bookSync.FetchAndUpdateDataAsync(token), "Readarr-only sync returned failure");
Check(http.Requests == previous + 2 && cache.SearchItemByTitle("book", "Lea Sommer Nordlicht") != null,
    "Unexpected Readarr-only requests or book lookup");
Check(cache.GetSearchItemByExternalId("audio", newId) != null, "Unrelated sync discarded the audio index");
Console.WriteLine("Catalog checks passed");

if (args.Contains("--large") || args.Contains("--stdin"))
{
    // For --stdin supply an object mapping numeric artist IDs to arrays of
    // { "title": "...", "artist": { "artistName": "..." } }. Only print totals.
    int artists = 3000, releases = 75000;
    if (args.Contains("--stdin"))
    {
        try
        {
            http.Input = await JsonSerializer.DeserializeAsync<Dictionary<int, JsonElement>>(
                Console.OpenStandardInput(), cancellationToken: token) ?? throw new InvalidDataException();
            artists = http.Input.Count;
            releases = http.Input.Values.Sum(v => v.GetArrayLength());
            Check(artists > 0 && releases > 0, "Empty input");
        }
        catch (Exception)
        {
            throw new InvalidDataException("Expected a JSON object mapping artist IDs to album arrays");
        }
    }
    else http.Large = true;

    (int Items, int Variants)? baseline = null;
    for (int pass = 1; pass <= 3; pass++)
    {
        try
        {
            int before = http.Requests;
            var incoming = await music.FetchAllItemsAsync(token);
            Check(http.Requests - before == artists + 1 && incoming.Count() == releases, "Incomplete import");
            var counts = cache.ReplaceAudioIndex(incoming);
            baseline ??= counts;
            Check(counts.Items > 0 && counts == baseline.Value, "Large catalog changed size");
            if (http.Large) Check(counts.Items == releases, "Lost synthetic releases");
            Console.WriteLine($"Pass {pass}: {artists} artists, {releases} releases, {counts.Items} keys, " +
                              $"{counts.Variants} variants, {GC.GetTotalMemory(true) / 1048576} MiB managed after GC");
        }
        catch (Exception ex) when (http.Input != null)
        {
            throw new InvalidDataException($"Catalog replay failed on pass {pass} ({ex.GetType().Name})");
        }
    }
}

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
}

static ArrApplicationFactory Factory(IArrApplication client) =>
    new(new Dictionary<string, IArrApplication> { ["fixture"] = client }, NullLogger<ArrApplicationFactory>.Instance);

static IOptionsMonitor<T> Settings<T>(string name) where T : GlobalInstanceOptions, new() =>
    new FixedOptions<T>(new T { Name = name, Host = $"https://{name}.invalid", Enabled = true, ApiKey = "fixture" });

sealed class FixedOptions<T>(T value) : IOptionsMonitor<T> where T : class
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

sealed class Fixture : HttpMessageHandler, IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
    public int Requests;
    public string? Failure;
    public Dictionary<int, JsonElement>? Input;
    public bool NewEdition, Pause, Large;
    public readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Interlocked.Increment(ref Requests);
        var uri = request.RequestUri!;
        if (request.Method != HttpMethod.Get) throw new InvalidOperationException("Unexpected HTTP method");
        if (uri.Host == "music.invalid" && (uri.Query.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
            !request.Headers.Contains("X-Api-Key"))) throw new InvalidOperationException("Use header authentication");

        switch (uri.AbsolutePath)
        {
            case "/api/v1/author": return Json("""[{"id":7,"authorName":"Lea Sommer"}]""");
            case "/api/v1/book": return Json("""[{"title":"Nordlicht"}]""");
            case "/api/v1/artist":
                if (Failure == "empty") return Json("[]");
                if (Input != null) return Json(JsonSerializer.Serialize(Input.Keys.Select(id => new { id })));
                return Json(JsonSerializer.Serialize(Enumerable.Range(1, Large ? 3000 : 3).Select(id => new { id })));
            case "/api/v1/album":
                int id = int.Parse(uri.Query.Split("artistId=")[1].Split('&')[0]);
                if (Failure == "noAlbums") return Json("[]");
                if (Input != null) return Json(Input[id].GetRawText());
                if (Large)
                    return Json(JsonSerializer.Serialize(Enumerable.Range(1, 25).Select(n => new
                    {
                        artist = new { artistName = $"Künstler {id}" },
                        title = $"Höhe {n}", overview = new string('x', 2048)
                    })));
                if (id == 1) return Json(NewEdition
                    ? """[{"title":"Früher Morgen","artist":{"artistName":"Müller"}}]"""
                    : """[{"title":"Grüne Träume","artist":{"artistName":"Müller"}}]""");
                if (id == 3) return Json("[]");
                if (Pause)
                {
                    Paused.TrySetResult();
                    await Resume.Task.WaitAsync(token);
                }
                return Failure switch
                {
                    "http" => new HttpResponseMessage(HttpStatusCode.BadGateway),
                    "partial" => new HttpResponseMessage(HttpStatusCode.PartialContent),
                    "truncated" => Json("""[{"title":"Wolken","artist":{"artistName":"Echo"}}"""),
                    "invalid" => Json("""[{"title":"Wolken"}]"""),
                    _ => Json("""[{"title":"Wolken","artist":{"artistName":"Echo"}}]""")
                };
            default: throw new InvalidOperationException("Unexpected HTTP endpoint");
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
