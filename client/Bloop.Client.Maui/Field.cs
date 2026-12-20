namespace Bloop.Client.Maui;

// How a text field is drawn where the platform gives each field a box of its own. A field
// in a grouped row or a card says it is bare: what holds it is already its box.
public static class Field
{
    public const string BoxMapping = "FieldBox";

    public static readonly BindableProperty IsBareProperty = BindableProperty.CreateAttached(
        "IsBare", typeof(bool), typeof(Field), false,
        propertyChanged: (view, _, _) => (view as VisualElement)?.Handler?.UpdateValue(BoxMapping));

    public static bool GetIsBare(BindableObject view) => (bool)view.GetValue(IsBareProperty);

    public static void SetIsBare(BindableObject view, bool value) => view.SetValue(IsBareProperty, value);

    // What a date field shows while it holds no date, where the platform draws it as text.
    public static readonly BindableProperty EmptyTextProperty = BindableProperty.CreateAttached(
        "EmptyText", typeof(string), typeof(Field), null,
        propertyChanged: (view, _, _) => (view as VisualElement)?.Handler?.UpdateValue(BoxMapping));

    public static string? GetEmptyText(BindableObject view) => (string?)view.GetValue(EmptyTextProperty);

    public static void SetEmptyText(BindableObject view, string? value) => view.SetValue(EmptyTextProperty, value);
}
