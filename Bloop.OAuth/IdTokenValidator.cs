using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Collections.Concurrent;

namespace Bloop.OAuth;

// Validates an OpenID Connect id_token against the provider's published signing keys.
public class IdTokenValidator(HttpClient httpClient, TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan KeyCacheLifetime = TimeSpan.FromHours(6);

    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    // However many tokens arrive signed with a key id the cached keys lack, the provider's
    // keys are fetched again at most this often.
    internal static readonly TimeSpan MinimumKeyRefreshInterval = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (JsonWebKeySet Keys, DateTimeOffset FetchedAt)> _keyCache = new();

    public virtual async Task<IdTokenClaims> ValidateAsync(
        OAuthProvider provider,
        string idToken,
        string? expectedNonce = null,
        CancellationToken cancellationToken = default)
    {
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };

        JsonWebToken unvalidated;
        try
        {
            unvalidated = handler.ReadJsonWebToken(idToken);
        }
        catch (Exception ex) when (ex is ArgumentException or SecurityTokenException)
        {
            throw Invalid("The id_token is malformed");
        }

        var tenantId = GetClaim(unvalidated, "tid");
        var issuers = provider.ValidIssuers
            .Where(i => tenantId != null || !i.Contains(OAuthProvider.TenantIdPlaceholder))
            .Select(i => i.Replace(OAuthProvider.TenantIdPlaceholder, tenantId))
            .ToList();

        var result = await ValidateWithKeysAsync(handler, provider, idToken, issuers, forceRefresh: false, cancellationToken);

        // Providers rotate signing keys; an unknown key id is worth a fresh fetch, now and
        // again.
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException)
            result = await ValidateWithKeysAsync(handler, provider, idToken, issuers, forceRefresh: true, cancellationToken);

        if (!result.IsValid)
            throw Invalid(result.Exception?.GetType().Name ?? "Validation failed");

        var token = (JsonWebToken)result.SecurityToken;

        if (expectedNonce != null && GetClaim(token, "nonce") != expectedNonce)
            throw Invalid("Nonce mismatch");

        var subject = GetClaim(token, "sub");
        if (string.IsNullOrEmpty(subject))
            throw Invalid("The id_token has no subject");

        // Only the email claim is taken as the address. Microsoft's preferred_username is
        // often an address too, but no one vouches for it and some users can change it, so
        // reading it as Email would invite the "nOAuth" account takeover. Microsoft sends no
        // email_verified; its optional xms_edov claim says whether the owner of the email's
        // domain has been verified, and it is only there when the app registration asks.
        return new IdTokenClaims(
            token.Issuer,
            subject,
            tenantId,
            GetClaim(token, "oid"),
            GetClaim(token, "email"),
            IsTrue(token, "email_verified"),
            GetClaim(token, "name"),
            GetClaim(token, "given_name"),
            GetClaim(token, "family_name"),
            GetClaim(token, "hd"),
            IsTrue(token, "xms_edov"),
            GetClaim(token, "picture"));
    }

    private async Task<TokenValidationResult> ValidateWithKeysAsync(
        JsonWebTokenHandler handler,
        OAuthProvider provider,
        string idToken,
        IReadOnlyList<string> issuers,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var keys = await GetKeysAsync(provider.JwksUri, forceRefresh, cancellationToken);

        var parameters = new TokenValidationParameters
        {
            ValidIssuers = issuers,
            ValidAudience = provider.ClientId,
            IssuerSigningKeys = keys.GetSigningKeys(),
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            LifetimeValidator = (notBefore, expires, _, _) => IsWithinLifetime(notBefore, expires),
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ClockSkew = ClockSkew,
        };

        return await handler.ValidateTokenAsync(idToken, parameters);
    }

    // The handler's own lifetime check reads the system clock. Replacing it also replaces
    // its demand for an expiry, which is made here instead.
    private bool IsWithinLifetime(DateTime? notBefore, DateTime? expires)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        return expires is { } expiry
            && now <= expiry.ToUniversalTime() + ClockSkew
            && (notBefore is not { } start || (start <= expiry && start.ToUniversalTime() - ClockSkew <= now));
    }

    private async Task<JsonWebKeySet> GetKeysAsync(string jwksUri, bool forceRefresh, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();

        if (_keyCache.TryGetValue(jwksUri, out var cached)
            && now - cached.FetchedAt < (forceRefresh ? MinimumKeyRefreshInterval : KeyCacheLifetime))
            return cached.Keys;

        var json = await httpClient.GetStringAsync(jwksUri, cancellationToken);
        var keys = new JsonWebKeySet(json);
        _keyCache[jwksUri] = (keys, now);
        return keys;
    }

    private static string? GetClaim(JsonWebToken token, string name) =>
        token.TryGetPayloadValue<string>(name, out var value) ? value : null;

    // Google documents email_verified as a boolean but has been seen sending the string "true",
    // and Microsoft's xms_edov has been seen as 1.
    private static bool IsTrue(JsonWebToken token, string name)
    {
        if (token.TryGetPayloadValue<bool>(name, out var flag))
            return flag;

        if (token.TryGetPayloadValue<int>(name, out var number))
            return number == 1;

        return token.TryGetPayloadValue<string>(name, out var text)
            && (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) || text == "1");
    }

    private static OAuthException Invalid(string description) =>
        new(OAuthException.InvalidIdToken, description);
}
