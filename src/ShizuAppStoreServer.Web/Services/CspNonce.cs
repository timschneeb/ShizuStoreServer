using System.Security.Cryptography;

namespace ShizuAppStoreServer.Web.Services;

/// <summary>
/// Per-response nonce source for the storefront CSP. Cloudflare's JavaScript
/// Detections reads it from the CSP and stamps its injected script, while the
/// GTM bootstrap keeps a static hash so output-cached HTML stays valid.
/// </summary>
public static class CspNonce
{
    public static string Create() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
}
