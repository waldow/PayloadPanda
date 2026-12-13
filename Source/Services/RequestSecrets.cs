using PayloadPanda.Models;

namespace PayloadPanda.Services;

// Centralizes DPAPI handling for the sensitive parts of a RequestModel: the auth
// fields (AuthToken, AuthPassword, ApiKeyValue) plus the values of well-known
// credential headers, query parameters and text form fields. Used by anything that persists a
// RequestModel to %AppData% (history, saved-request library, tab session).
// File export/import bypass these helpers so shared JSON stays plaintext.
// Secrets anywhere else — raw body text, or a query string typed into the URL — stay plain.
public static class RequestSecrets
{
    private static readonly HashSet<string> SensitiveHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Proxy-Authorization", "Cookie"
    };

    private static readonly HashSet<string> SensitiveParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "key", "sig", "signature", "auth"
    };

    // Substrings that mark a header or query-parameter name as carrying a credential.
    private static readonly string[] SensitiveNameFragments =
        ["token", "secret", "password", "passwd", "apikey", "api-key", "api_key", "x-auth", "session"];

    /// <summary>Appended to a status line when <see cref="UnprotectInPlace"/> reported a failure.</summary>
    public const string UnreadableNote =
        "stored secrets couldn't be decrypted (saved by another Windows user or PC), so they're empty - their encrypted values will be retained until replaced";

    public static RequestModel ProtectClone(RequestModel request)
    {
        var clone = request.Clone();
        clone.AuthToken = SecretProtector.ForStorage(clone.AuthToken, clone.UnreadableToken);
        clone.AuthPassword = SecretProtector.ForStorage(clone.AuthPassword, clone.UnreadablePassword);
        clone.ApiKeyValue = SecretProtector.ForStorage(clone.ApiKeyValue, clone.UnreadableApiKey);

        // Older releases kept the original encoded text after migrating it into rows.
        // Protect hidden form drafts too, even if the visible fields have since changed.
        if (clone.BodyMode is BodyMode.FormUrlEncoded or BodyMode.FormData || clone.UnreadableBody is not null)
            clone.BodyText = SecretProtector.ForStorage(clone.BodyText, clone.UnreadableBody);
        foreach (var header in clone.Headers)
            header.Value = SecretProtector.ForStorage(header.Value, header.UnreadableValue, IsSensitiveHeaderName(header.Key));
        foreach (var param in clone.QueryParams)
            param.Value = SecretProtector.ForStorage(param.Value, param.UnreadableValue, param.IsSecret || IsSensitiveParamName(param.Key));
        foreach (var field in clone.FormFields)
            field.Value = SecretProtector.ForStorage(field.Value, field.UnreadableValue, IsSensitiveParamName(field.Key));

        return clone;
    }

    /// <returns>False when a secret couldn't be decrypted (it is left empty).</returns>
    public static bool UnprotectInPlace(RequestModel request)
    {
        request.AuthToken = SecretProtector.ReadStored(request.AuthToken, out request.UnreadableToken);
        request.AuthPassword = SecretProtector.ReadStored(request.AuthPassword, out request.UnreadablePassword);
        request.ApiKeyValue = SecretProtector.ReadStored(request.ApiKeyValue, out request.UnreadableApiKey);
        if (request.BodyMode is BodyMode.FormUrlEncoded or BodyMode.FormData)
            request.BodyText = SecretProtector.ReadStored(request.BodyText, out request.UnreadableBody);
        foreach (var header in request.Headers)
            header.Value = SecretProtector.ReadStored(header.Value, out header.UnreadableValue);
        foreach (var param in request.QueryParams)
            param.Value = SecretProtector.ReadStored(param.Value, out param.UnreadableValue);
        foreach (var field in request.FormFields)
            field.Value = SecretProtector.ReadStored(field.Value, out field.UnreadableValue);

        return request.UnreadableToken is null && request.UnreadablePassword is null &&
               request.UnreadableApiKey is null && request.UnreadableBody is null &&
               request.Headers.All(h => h.UnreadableValue is null) &&
               request.QueryParams.All(p => p.UnreadableValue is null) &&
               request.FormFields.All(f => f.UnreadableValue is null);
    }

    internal static bool IsCredentialHeader(string name, RequestModel request) =>
        IsSensitiveHeaderName(name) || (request.AuthMode == AuthMode.ApiKey &&
            name.Equals(request.ApiKeyHeader?.Trim(), StringComparison.OrdinalIgnoreCase));

    internal static bool IsSensitiveHeaderName(string name) =>
        SensitiveHeaderNames.Contains(name.Trim()) || ContainsSensitiveFragment(name);

    internal static bool IsSensitiveParamName(string name) =>
        SensitiveParamNames.Contains(name.Trim()) || ContainsSensitiveFragment(name);

    private static bool ContainsSensitiveFragment(string name) =>
        SensitiveNameFragments.Any(fragment => name.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
