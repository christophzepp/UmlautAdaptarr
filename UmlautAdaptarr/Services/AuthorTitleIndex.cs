using UmlautAdaptarr.Models;
using UmlautAdaptarr.Utilities;

namespace UmlautAdaptarr.Services;

// Keep both directions of the lookup together. A published Lidarr index is
// read-only. Readarr also supports individual updates under the caller's lock.
internal sealed class AuthorTitleIndex
{
    private readonly Dictionary<string, SearchItem> _items = [];
    private readonly Dictionary<string, Dictionary<string, string[]>> _byAuthor = [];

    public int Count => _items.Count;
    public int VariantCount => _byAuthor.Values.Sum(entries => entries.Values.Sum(titles => titles.Length));

    private static string[] Normalize(IEnumerable<string> variations) => variations
        .Select(value => value.NormalizeForComparison())
        .Where(value => value.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    public void Upsert(SearchItem item)
    {
        // The upstream ID is a normalized search phrase. Some titles using
        // only non-Latin characters normalize to an empty string.
        var id = item.ExternalId;
        if (string.IsNullOrWhiteSpace(id))
            return;

        var titles = Normalize(item.TitleMatchVariations);
        string[] authors = titles.Length == 0 ? [] : Normalize(item.AuthorMatchVariations);
        if (_items.TryGetValue(id, out var previous))
        {
            foreach (var oldName in Normalize(previous.AuthorMatchVariations))
            {
                if (authors.Contains(oldName) || !_byAuthor.TryGetValue(oldName, out var entries))
                    continue;

                entries.Remove(id);
                if (entries.Count == 0)
                    _byAuthor.Remove(oldName);
            }
        }

        _items[id] = item;
        foreach (var author in authors)
        {
            if (!_byAuthor.TryGetValue(author, out var entries))
                _byAuthor[author] = entries = [];

            // Share the normalized title variants across author spellings.
            entries[id] = titles;
        }
    }

    public SearchItem? ById(string id) => _items.GetValueOrDefault(id);

    public SearchItem? Find(string normalizedTitle)
    {
        foreach (var (author, entries) in _byAuthor)
        {
            if (!normalizedTitle.Contains(author, StringComparison.Ordinal))
                continue;

            // Preserve the original ordering by the first title variant's
            // length without sorting or allocating a list on every request.
            var bestLength = 0;
            SearchItem? best = null;
            foreach (var (id, titles) in entries)
            {
                if (titles[0].Length <= bestLength)
                    continue;

                foreach (var title in titles)
                {
                    if (!normalizedTitle.Contains(title, StringComparison.Ordinal))
                        continue;

                    best = _items[id];
                    bestLength = titles[0].Length;
                    break;
                }
            }

            if (best != null)
                return best;
        }

        return null;
    }
}
