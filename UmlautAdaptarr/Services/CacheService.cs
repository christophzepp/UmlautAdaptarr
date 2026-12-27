using Microsoft.Extensions.Caching.Memory;
using UmlautAdaptarr.Models;
using UmlautAdaptarr.Utilities;

namespace UmlautAdaptarr.Services
{
	public partial class CacheService(IMemoryCache cache)
    {
        private readonly Dictionary<string, HashSet<string>> VariationIndex = [];
        private readonly AuthorTitleIndex _books = new();
        private AuthorTitleIndex _audio = new();
        private const int VARIATION_LOOKUP_CACHE_LENGTH = 5;
		private const string TitleRenamePrefix = "title_rename_";
		private static readonly TimeSpan TitleRenameCacheDuration = TimeSpan.FromHours(12);

        public (int Items, int Variants) ReplaceAudioIndex(IEnumerable<SearchItem> items)
        {
            // Build off to the side. If enumeration or normalization fails,
            // readers keep using the previous complete catalogue.
            var next = new AuthorTitleIndex();
            foreach (var item in items)
            {
                if (item.MediaType != "audio")
                    throw new ArgumentException("Expected only audio items.", nameof(items));

                next.Upsert(item);
            }

            if (next.Count == 0)
                throw new InvalidDataException("No usable Lidarr keys.");

            var counts = (next.Count, next.VariantCount);
            Volatile.Write(ref _audio, next);
            return counts;
        }

        public void CacheSearchItem(SearchItem item)
        {
            // A late per-request write must never resurrect a removed album.
            // ReplaceAudioIndex is the sole writer for both audio lookups.
            var prefix = item.MediaType;
            if (prefix == "audio")
                return;

            if (prefix == "book")
            {
                lock (_books)
                    _books.Upsert(item);
                return;
            }

            var cacheKey = $"{prefix}_extid_{item.ExternalId}";
            cache.Set(cacheKey, item);
            var normalizedTitle = item.Title.RemoveAccentButKeepGermanUmlauts().ToLower();

            cache.Set($"{prefix}_title_{normalizedTitle}", item);

            foreach (var variation in item.TitleMatchVariations)
            {
                var normalizedVariation = variation.RemoveAccentButKeepGermanUmlauts().ToLower();
                cacheKey = $"{prefix}_var_{normalizedVariation}";
                cache.Set(cacheKey, item);

                // Indexing by prefix
                var indexPrefix = normalizedVariation[..Math.Min(VARIATION_LOOKUP_CACHE_LENGTH, normalizedVariation.Length)];
                lock (VariationIndex)
                {
                    if (!VariationIndex.TryGetValue(indexPrefix, out var keys))
                        VariationIndex[indexPrefix] = keys = [];
                    keys.Add(cacheKey);
                }
            }
        }

        public SearchItem? SearchItemByTitle(string mediaType, string title)
        {
            var normalizedTitle = title.RemoveAccentButKeepGermanUmlauts().ToLower();

            if (mediaType == "audio")
                return Volatile.Read(ref _audio).Find(normalizedTitle.NormalizeForComparison());

            if (mediaType == "book")
            {
                lock (_books)
                    return _books.Find(normalizedTitle.NormalizeForComparison());
            }

            // Use the first few characters of the normalized title for cache prefix search
            var cacheSearchPrefix = normalizedTitle[..Math.Min(VARIATION_LOOKUP_CACHE_LENGTH, normalizedTitle.Length)];

            SearchItem? bestSearchItemMatch = null;
            var bestVariationMatchLength = 0;
            HashSet<string> checkedSearchItems = [];

            string[]? cacheKeys;
            lock (VariationIndex)
                cacheKeys = VariationIndex.GetValueOrDefault(cacheSearchPrefix)?.ToArray();

            if (cacheKeys != null)
            {
                foreach (var cacheKey in cacheKeys)
                {
                    if (cache.TryGetValue(cacheKey, out SearchItem? item))
                    {
                        if (item == null || item.MediaType != mediaType)
                        {
                            continue;
                        }

                        var searchItemIdentifier = $"{item.MediaType}_{item.ExternalId}";

                        if (checkedSearchItems.Contains(searchItemIdentifier))
                        {
                            continue;
                        }
                        else
                        {
                            checkedSearchItems.Add(searchItemIdentifier);
                        }

                        // After finding a potential item, compare normalizedTitle with each German title variation
                        foreach (var variation in item.TitleMatchVariations ?? [])
                        {
                            var normalizedVariation = variation.RemoveAccentButKeepGermanUmlauts().ToLower();
                            if (normalizedTitle.StartsWith(variation, StringComparison.OrdinalIgnoreCase))
                            {
                                // If we find a variation match that is "longer" then most likely that one is correct and the earlier match was wrong (if it was from another searchItem)
                                if (variation.Length > bestVariationMatchLength)
                                {
                                    bestSearchItemMatch = item;
                                    bestVariationMatchLength = variation.Length;
                                }
                            }
                        }
                    }
                }
            }

            return bestSearchItemMatch;
        }

        public SearchItem? GetSearchItemByExternalId(string mediaType, string externalId)
        {
            if (mediaType == "audio")
                return Volatile.Read(ref _audio).ById(externalId);

            if (mediaType == "book")
            {
                lock (_books)
                    return _books.ById(externalId);
            }

            if (cache.TryGetValue($"{mediaType}_extid_{externalId}", out SearchItem? item))
            {
                return item;
            }
            return null;
        }

        public SearchItem? GetSearchItemByTitle(string mediaType, string title)
        {
            if (mediaType == "audio")
            {
                var snapshot = Volatile.Read(ref _audio);
                return snapshot.ById(title.GetLidarrTitleForExternalId())
                    ?? snapshot.Find(title.NormalizeForComparison());
            }

            var normalizedTitle = title.RemoveAccentButKeepGermanUmlauts().ToLower();
            cache.TryGetValue($"{mediaType}_var_{normalizedTitle}", out SearchItem? item);
            if (item == null)
            {
                cache.TryGetValue($"{mediaType}_title_{normalizedTitle}", out item);
            }
            return item;
        }

		public void CacheTitleRename(string changedTitle, string originalTitle)
		{
			if (string.IsNullOrWhiteSpace(changedTitle) || string.IsNullOrWhiteSpace(originalTitle))
				return;

			var key = $"{TitleRenamePrefix}{changedTitle.Trim().ToLowerInvariant()}";
			cache.Set(key, originalTitle, TitleRenameCacheDuration);

			// If title contains ":" also add it as "-" for arr/sabnzbd compatibility
			if (changedTitle.Contains(':'))
			{
				var altKey = $"{TitleRenamePrefix}{changedTitle.Replace(':', '-').Trim().ToLowerInvariant()}";
				cache.Set(altKey, originalTitle, TitleRenameCacheDuration);
			}
		}

		public string? GetOriginalTitleFromRenamed(string changedTitle)
		{
			var key = $"{TitleRenamePrefix}{changedTitle.Trim().ToLowerInvariant()}";
			return cache.TryGetValue(key, out string? originalTitle) ? originalTitle : null;
		}
	}
}
