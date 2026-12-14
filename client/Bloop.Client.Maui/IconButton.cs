using System.Windows.Input;
using Microsoft.Maui.Controls.Shapes;
using Path = Microsoft.Maui.Controls.Shapes.Path;

namespace Bloop.Client.Maui;

// A button that shows an icon instead of words. What it does is still said in words to a
// screen reader, and to a pointer that rests on it.
public sealed class IconButton : ContentView
{
    public static readonly BindableProperty IconProperty = BindableProperty.Create(
        nameof(Icon), typeof(Geometry), typeof(IconButton), propertyChanged: (view, _, value) => ((IconButton)view)._path.Data = (Geometry?)value);

    public static readonly BindableProperty IconSizeProperty = BindableProperty.Create(
        nameof(IconSize), typeof(double), typeof(IconButton), 20d, propertyChanged: (view, _, _) => ((IconButton)view).Size());

    public static readonly BindableProperty TintProperty = BindableProperty.Create(
        nameof(Tint), typeof(Brush), typeof(IconButton), propertyChanged: (view, _, _) => ((IconButton)view).Colour());

    public static readonly BindableProperty CommandProperty = BindableProperty.Create(
        nameof(Command), typeof(ICommand), typeof(IconButton), propertyChanged: (view, _, value) => ((IconButton)view)._button.Command = (ICommand?)value);

    public static readonly BindableProperty CommandParameterProperty = BindableProperty.Create(
        nameof(CommandParameter), typeof(object), typeof(IconButton), propertyChanged: (view, _, value) => ((IconButton)view)._button.CommandParameter = value);

    public static readonly BindableProperty DescriptionProperty = BindableProperty.Create(
        nameof(Description), typeof(string), typeof(IconButton), propertyChanged: (view, _, value) => ((IconButton)view).Describe((string?)value));

    private readonly Path _path = new()
    {
        Aspect = Stretch.Uniform,
        HorizontalOptions = LayoutOptions.Center,
        VerticalOptions = LayoutOptions.Center,
    };

    private readonly Button _button = new() { StyleClass = ["TapArea"] };

    public IconButton()
    {
        MinimumWidthRequest = MinimumHeightRequest = 36;
        _button.Clicked += (_, e) => Clicked?.Invoke(this, e);
        _button.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IsEnabled))
                _path.Opacity = _button.IsEnabled ? 1 : 0.35;
        };
        Content = new Grid { Children = { _path, _button } };
        Size();
        Colour();
    }

    public event EventHandler? Clicked;

    public Geometry? Icon
    {
        get => (Geometry?)GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    // The link colour unless another is given.
    public Brush? Tint
    {
        get => (Brush?)GetValue(TintProperty);
        set => SetValue(TintProperty, value);
    }

    public ICommand? Command
    {
        get => (ICommand?)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public object? CommandParameter
    {
        get => GetValue(CommandParameterProperty);
        set => SetValue(CommandParameterProperty, value);
    }

    public string? Description
    {
        get => (string?)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    // The button itself, for a test to press.
    public Button Button => _button;

    private void Size() => _path.WidthRequest = _path.HeightRequest = IconSize;

    private void Colour()
    {
        if (Tint is { } tint)
            _path.Fill = tint;
        else
            _path.SetAppTheme<Brush>(Path.FillProperty, Color.FromArgb("#007AFF"), Color.FromArgb("#0A84FF"));
    }

    private void Describe(string? description)
    {
        SemanticProperties.SetDescription(_button, description);
        ToolTipProperties.SetText(_button, description ?? string.Empty);
    }
}
