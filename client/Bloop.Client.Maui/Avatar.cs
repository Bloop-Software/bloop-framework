using Microsoft.Maui.Controls.Shapes;

namespace Bloop.Client.Maui;

// A person's picture in a circle, or an organisation's logo in a rounded square. Until
// there is a picture it shows an initial on a colour.
public sealed class Avatar : ContentView
{
    public static readonly BindableProperty InitialProperty = BindableProperty.Create(
        nameof(Initial), typeof(string), typeof(Avatar), propertyChanged: (view, _, _) => ((Avatar)view).Show());

    public static readonly BindableProperty ColourProperty = BindableProperty.Create(
        nameof(Colour), typeof(Color), typeof(Avatar), propertyChanged: (view, _, _) => ((Avatar)view).Show());

    public static readonly BindableProperty SourceProperty = BindableProperty.Create(
        nameof(Source), typeof(ImageSource), typeof(Avatar), propertyChanged: (view, _, _) => ((Avatar)view).Show());

    // The picture's file as it came from the server, for a view model that knows no more
    // of it than its bytes.
    public static readonly BindableProperty PictureProperty = BindableProperty.Create(
        nameof(Picture), typeof(byte[]), typeof(Avatar), propertyChanged: (view, _, value) =>
            ((Avatar)view).Source = value is byte[] { Length: > 0 } file ? ImageSource.FromStream(() => new MemoryStream(file)) : null);

    public static readonly BindableProperty SizeProperty = BindableProperty.Create(
        nameof(Size), typeof(double), typeof(Avatar), 32d, propertyChanged: (view, _, _) => ((Avatar)view).Show());

    public static readonly BindableProperty IsSquareProperty = BindableProperty.Create(
        nameof(IsSquare), typeof(bool), typeof(Avatar), false, propertyChanged: (view, _, _) => ((Avatar)view).Show());

    private static readonly Color Neutral = Color.FromArgb("#8A8A8E");

    private readonly Border _frame = new() { StrokeThickness = 0 };
    private readonly Label _initial = new()
    {
        TextColor = Colors.White,
        FontAttributes = FontAttributes.Bold,
        HorizontalOptions = LayoutOptions.Center,
        VerticalOptions = LayoutOptions.Center,
    };

    private readonly Image _picture = new() { Aspect = Aspect.AspectFill, IsVisible = false };

    public Avatar()
    {
        _frame.Content = new Grid { Children = { _initial, _picture } };
        Content = _frame;
        Show();
    }

    public string? Initial
    {
        get => (string?)GetValue(InitialProperty);
        set => SetValue(InitialProperty, value);
    }

    public Color? Colour
    {
        get => (Color?)GetValue(ColourProperty);
        set => SetValue(ColourProperty, value);
    }

    public ImageSource? Source
    {
        get => (ImageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public byte[]? Picture
    {
        get => (byte[]?)GetValue(PictureProperty);
        set => SetValue(PictureProperty, value);
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public bool IsSquare
    {
        get => (bool)GetValue(IsSquareProperty);
        set => SetValue(IsSquareProperty, value);
    }

    private void Show()
    {
        WidthRequest = HeightRequest = Size;
        _frame.WidthRequest = _frame.HeightRequest = Size;
        _frame.StrokeShape = new RoundRectangle { CornerRadius = IsSquare ? Size * 0.24 : Size / 2 };
        _frame.BackgroundColor = Source == null ? Colour ?? Neutral : Colors.Transparent;
        _initial.Text = Initial;
        _initial.FontSize = Math.Round(Size * 0.44);
        _picture.WidthRequest = _picture.HeightRequest = Size;
        _picture.Source = Source;
        _picture.IsVisible = Source != null;
        _initial.IsVisible = Source == null;
    }
}
