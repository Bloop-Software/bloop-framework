namespace Bloop.Client.Maui;

// Marks a button as switched on, such as one whose panel is open. A host that draws its own
// buttons can show it as it likes; elsewhere the page's own triggers show it.
public static class Toggled
{
    public static readonly BindableProperty IsOnProperty =
        BindableProperty.CreateAttached("IsOn", typeof(bool), typeof(Toggled), false);

    public static bool GetIsOn(BindableObject view) => (bool)view.GetValue(IsOnProperty);

    public static void SetIsOn(BindableObject view, bool value) => view.SetValue(IsOnProperty, value);
}
