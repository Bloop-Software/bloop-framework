using Android.App;
using Android.Content;
using Android.OS;

namespace Bloop.Client.Android;

// The app declares a subclass with an intent filter for "<scheme>://auth". It hands the
// browser's redirect to the waiting sign-in and closes, which brings the app back.
public abstract class AuthCallbackActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var completed = Intent?.DataString is { } data
            && Uri.TryCreate(data, UriKind.Absolute, out var redirect)
            && SchemeAuthBrowser.Complete(redirect);

        if (!completed)
            OpenApp();

        Finish();
    }

    // No sign-in is waiting when Android ended the app while the browser was open, and
    // closing would then leave the person in the browser. The app opens in its place.
    private void OpenApp()
    {
        if (PackageName is { } package && PackageManager?.GetLaunchIntentForPackage(package) is { } launch)
        {
            launch.AddFlags(ActivityFlags.NewTask | ActivityFlags.ResetTaskIfNeeded);
            StartActivity(launch);
        }
    }
}
