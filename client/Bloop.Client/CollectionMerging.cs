using System.Collections.ObjectModel;

namespace Bloop.Client;

public static class CollectionMerging
{
    // Makes the collection hold what the sources say, in their order, keeping the items it
    // already has for them. A list on show then changes only where the sources differ from
    // it, and neither flickers nor loses its place.
    public static void MergeFrom<TItem, TSource, TKey>(
        this ObservableCollection<TItem> items,
        IEnumerable<TSource> sources,
        Func<TItem, TKey> itemKey,
        Func<TSource, TKey> sourceKey,
        Func<TSource, TItem> create,
        Action<TItem, TSource> update)
        where TKey : notnull
    {
        var wanted = sources.DistinctBy(sourceKey).ToList();
        var places = wanted.Select((source, place) => (Key: sourceKey(source), place)).ToDictionary(s => s.Key, s => s.place);

        var kept = new HashSet<TKey>();
        for (var index = 0; index < items.Count;)
        {
            var key = itemKey(items[index]);
            if (places.ContainsKey(key) && kept.Add(key))
                index++;
            else
                items.RemoveAt(index);
        }

        for (var place = 0; place < wanted.Count; place++)
        {
            var source = wanted[place];
            var at = IndexOf(sourceKey(source), place);

            if (at < 0)
            {
                items.Insert(place, create(source));
                continue;
            }

            // An item that has gone down the list is moved once, rather than moving up
            // everything it has passed.
            if (at == place + 1)
                items.Move(place, Math.Min(places[itemKey(items[place])], items.Count - 1));
            else if (at != place)
                items.Move(at, place);

            update(items[place], source);
        }

        int IndexOf(TKey key, int from)
        {
            for (var index = from; index < items.Count; index++)
            {
                if (itemKey(items[index]).Equals(key))
                    return index;
            }

            return -1;
        }
    }
}
