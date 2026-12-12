using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Xunit;

namespace Bloop.Client.Tests;

public class CollectionMergingTests
{
    private sealed class Item(string key)
    {
        public string Key { get; } = key;

        public string? Text { get; set; }
    }

    private readonly ObservableCollection<Item> _items = [];
    private readonly List<NotifyCollectionChangedAction> _changes = [];

    private void Merge(params string[] wanted) => _items.MergeFrom(
        wanted.Select(w => w.Split(':')), i => i.Key, s => s[0],
        s => new Item(s[0]) { Text = s.ElementAtOrDefault(1) }, (i, s) => i.Text = s.ElementAtOrDefault(1));

    private void Start(params string[] keys)
    {
        foreach (var key in keys)
            _items.Add(new Item(key));
        _items.CollectionChanged += (_, e) => _changes.Add(e.Action);
    }

    private string Shown => string.Join("", _items.Select(i => i.Key));

    [Fact]
    public void NothingDifferent_NothingChanges()
    {
        Start("a", "b", "c");

        Merge("a", "b", "c");

        Assert.Empty(_changes);
    }

    [Fact]
    public void Items_AreKeptAndBroughtUpToDate()
    {
        Start("a", "b");
        var kept = _items.ToList();

        Merge("b:new", "c:newer", "a:old");

        Assert.Equal("bca", Shown);
        Assert.Same(kept[1], _items[0]);
        Assert.Same(kept[0], _items[2]);
        Assert.Equal(["new", "newer", "old"], _items.Select(i => i.Text));
    }

    [Theory]
    [InlineData("bcdea")]
    [InlineData("eabcd")]
    [InlineData("bacde")]
    [InlineData("acdeb")]
    public void AnItemThatHasMoved_IsMovedOnce(string order)
    {
        Start("a", "b", "c", "d", "e");

        Merge([.. order.Select(c => c.ToString())]);

        Assert.Equal(order, Shown);
        Assert.Equal([NotifyCollectionChangedAction.Move], _changes);
    }

    [Fact]
    public void AnyChange_EndsWithWhatTheSourcesSay()
    {
        var random = new Random(7);
        const string keys = "abcdefghij";
        Start("a", "b", "c", "d", "e");

        for (var round = 0; round < 500; round++)
        {
            var wanted = new string(keys.Where(_ => random.Next(3) > 0).OrderBy(_ => random.Next()).ToArray());

            Merge([.. wanted.Select(c => c.ToString())]);

            Assert.Equal(wanted, Shown);
        }
    }

    [Fact]
    public void ASourceGivenTwice_IsShownOnce_AndADuplicateItemIsRemoved()
    {
        Start("a", "a", "b");

        Merge("a", "b", "a");

        Assert.Equal("ab", Shown);
    }
}
