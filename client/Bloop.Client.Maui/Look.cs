namespace Bloop.Client.Maui;

// Says what kind of control a style makes, such as a button that fills a row. Native controls
// ignore it; a host that draws its own controls can read it and draw each kind as it likes.
public static class Look
{
    public const string Row = "Row";
    public const string DestructiveRow = "DestructiveRow";

    public static readonly BindableProperty KindProperty =
        BindableProperty.CreateAttached("Kind", typeof(string), typeof(Look), null);

    public static string? GetKind(BindableObject view) => (string?)view.GetValue(KindProperty);

    public static void SetKind(BindableObject view, string? value) => view.SetValue(KindProperty, value);
}
