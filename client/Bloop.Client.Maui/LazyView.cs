namespace Bloop.Client.Maui;

// Makes what it holds only once it first shows, for parts of a page that mostly stay hidden.
[ContentProperty(nameof(Template))]
public sealed class LazyView : ContentView
{
    public static readonly BindableProperty TemplateProperty = BindableProperty.Create(
        nameof(Template), typeof(DataTemplate), typeof(LazyView), propertyChanged: (view, _, _) => ((LazyView)view).Fill());

    public DataTemplate? Template
    {
        get => (DataTemplate?)GetValue(TemplateProperty);
        set => SetValue(TemplateProperty, value);
    }

    protected override void OnPropertyChanged(string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);

        if (propertyName == nameof(IsVisible))
            Fill();
    }

    private void Fill()
    {
        if (IsVisible && Content == null && Template?.CreateContent() is View view)
            Content = view;
    }
}
