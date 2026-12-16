namespace Bloop.Client.Maui;

// What an app puts in a BusyIndicator to have it look its own way.
public interface IBusyAnimation
{
    bool IsRunning { get; set; }
}

// Says that something is being fetched or saved, and takes no room while nothing is. It looks
// as the app's BusyIndicatorTemplate resource has it, or like the platform's own spinner.
public sealed class BusyIndicator : ContentView
{
    public const string TemplateKey = "BusyIndicatorTemplate";

    public static readonly BindableProperty IsRunningProperty = BindableProperty.Create(
        nameof(IsRunning), typeof(bool), typeof(BusyIndicator), false,
        propertyChanged: (view, _, _) => ((BusyIndicator)view).ShowRunning());

    public static readonly BindableProperty SizeProperty = BindableProperty.Create(
        nameof(Size), typeof(double), typeof(BusyIndicator), 28d,
        propertyChanged: (view, _, _) => ((BusyIndicator)view).ShowSize());

    public BusyIndicator()
    {
        IsVisible = false;
        InputTransparent = true;
        HorizontalOptions = LayoutOptions.Center;
        VerticalOptions = LayoutOptions.Center;
    }

    public bool IsRunning
    {
        get => (bool)GetValue(IsRunningProperty);
        set => SetValue(IsRunningProperty, value);
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    private void ShowRunning()
    {
        if (IsRunning && Content == null)
        {
            Content = Create();
            ShowSize();
        }

        IsVisible = IsRunning;
        switch (Content)
        {
            case IBusyAnimation animation:
                animation.IsRunning = IsRunning;
                break;
            case ActivityIndicator spinner:
                spinner.IsRunning = IsRunning;
                break;
        }
    }

    private void ShowSize()
    {
        if (Content is not { } content)
            return;

        content.WidthRequest = Size;
        content.HeightRequest = Size;
    }

    private static View Create() =>
        Application.Current?.Resources.TryGetValue(TemplateKey, out var value) == true
        && value is DataTemplate template && template.CreateContent() is View view
            ? view
            : new ActivityIndicator();
}
