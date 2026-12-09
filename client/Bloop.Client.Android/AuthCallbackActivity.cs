using Android.App;
using Android.OS;

namespace Bloop.Client.Android;

// The app declares a subclass with an intent filter for "<scheme>://auth". It hands the
// browser's redirect to the waiting sign-in and closes, which brings the app back.
public abstract class AuthCallbackActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        if (Intent?.DataString is { } data && Uri.TryCreate(data, UriKind.Absolute, out var redirect))
            SchemeAuthBrowser.Complete(redirect);

        Finish();
    }
}
