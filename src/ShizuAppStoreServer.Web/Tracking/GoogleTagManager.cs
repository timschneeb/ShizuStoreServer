using System.Security.Cryptography;
using System.Text;

namespace ShizuAppStoreServer.Web.Tracking;

/// <summary>
/// Google Tag Manager bootstrap for the storefront's GA4 container. The
/// snippet and its CSP hash live together so they cannot drift apart.
/// </summary>
public static class GoogleTagManager
{
    public const string ContainerId = "GTM-KVHJFMJT";

    public const string BootstrapScript =
        "window.dataLayer = window.dataLayer || [];\n" +
        "function gtag(){dataLayer.push(arguments);}\n" +
        "gtag('js', new Date());";

    private static readonly string Hash = Convert.ToBase64String(
        SHA256.HashData(Encoding.UTF8.GetBytes(BootstrapScript)));

    public static string CspSource => $"'sha256-{Hash}'";
}
