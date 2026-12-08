using UIKit;

namespace Bloop.Client.iOS;

public static class KeyWindow
{
    // The window in front, which sheets such as sign-in are presented over.
    public static UIWindow? Find() =>
        UIApplication.SharedApplication.ConnectedScenes
            .OfType<UIWindowScene>()
            .OrderByDescending(scene => scene.ActivationState == UISceneActivationState.ForegroundActive)
            .SelectMany(scene => scene.Windows)
            .FirstOrDefault(window => window.IsKeyWindow)
        ?? UIApplication.SharedApplication.ConnectedScenes
            .OfType<UIWindowScene>()
            .SelectMany(scene => scene.Windows)
            .FirstOrDefault();
}
