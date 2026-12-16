using Microsoft.Maui.Controls.Shapes;
using Path = Microsoft.Maui.Controls.Shapes.Path;

namespace Bloop.Client.Maui;

public sealed class ReorderedEventArgs(int from, int to) : EventArgs
{
    public int From { get; } = from;

    public int To { get; } = to;
}

// A column of rows that can be put in another order by dragging a ReorderGrip in one of
// them. The rows only move aside while one is dragged; whoever listens to Reordered moves
// what they are drawn from. Inside a ScrollView, holding a row near the edge scrolls.
public sealed class ReorderStack : VerticalStackLayout
{
    private const double EdgeSize = 56;
    private const double ScrollStep = 5;
    private const uint MoveAsideMs = 140;

    private View? _row;
    private List<View> _rows = [];
    private int _from;
    private int _to;
    private double _moved;
    private double _scrollStart;
    private ScrollView? _scroll;
    private IDispatcherTimer? _scrolling;

    // A row has been picked up, and none of the rows should change until DragEnded.
    public event EventHandler? DragStarted;

    public event EventHandler<ReorderedEventArgs>? Reordered;

    // Comes after Reordered, and also when a row is put back where it was.
    public event EventHandler? DragEnded;

    public bool IsDragging => _row != null;

    internal void Begin(View row)
    {
        if (_row != null)
            End(keep: false);

        _rows = [.. Children.OfType<View>()];
        _from = _to = _rows.IndexOf(row);
        if (_from < 0)
            return;

        _row = row;
        _moved = 0;
        _scroll = Ancestor<ScrollView>(this);
        _scrollStart = _scroll?.ScrollY ?? 0;
        row.ZIndex = 1;
        row.Opacity = 0.9;
        DragStarted?.Invoke(this, EventArgs.Empty);
    }

    // Moved is how far the finger has gone since the row was picked up.
    internal void MoveTo(double moved)
    {
        if (_row == null)
            return;

        _moved = moved;
        Follow();
        ScrollAtEdge();
    }

    internal void End(bool keep)
    {
        if (_row is not { } row)
            return;

        StopScrolling();
        foreach (var other in _rows)
        {
            other.CancelAnimations();
            other.TranslationY = 0;
        }

        row.ZIndex = 0;
        row.Opacity = 1;
        _row = null;
        _rows = [];
        _scroll = null;

        if (keep && _to != _from)
            Reordered?.Invoke(this, new ReorderedEventArgs(_from, _to));
        DragEnded?.Invoke(this, EventArgs.Empty);
    }

    private void Follow()
    {
        var row = _row!;
        var scrolled = (_scroll?.ScrollY ?? 0) - _scrollStart;
        var last = _rows[^1];
        var offset = Math.Clamp(_moved + scrolled, -row.Y + _rows[0].Y, last.Y + last.Height - row.Height - row.Y);
        row.TranslationY = offset;

        var top = row.Y + offset;
        var bottom = top + row.Height;
        var to = _from
            - _rows.Take(_from).Count(other => top < Middle(other))
            + _rows.Skip(_from + 1).Count(other => bottom > Middle(other));
        if (to == _to)
            return;

        _to = to;
        for (var i = 0; i < _rows.Count; i++)
        {
            if (i == _from)
                continue;

            var aside = i < _from && i >= _to ? row.Height + Spacing
                : i > _from && i <= _to ? -row.Height - Spacing
                : 0;
            _rows[i].CancelAnimations();
            _ = _rows[i].TranslateToAsync(0, aside, MoveAsideMs, Easing.CubicOut);
        }
    }

    private static double Middle(View row) => row.Y + row.Height / 2;

    private void ScrollAtEdge()
    {
        if (ScrollDirection() == 0)
        {
            StopScrolling();
            return;
        }

        if (_scrolling != null)
            return;

        _scrolling = Dispatcher.CreateTimer();
        _scrolling.Interval = TimeSpan.FromMilliseconds(16);
        _scrolling.Tick += OnScrollTick;
        _scrolling.Start();
    }

    private void OnScrollTick(object? sender, EventArgs e)
    {
        var direction = _row == null ? 0 : ScrollDirection();
        if (direction == 0)
        {
            StopScrolling();
            return;
        }

        var furthest = Math.Max(0, _scroll!.ContentSize.Height - _scroll.Height);
        var target = Math.Clamp(_scroll.ScrollY + direction * ScrollStep, 0, furthest);
        _ = _scroll.ScrollToAsync(_scroll.ScrollX, target, animated: false);
        Follow();
    }

    // -1 or 1 while the row is held near the top or bottom of what is showing.
    private int ScrollDirection()
    {
        if (_scroll == null || _row == null || _scroll.Height <= 0)
            return 0;

        var top = OffsetIn(_scroll) + _row.Y + _row.TranslationY - _scroll.ScrollY;
        var bottom = top + _row.Height;
        var furthest = _scroll.ContentSize.Height - _scroll.Height;

        return top < EdgeSize / 2 && _moved < 0 && _scroll.ScrollY > 0.5 ? -1
            : bottom > _scroll.Height - EdgeSize / 2 && _moved > 0 && _scroll.ScrollY < furthest - 0.5 ? 1
            : 0;
    }

    private double OffsetIn(ScrollView scroll)
    {
        var offset = 0d;
        for (Element? element = this; element != null && element != scroll; element = element.Parent)
        {
            if (element is VisualElement visual)
                offset += visual.Y;
        }

        return offset;
    }

    private void StopScrolling()
    {
        if (_scrolling == null)
            return;

        _scrolling.Stop();
        _scrolling.Tick -= OnScrollTick;
        _scrolling = null;
    }

    internal static T? Ancestor<T>(Element element)
        where T : Element
    {
        for (var parent = element.Parent; parent != null; parent = parent.Parent)
        {
            if (parent is T found)
                return found;
        }

        return null;
    }
}

// The handle a row of a ReorderStack is dragged by.
public sealed class ReorderGrip : ContentView
{
    public static readonly BindableProperty DescriptionProperty = BindableProperty.Create(
        nameof(Description), typeof(string), typeof(ReorderGrip),
        propertyChanged: (view, _, value) => SemanticProperties.SetDescription(view, (string?)value));

    private readonly Path _path = new()
    {
        Data = (Geometry)new PathGeometryConverter().ConvertFromInvariantString(
            "M9 4a2 2 0 1 1 0 4 2 2 0 0 1 0-4zm6 0a2 2 0 1 1 0 4 2 2 0 0 1 0-4zM9 10a2 2 0 1 1 0 4 2 2 0 0 1 0-4zm6 0a2 2 0 1 1 0 4 2 2 0 0 1 0-4zM9 16a2 2 0 1 1 0 4 2 2 0 0 1 0-4zm6 0a2 2 0 1 1 0 4 2 2 0 0 1 0-4z")!,
        Aspect = Stretch.Uniform,
        WidthRequest = 18,
        HeightRequest = 18,
        HorizontalOptions = LayoutOptions.Center,
        VerticalOptions = LayoutOptions.Center,
        InputTransparent = true,
    };

    public ReorderGrip()
    {
        WidthRequest = 44;
        BackgroundColor = Colors.Transparent;
        _path.SetAppTheme<Brush>(Shape.FillProperty, new SolidColorBrush(Color.FromArgb("#9AA1AC")), new SolidColorBrush(Color.FromArgb("#6B7280")));
        Content = _path;

        var drag = new PanGestureRecognizer();
        drag.PanUpdated += OnDragged;
        GestureRecognizers.Add(drag);
    }

    public string? Description
    {
        get => (string?)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    private void OnDragged(object? sender, PanUpdatedEventArgs e)
    {
        if (ReorderStack.Ancestor<ReorderStack>(this) is not { } stack)
            return;

        switch (e.StatusType)
        {
            case GestureStatus.Started when RowIn(stack) is { } row:
                stack.Begin(row);
                break;
            case GestureStatus.Running:
                stack.MoveTo(e.TotalY);
                break;
            case GestureStatus.Completed:
                stack.End(keep: true);
                break;
            case GestureStatus.Canceled:
                stack.End(keep: false);
                break;
        }
    }

    private View? RowIn(ReorderStack stack)
    {
        Element element = this;
        while (element.Parent is { } parent && parent != stack)
            element = parent;

        return element as View;
    }
}
