using Microsoft.Maui.Controls.PlatformConfiguration;
using Microsoft.Maui.Controls.Shapes;
using iOSPage = Microsoft.Maui.Controls.PlatformConfiguration.iOSSpecific.Page;
using UIModalPresentationStyle = Microsoft.Maui.Controls.PlatformConfiguration.iOSSpecific.UIModalPresentationStyle;

namespace Bloop.Client.Maui;

public sealed record PictureCropTexts(string Title, string Hint, string Cancel, string Use, string Zoom);

// A picture behind a round opening: dragging moves it, two fingers or the slider enlarge
// it, and what shows in the circle is what is kept.
public sealed class PictureCropPage : ContentPage
{
    private const double Edge = 16;
    private const double LargestOpening = 420;

    private readonly TaskCompletionSource<PictureSelection?> _answer = new();
    private readonly AbsoluteLayout _stage = new() { BackgroundColor = Colors.Black, IsClippedToBounds = true };
    private readonly Image _picture;
    private readonly Microsoft.Maui.Controls.Shapes.Path _shade = new()
    {
        Fill = new SolidColorBrush(Color.FromRgba(0, 0, 0, 0.6)),
        Aspect = Stretch.None,
        InputTransparent = true,
    };
    private readonly Ellipse _ring = new()
    {
        Stroke = new SolidColorBrush(Color.FromRgba(255, 255, 255, 0.7)),
        StrokeThickness = 1,
        InputTransparent = true,
    };
    private readonly Slider? _zoom;
    private double _dragX;
    private double _dragY;
    private bool _settingZoom;

    public PictureCropPage(byte[] picture, int pixelWidth, int pixelHeight, PictureCropTexts texts, bool zoomSlider)
    {
        Framing = new PictureFraming(pixelWidth, pixelHeight);
        Title = texts.Title;
        BackgroundColor = Colors.Black;

        _picture = new Image
        {
            Source = ImageSource.FromStream(() => new MemoryStream(picture)),
            Aspect = Aspect.Fill,
            InputTransparent = true,
        };
        _stage.Add(_picture);
        _stage.Add(_shade);
        _stage.Add(_ring);
        _stage.SizeChanged += (_, _) => Arrange();

        var drag = new PanGestureRecognizer();
        drag.PanUpdated += OnDragged;
        var pinch = new PinchGestureRecognizer();
        pinch.PinchUpdated += OnPinched;
        _stage.GestureRecognizers.Add(drag);
        _stage.GestureRecognizers.Add(pinch);

        var heading = new Label
        {
            Text = texts.Title,
            TextColor = Colors.White,
            FontSize = 17,
            FontAttributes = FontAttributes.Bold,
            HorizontalOptions = LayoutOptions.Center,
            Margin = new Thickness(Edge, 14),
        };
        var hint = new Label
        {
            Text = texts.Hint,
            TextColor = Color.FromArgb("#AEAEB2"),
            FontSize = 13,
            HorizontalTextAlignment = TextAlignment.Center,
            Margin = new Thickness(Edge, 10, Edge, 0),
        };
        var cancel = new Button
        {
            Text = texts.Cancel,
            TextColor = Colors.White,
            BackgroundColor = Colors.Transparent,
            FontSize = 17,
            Padding = new Thickness(12, 0),
            MinimumHeightRequest = 44,
            HorizontalOptions = LayoutOptions.Start,
        };
        cancel.Clicked += (_, _) => _answer.TrySetResult(null);
        var use = new Button
        {
            Text = texts.Use,
            TextColor = Color.FromArgb("#0A84FF"),
            BackgroundColor = Colors.Transparent,
            FontSize = 17,
            FontAttributes = FontAttributes.Bold,
            Padding = new Thickness(12, 0),
            MinimumHeightRequest = 44,
            HorizontalOptions = LayoutOptions.End,
        };
        use.Clicked += (_, _) => _answer.TrySetResult(Framing.Selection);

        var buttons = new Grid { Margin = new Thickness(Edge - 12, 6, Edge - 12, 10) };
        buttons.Add(cancel);
        buttons.Add(use);

        var root = new Grid
        {
            SafeAreaEdges = SafeAreaEdges.All,
            RowDefinitions =
            [
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
            ],
        };
        root.Add(heading);
        root.Add(_stage, 0, 1);
        root.Add(hint, 0, 2);

        if (zoomSlider)
        {
            _zoom = new Slider
            {
                Minimum = 1,
                Maximum = PictureFraming.MaxZoom,
                Value = 1,
                MaximumWidthRequest = LargestOpening,
                MinimumTrackColor = Colors.White,
                MaximumTrackColor = Color.FromArgb("#636366"),
                ThumbColor = Colors.White,
                Margin = new Thickness(Edge, 8, Edge, 0),
            };
            SemanticProperties.SetDescription(_zoom, texts.Zoom);
            _zoom.ValueChanged += OnZoomSet;
            root.Add(_zoom, 0, 3);
        }

        root.Add(buttons, 0, 4);
        Content = root;
    }

    public PictureFraming Framing { get; }

    // The part to keep, or null when the person backed out.
    public Task<PictureSelection?> Answer => _answer.Task;

    // Puts the picture where Framing has it.
    public void Show()
    {
        _picture.Scale = Framing.Zoom;
        _picture.TranslationX = Framing.OffsetX;
        _picture.TranslationY = Framing.OffsetY;

        if (_zoom != null && Math.Abs(_zoom.Value - Framing.Zoom) > 0.0005)
        {
            _settingZoom = true;
            _zoom.Value = Framing.Zoom;
            _settingZoom = false;
        }
    }

    protected override bool OnBackButtonPressed()
    {
        _answer.TrySetResult(null);
        return true;
    }

    private void Arrange()
    {
        var side = Math.Floor(Math.Min(Math.Min(_stage.Width, _stage.Height) - 2 * Edge, LargestOpening));
        if (side < 1)
            return;

        Framing.Resize(side);
        var left = (_stage.Width - side) / 2;
        var top = (_stage.Height - side) / 2;

        // The picture is laid out filling the opening and moved and enlarged from there, so
        // that following a finger asks for no new layout.
        AbsoluteLayout.SetLayoutBounds(_picture, new Rect(
            (_stage.Width - Framing.FittedWidth) / 2, (_stage.Height - Framing.FittedHeight) / 2, Framing.FittedWidth, Framing.FittedHeight));

        // The whole stage with the circle left out of it, which dims what will not be kept.
        _shade.Data = new GeometryGroup
        {
            FillRule = FillRule.EvenOdd,
            Children =
            {
                new RectangleGeometry(new Rect(0, 0, _stage.Width, _stage.Height)),
                new EllipseGeometry(new Point(_stage.Width / 2, _stage.Height / 2), side / 2, side / 2),
            },
        };
        AbsoluteLayout.SetLayoutBounds(_shade, new Rect(0, 0, _stage.Width, _stage.Height));
        AbsoluteLayout.SetLayoutBounds(_ring, new Rect(left, top, side, side));
        Show();
    }

    private void OnDragged(object? sender, PanUpdatedEventArgs e)
    {
        if (e.StatusType == GestureStatus.Started)
        {
            _dragX = 0;
            _dragY = 0;
        }

        if (e.StatusType != GestureStatus.Running)
            return;

        Framing.MoveBy(e.TotalX - _dragX, e.TotalY - _dragY);
        _dragX = e.TotalX;
        _dragY = e.TotalY;
        Show();
    }

    private void OnPinched(object? sender, PinchGestureUpdatedEventArgs e)
    {
        if (e.Status != GestureStatus.Running)
            return;

        Framing.ZoomTo(
            Framing.Zoom * e.Scale, (e.ScaleOrigin.X - 0.5) * _stage.Width, (e.ScaleOrigin.Y - 0.5) * _stage.Height);
        Show();
    }

    private void OnZoomSet(object? sender, ValueChangedEventArgs e)
    {
        if (_settingZoom)
            return;

        Framing.ZoomTo(e.NewValue);
        Show();
    }
}

// Shows the picture over whatever is open and hands back the part chosen. It fills the
// screen, so that dragging the picture cannot be taken for dragging a sheet away.
public sealed class ModalPictureCropper(
    IPictureCutter cutter, PictureCropTexts texts, bool zoomSlider = false, Func<INavigation?>? navigation = null) : IPictureCropper
{
    public async Task<byte[]?> CropAsync(byte[] picture, int maxSide, CancellationToken cancellationToken = default)
    {
        var shown = (navigation ?? (() => Application.Current?.Windows.FirstOrDefault()?.Page?.Navigation))()
            ?? throw new InvalidOperationException("The app is not showing yet.");
        var (width, height) = cutter.Measure(picture);
        var page = new PictureCropPage(picture, width, height, texts, zoomSlider);
        iOSPage.SetModalPresentationStyle(page.On<iOS>(), UIModalPresentationStyle.FullScreen);

        await shown.PushModalAsync(page);
        try
        {
            return await page.Answer.WaitAsync(cancellationToken) is { } kept ? cutter.Cut(picture, kept, maxSide) : null;
        }
        finally
        {
            if (shown.ModalStack.LastOrDefault() == page)
                await shown.PopModalAsync();
        }
    }
}
