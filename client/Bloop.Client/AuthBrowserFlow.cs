using System.Buffers.Text;
using System.Security.Cryptography;

namespace Bloop.Client;

// Asks the server for the address to open, given where the browser is to be sent back to
// and the state it is to bring back.
public delegate Task<string> AuthBrowserFlowStart(string redirectUri, string state, CancellationToken cancellationToken);

// The browser came back with an answer that does not belong to the flow that was waiting.
public sealed class AuthBrowserAnswerException() : Exception("The browser's answer belongs to another flow");

// One trip through the person's browser and back, as signing in and giving consent both
// make it: the app says where it can be reached, the server says which address to open,
// and the browser is sent back with an answer once the person is done.
public static class AuthBrowserFlow
{
    public const string StateParameter = "state";

    private const char PurposeSeparator = '.';

    // The purpose leads the state, so an answer names the kind of flow it is for as well
    // as the one flow. Where different flows come back to the same address, as they do on
    // a browser app's callback page, an answer to one kind can never pass for another's.
    public static string NewState(string purpose)
    {
        if (string.IsNullOrEmpty(purpose) || purpose.Any(c => !char.IsAsciiLetterOrDigit(c)))
            throw new ArgumentException("A purpose is letters and digits only", nameof(purpose));

        return $"{purpose}{PurposeSeparator}{Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16))}";
    }

    // Completes with the parameters the browser came back with. Anything on the device can
    // reach the redirect address, so nothing in an answer is believed, not even an error,
    // until its state shows it belongs to this flow. What the parameters mean is the
    // caller's to decide; they are still only what a browser was told to say.
    public static async Task<IReadOnlyDictionary<string, string>> RunAsync(
        IAuthBrowser browser, string purpose, AuthBrowserFlowStart start, CancellationToken cancellationToken = default)
    {
        var state = NewState(purpose);

        // Nothing is awaited before the browser is asked: a browser app may only open its
        // window while the press that started the flow still counts.
        await using var session = await browser.BeginAsync(cancellationToken);

        var address = await start(session.RedirectUri, state, cancellationToken);
        var answer = await session.OpenAndWaitAsync(address, state, cancellationToken);

        if (!answer.TryGetValue(StateParameter, out var returned) || returned != state)
            throw new AuthBrowserAnswerException();

        return answer;
    }
}
