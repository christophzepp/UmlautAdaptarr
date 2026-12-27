using UmlautAdaptarr.Models;
using UmlautAdaptarr.Services.Factory;

namespace UmlautAdaptarr.Services;

public class ArrSyncBackgroundService(
    ArrApplicationFactory arrApplicationFactory,
    CacheService cacheService,
    ILogger<ArrSyncBackgroundService> logger)
    : BackgroundService
{
    public ArrApplicationFactory ArrApplicationFactory { get; } = arrApplicationFactory;

    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private DateTimeOffset _nextLidarrSync;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("ArrSyncBackgroundService is starting.");
        var lastRunSuccess = true;

        while (!stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("ArrSyncBackgroundService is running.");
            var syncSuccess = await FetchAndUpdateDataAsync(stoppingToken, scheduled: true);
            logger.LogInformation("ArrSyncBackgroundService has completed an iteration.");

            if (syncSuccess)
            {
                lastRunSuccess = true;
                await Task.Delay(TimeSpan.FromHours(12), stoppingToken);
            }
            else
            {
                if (lastRunSuccess)
                {
                    lastRunSuccess = false;
                    logger.LogInformation(
                        "ArrSyncBackgroundService is trying again in 2 minutes because not all syncs were successful.");
                    await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
                }
                else
                {
                    logger.LogInformation(
                        "ArrSyncBackgroundService is trying again in one hour only because not all syncs were successful twice in a row.");
                    await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
                }
            }
        }

        logger.LogInformation("ArrSyncBackgroundService is stopping.");
    }

    internal async Task<bool> FetchAndUpdateDataAsync(CancellationToken stoppingToken, bool scheduled = false)
    {
        if (!await _syncGate.WaitAsync(0, stoppingToken))
            return false;

        try
        {
            var success = true;
            if (ArrApplicationFactory.SonarrInstances.Any())
                success &= await FetchItemsFromSonarrAsync();
            if (ArrApplicationFactory.ReadarrInstances.Any())
                success &= await FetchItemsFromReadarrAsync();
            // An unrelated retry should not scan a healthy music library again.
            if (ArrApplicationFactory.LidarrInstances.Any() &&
                (!scheduled || DateTimeOffset.UtcNow >= _nextLidarrSync))
            {
                var refreshed = await FetchItemsFromLidarrAsync(stoppingToken);
                if (refreshed)
                    _nextLidarrSync = DateTimeOffset.UtcNow.AddHours(12);
                success &= refreshed;
            }

            return success;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<bool> FetchItemsFromSonarrAsync()
    {
        try
        {
            var items = new List<SearchItem>();

            foreach (var sonarrClient in ArrApplicationFactory.SonarrInstances)
            {
                var result = await sonarrClient.FetchAllItemsAsync();
                items = items.Union(result).ToList();
            }


            UpdateSearchItems(items);
            return items?.Any() ?? false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An error occurred while updating search item from Sonarr.");
        }

        return false;
    }

    private async Task<bool> FetchItemsFromLidarrAsync(CancellationToken stoppingToken)
    {
        try
        {
            var items = new List<SearchItem>();
            foreach (var client in ArrApplicationFactory.LidarrInstances)
            {
                var before = items.Count;
                items.AddRange(await client.FetchAllItemsAsync(stoppingToken));
                if (items.Count == before)
                    throw new InvalidDataException("Empty Lidarr catalogue.");
            }

            stoppingToken.ThrowIfCancellationRequested();
            var counts = cacheService.ReplaceAudioIndex(items);
            logger.LogInformation(
                "Lidarr catalogue published: {Albums} albums, {Keys} keys, {Variants} variants.",
                items.Count, counts.Items, counts.Variants);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogError("Lidarr refresh failed ({Error}). Previous index retained.", ex.GetType().Name);
            return false;
        }
    }

    private async Task<bool> FetchItemsFromReadarrAsync()
    {
        try
        {
            var items = new List<SearchItem>();

            foreach (var readarrClient in ArrApplicationFactory.ReadarrInstances)
            {
                var result = await readarrClient.FetchAllItemsAsync();
                items = items.Union(result).ToList();
            }

            UpdateSearchItems(items);
            return items?.Any() ?? false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An error occurred while updating search item from Readarr.");
        }

        return false;
    }

    private void UpdateSearchItems(IEnumerable<SearchItem>? searchItems)
    {
        foreach (var searchItem in searchItems ?? [])
            try
            {
                cacheService.CacheSearchItem(searchItem);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, $"An error occurred while caching search item with ID {searchItem.ArrId}.");
            }
    }
}