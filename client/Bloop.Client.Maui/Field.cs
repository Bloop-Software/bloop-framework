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
}
