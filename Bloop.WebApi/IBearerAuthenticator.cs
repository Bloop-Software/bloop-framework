using System.Security.Claims;

namespace Bloop.WebApi;

// Turns a bearer token into the caller's identity, or throws a WebApiException with
// status 401. The application decides what a valid token is, including whether the
// session behind it is still alive.
public interface IBearerAuthenticator
{
    Task<ClaimsPrincipal> AuthenticateAsync(string bearerToken, CancellationToken cancellationToken = default);
}
