using System.Windows.Input;
using Microsoft.Maui.Controls.Shapes;
using Path = Microsoft.Maui.Controls.Shapes.Path;

namespace Bloop.Client.Maui;

// One part of a SectionedPage: a view to show, or a command to run in its place.
public sealed class PageSection<TKey>
    where TKey : struct
{
    public required string Title { get; init; }

    public Geometry? Icon { get; init; }

    public TKey? Key { get; init; }

    public Func<View>? CreateView { get; init; }

    public ICommand? Command { get; init; }

    // Asked each time the list is drawn; a part without it always shows.
    public Func<bool>? IsShown { get; init; }

    // Asked each time the list is drawn. A part that is not available stays in the list,
    // greyed out, and cannot be opened or run.
    public Func<bool>? IsAvailable { get; init; }

    public bool IsDestructive { get; init; }

    // Draws a line above, to set what follows apart.
    public bool StartsGroup { get; init; }
}

// Settings in parts. Where there is room the parts are listed down the left with the chosen
// one beside them; on a narrow screen the list fills the page and a part opens as a page of
// its own. Shown inside a NavigationPage.
public class SectionedPage<TKey> : ContentPage
    where TKey : struct
{
    public const double WideFrom = 560;

    private const double ListWidth = 264;

    private const double UnavailableOpacity = 0.38;

    private readonly IReadOnlyList<PageSection<TKey>> _sections;
    private readonly Dictionary<TKey, View> _views = [];
    private readonly Dictionary<TKey, BoxView> _marks = [];
    private readonly List<Path> _chevrons = [];
    private readonly VerticalStackLayout _list = new() { Padding = new Thickness(10, 12), Spacing = 2 };
    private readonly ScrollView _listScroll;
    private readonly BoxView _edge = new() { WidthRequest = 0.5 };
    private readonly Label _heading = new() { Margin = new Thickness(32, 18, 32, 0) };
    private readonly ContentView _host = new();
    private readonly Grid _detail;
    private readonly Grid _root = new();
    private ContentPage? _sectionPage;
    private bool? _wide;
    private bool _leaving;
    private TKey? _selected;
    private string? _note;

    public SectionedPage(string title, IReadOnlyList<PageSection<TKey>> sections, string closeText)
    {
        Title = title;
        _sections = sections;
        _listScroll = new ScrollView { Content = _list };
        _edge.SetAppThemeColor(BoxView.ColorProperty, Color.FromArgb("#C6C6C8"), Color.FromArgb("#38383A"));
        _heading.SetDynamicResource(StyleProperty, "Heading");

        _detail = new Grid { RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star)] };
        _detail.Add(_heading);
        _detail.Add(_host, 0, 1);

        _root.Add(_listScroll);
        _root.Add(_edge, 1);
        _root.Add(_detail, 2);
        Content = _root;

        ToolbarItems.Add(new ToolbarItem { Text = closeText, Command = new Command(() => CloseRequested?.Invoke(this, EventArgs.Empty)) });
        Refresh();
    }

    // The part on show changed by the person's own doing.
    public event EventHandler? SelectedChanged;

    public event EventHandler? CloseRequested;

    public TKey? Selected => _selected;

    public bool IsWide => _wide == true;

    // A line above the list, such as why some of its parts are greyed out.
    public string? Note
    {
        get => _note;
        set
        {
            if (_note == value)
                return;

            _note = value;
            Refresh();
        }
    }

    // Shows a part, or the list of them where the list is a page of its own.
    public void Select(TKey? key)
    {
        if (key is { } wanted && !IsAvailable(wanted))
            key = null;

        if (Nullable.Equals(_selected, key))
            return;

        _selected = key;
        _ = ShowSelectedAsync();
    }

    // Draws the list again, after what decides which parts show has changed.
    public void Refresh()
    {
        _list.Clear();
        _marks.Clear();
        _chevrons.Clear();

        if (!string.IsNullOrEmpty(_note))
            _list.Add(NoteLabel(_note));

        var any = false;
        foreach (var section in _sections.Where(s => s.IsShown?.Invoke() != false))
        {
            if (section.StartsGroup && any)
                _list.Add(Separator());

            _list.Add(Row(section));
            any = true;
        }

        if (_selected is { } selected && !IsAvailable(selected))
            ChooseByPerson(null);

        Mark();
    }

    // Lets go of the parts' views, which are bound to what outlives the page.
    public void Release()
    {
        _host.Content = null;
        if (_sectionPage != null)
            _sectionPage.Content = null;

        foreach (var view in _views.Values)
            view.BindingContext = null;

        _views.Clear();
    }

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);

        if (width <= 0)
            return;

        var wide = width >= WideFrom;
        if (wide == _wide)
            return;

        _wide = wide;
        _root.ColumnDefinitions = wide
            ? [new ColumnDefinition(ListWidth), new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)]
            : [new ColumnDefinition(GridLength.Star), new ColumnDefinition(0), new ColumnDefinition(0)];
        _edge.IsVisible = _detail.IsVisible = wide;

        // Beside the list something is always on show.
        if (wide && _selected == null && FirstView() is { } first)
            ChooseByPerson(first);
        else
            _ = ShowSelectedAsync();
    }

    // Back from a part's own page, by its back button or a swipe, is back to the list.
    protected override void OnNavigatedTo(NavigatedToEventArgs args)
    {
        base.OnNavigatedTo(args);

        if (_sectionPage is not { } left || _leaving)
            return;

        left.Content = null;
        _sectionPage = null;
        ChooseByPerson(null);
    }

    private static bool CanBeUsed(PageSection<TKey> section) =>
        section.IsShown?.Invoke() != false && section.IsAvailable?.Invoke() != false;

    private bool IsAvailable(TKey key) =>
        _sections.Any(s => Nullable.Equals(s.Key, key) && s.CreateView != null && CanBeUsed(s));

    private TKey? FirstView() =>
        _sections.FirstOrDefault(s => s is { Key: not null, CreateView: not null } && CanBeUsed(s))?.Key;

    private void ChooseByPerson(TKey? key)
    {
        if (Nullable.Equals(_selected, key))
            return;

        _selected = key;
        _ = ShowSelectedAsync();
        SelectedChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ShowSelectedAsync()
    {
        Mark();

        var section = _selected is { } key ? _sections.First(s => Nullable.Equals(s.Key, key)) : null;
        var view = section != null ? ViewOf(section) : null;

        if (_sectionPage is { } open && (_wide == true || open.Content != view))
        {
            _sectionPage = null;
            open.Content = null;
            if (Navigation.NavigationStack.LastOrDefault() == open)
            {
                _leaving = true;
                try
                {
                    await Navigation.PopAsync(animated: _wide != true);
                }
                finally
                {
                    _leaving = false;
                }
            }
        }

        if (_wide == true)
        {
            _heading.Text = section?.Title;
            if (_host.Content != view)
                _host.Content = view;
        }
        else if (view != null && _sectionPage == null && _wide == false)
        {
            _host.Content = null;
            _sectionPage = new ContentPage { Title = section!.Title, Content = view };
            await Navigation.PushAsync(_sectionPage);
        }
    }

    private View ViewOf(PageSection<TKey> section)
    {
        var key = section.Key!.Value;
        if (!_views.TryGetValue(key, out var view))
            _views[key] = view = section.CreateView!();

        return view;
    }

    private void Mark()
    {
        foreach (var (key, mark) in _marks)
            mark.IsVisible = _wide == true && Nullable.Equals(_selected, key);

        // On a page of their own the parts open like the rows of a list.
        foreach (var chevron in _chevrons)
            chevron.IsVisible = _wide == false;
    }

    private Grid Row(PageSection<TKey> section)
    {
        var row = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 12,
            MinimumHeightRequest = 44,
            BackgroundColor = Colors.Transparent,
        };

        var available = section.IsAvailable?.Invoke() != false;
        var mark = new BoxView { CornerRadius = 8, Opacity = 0.16, IsVisible = false };
        mark.SetAppThemeColor(BoxView.ColorProperty, Color.FromArgb("#007AFF"), Color.FromArgb("#0A84FF"));
        Grid.SetColumnSpan(mark, 3);
        row.Add(mark);
        if (available && section is { Key: { } key, CreateView: not null })
        {
            _marks[key] = mark;

            var chevron = new Path
            {
                Data = (Geometry)new PathGeometryConverter().ConvertFromInvariantString("M8.6 16.6 10 18l6-6-6-6-1.4 1.4 4.6 4.6z")!,
                Aspect = Stretch.Uniform,
                WidthRequest = 18,
                HeightRequest = 18,
                VerticalOptions = LayoutOptions.Center,
                Margin = new Thickness(0, 0, 10, 0),
                Opacity = 0.35,
                IsVisible = false,
            };
            chevron.SetAppTheme<Brush>(Path.FillProperty, Colors.Black, Colors.White);
            _chevrons.Add(chevron);
            row.Add(chevron, 2);
        }

        var icon = new Path
        {
            Data = section.Icon,
            Aspect = Stretch.Uniform,
            WidthRequest = 20,
            HeightRequest = 20,
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        var label = new Label
        {
            Text = section.Title,
            FontSize = 16,
            LineBreakMode = LineBreakMode.TailTruncation,
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };

        if (section.IsDestructive)
        {
            icon.SetAppTheme<Brush>(Path.FillProperty, Color.FromArgb("#FF3B30"), Color.FromArgb("#FF453A"));
            label.SetAppThemeColor(Label.TextColorProperty, Color.FromArgb("#FF3B30"), Color.FromArgb("#FF453A"));
        }
        else
        {
            icon.SetAppTheme<Brush>(Path.FillProperty, Color.FromArgb("#3C3C43"), Color.FromArgb("#EBEBF5"));
        }

        row.Add(icon);
        row.Add(label, 1);

        if (!available)
        {
            icon.Opacity = label.Opacity = UnavailableOpacity;
            SemanticProperties.SetDescription(label, section.Title);
            return row;
        }

        var button = new Button
        {
            StyleClass = ["TapArea"],
            Command = section.Command ?? new Command(() => ChooseByPerson(section.Key)),
        };
        SemanticProperties.SetDescription(button, section.Title);
        Grid.SetColumnSpan(button, 3);
        row.Add(button);

        return row;
    }

    private static Label NoteLabel(string text)
    {
        var note = new Label { Text = text, Margin = new Thickness(12, 4, 12, 10) };
        note.SetDynamicResource(StyleProperty, "Caption");
        return note;
    }

    private static BoxView Separator()
    {
        var line = new BoxView { HeightRequest = 0.5, Margin = new Thickness(12, 8) };
        line.SetAppThemeColor(BoxView.ColorProperty, Color.FromArgb("#C6C6C8"), Color.FromArgb("#38383A"));
        return line;
    }
}
