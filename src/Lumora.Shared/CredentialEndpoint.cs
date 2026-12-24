namespace Lumora.Shared;

/// <summary>First-party endpoint for credentials: TLS, or loopback HTTP for local testing.</summary>
public static class CredentialEndpoint
{
    public static Uri Parse(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new InvalidOperationException("Lumora requires an HTTPS site address (HTTP is allowed on loopback only).");
        return uri;
    }
}
