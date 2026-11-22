using Microsoft.EntityFrameworkCore;
using ShizuAppStoreServer.Core.Data;

namespace ShizuAppStoreServer.Core.Sync;

/// <summary>One data quality finding for the health snapshot (not yet persisted).</summary>
public sealed record QualityIssue(string Rule, long AppId, string Slug, string Message);

/// <summary>
/// Heuristic data quality checks over the catalog. Excluded rows are
/// invisible by design and never checked. Non-excluded rows awaiting their
/// first successful check are reported as <c>not_published</c> unless they
/// already carry a <c>last_error</c>, which the run reports as an enrich
/// issue; every other rule only inspects published rows. Runs read only,
/// after upsert and enrich.
/// </summary>
public static class CatalogHealthCheck
{
    public const string NotPublished = "not_published";
    public const string MissingLicense = "missing_license";
    public const string MissingDescription = "missing_description";
    public const string MissingIcon = "missing_icon";
    public const string MissingPackage = "missing_package";
    public const string DirectApkWithoutPrimary = "direct_apk_without_primary";
    public const string NeverChecked = "never_checked";
    public const string StaleCheck = "stale_check";
    public const string BadUrl = "bad_url";
    public const string DuplicatePackage = "duplicate_package";
    public const string VersionAnomaly = "version_anomaly";

    public static async Task<List<QualityIssue>> CheckAsync(
        ShizuDbContext db, DateTimeOffset now, TimeSpan successWindow, CancellationToken ct = default)
    {
        var apps = await db.Apps.AsNoTracking()
            .Where(a => a.Availability != Availability.Excluded)
            .Include(a => a.Downloads)
            .Include(a => a.Versions)
            .ToListAsync(ct);

        var issues = new List<QualityIssue>();
        var published = new List<App>(apps.Count);
        foreach (var app in apps)
        {
            if (app.PublishedAt is null)
            {
                // A row that never passed a check stays hidden from every
                // public surface. Failed rows already surface as enrich
                // issues with their error, so report only the silent ones.
                if (app.LastError is null)
                {
                    issues.Add(new QualityIssue(NotPublished, app.Id, app.Slug,
                        "App has not passed a successful check and is hidden from the store."));
                }

                continue;
            }

            published.Add(app);

            if (string.IsNullOrWhiteSpace(app.License))
            {
                issues.Add(new QualityIssue(MissingLicense, app.Id, app.Slug, "Entry has no license tag."));
            }

            if (string.IsNullOrWhiteSpace(app.Description))
            {
                issues.Add(new QualityIssue(MissingDescription, app.Id, app.Slug, "Entry has no description."));
            }

            if (string.IsNullOrWhiteSpace(app.IconHash))
            {
                issues.Add(new QualityIssue(MissingIcon, app.Id, app.Slug, "App has no icon file."));
            }

            if (!IsHttpUrl(app.Url))
            {
                issues.Add(new QualityIssue(BadUrl, app.Id, app.Slug, $"Entry URL '{app.Url}' is not an absolute http(s) URL."));
            }
            else if (app.SourceUrl is not null && !IsHttpUrl(app.SourceUrl))
            {
                issues.Add(new QualityIssue(BadUrl, app.Id, app.Slug, $"Source URL '{app.SourceUrl}' is not an absolute http(s) URL."));
            }

            if (app.Availability == Availability.DirectApk)
            {
                if (string.IsNullOrWhiteSpace(app.PackageName))
                {
                    issues.Add(new QualityIssue(MissingPackage, app.Id, app.Slug, "Direct APK app has no package name."));
                }

                if (!app.Downloads.Any(d => d.IsPrimary))
                {
                    issues.Add(new QualityIssue(DirectApkWithoutPrimary, app.Id, app.Slug, "Direct APK app has no primary download."));
                }
            }

            if (app.LastCheckedAt is null)
            {
                issues.Add(new QualityIssue(NeverChecked, app.Id, app.Slug, "App was never enrichment checked."));
            }
            else if (app.LastCheckedAt + successWindow + successWindow <= now)
            {
                // Twice the success window: the row missed two re-checks, so
                // the loop is likely wedged for it rather than just due.
                issues.Add(new QualityIssue(StaleCheck, app.Id, app.Slug, "App missed two enrichment windows."));
            }

            var primary = app.Downloads.FirstOrDefault(d => d.IsPrimary);
            if (primary?.VersionCode is long primaryCode)
            {
                // Pre-release rows are channel history, not a skipped stable
                // release; only stable history can outrank the served build.
                // Same version names are one release: multi-ABI artifacts
                // encode the ABI in the version code (obtainium's 2356
                // universal vs 23563 arm64; seen so far only in some Flutter
                // apps), so those rows are flavors of the served build, not
                // a skipped release.
                var newest = app.Versions
                    .Where(v => !v.IsPrerelease && !SharesVersionName(v.VersionName, primary.VersionName))
                    .Max(v => v.VersionCode);
                if (newest > primaryCode)
                {
                    issues.Add(new QualityIssue(VersionAnomaly, app.Id, app.Slug,
                        $"Primary download version {primaryCode} is older than the newest recorded version {newest}; " +
                        "check for a skipped release or failed APK analysis."));
                }
            }
        }

        AddDuplicatePackageIssues(published, issues);

        return issues;
    }

    /// <summary>
    /// Version names identify a release across its per-ABI artifacts. Both
    /// missing names compare equal: an unlabeled history row cannot prove a
    /// skipped release against an unlabeled served build.
    /// </summary>
    private static bool SharesVersionName(string? left, string? right)
    {
        var a = left?.Trim() ?? string.Empty;
        var b = right?.Trim() ?? string.Empty;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Two live listings sharing a canonical package cannot coexist on a device.
    /// Every member is reported; the signing relationship tells the operator
    /// whether one install replaces the other or fails on a signature conflict.
    /// </summary>
    private static void AddDuplicatePackageIssues(List<App> apps, List<QualityIssue> issues)
    {
        var groups = apps
            .Where(a => !string.IsNullOrWhiteSpace(a.PackageName))
            .GroupBy(a => a.PackageName!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(a => a.Slug).Distinct(StringComparer.Ordinal).Count() > 1)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var members = group.OrderBy(a => a.Slug, StringComparer.Ordinal).ToList();
            var signatureNote = SignatureRelationFor(members, group.Key) switch
            {
                SignatureRelation.SameKey =>
                    " All members share a signing key, so installing one replaces the other.",
                SignatureRelation.DifferentKeys =>
                    " Members are signed with different keys, so installing one fails until the other app is uninstalled.",
                SignatureRelation.Mixed =>
                    " Members use a mix of shared and different signing keys; installing one may replace or conflict with another.",
                _ =>
                    " Signing keys are not known for every member; verify whether an install replaces or conflicts.",
            };
            foreach (var app in members)
            {
                var others = string.Join(", ", members
                    .Where(m => m.Slug != app.Slug)
                    .Select(m => $"'{m.Slug}'"));
                issues.Add(new QualityIssue(DuplicatePackage, app.Id, app.Slug,
                    $"Package '{group.Key}' is also listed as {others}.{signatureNote}"));
            }
        }
    }

    private enum SignatureRelation
    {
        Unknown,
        SameKey,
        DifferentKeys,
        Mixed,
    }

    /// <summary>
    /// Compares the SHA-256 fingerprint sets first, then MD5. Comparing one
    /// algorithm keeps rows with incomplete metadata from looking like a
    /// different signing key when their recorded hashes are simply different
    /// representations of the same certificate.
    /// </summary>
    private static SignatureRelation SignatureRelationFor(List<App> members, string packageName)
    {
        foreach (var fingerprint in new Func<AppDownload, string?>[]
                 {
                     download => download.SigSha256,
                     download => download.SigMd5,
                 })
        {
            var sets = members
                .Select(app => DownloadsForPackage(app, packageName)
                    .SelectMany(download => SplitFingerprints(fingerprint(download)))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (sets.Any(set => set.Count == 0))
            {
                continue;
            }

            var common = new HashSet<string>(sets[0], StringComparer.OrdinalIgnoreCase);
            foreach (var set in sets.Skip(1))
            {
                common.IntersectWith(set);
            }

            if (common.Count > 0)
            {
                return SignatureRelation.SameKey;
            }

            for (var i = 0; i < sets.Count; i++)
            {
                for (var j = i + 1; j < sets.Count; j++)
                {
                    if (sets[i].Overlaps(sets[j]))
                    {
                        return SignatureRelation.Mixed;
                    }
                }
            }

            return SignatureRelation.DifferentKeys;
        }

        return SignatureRelation.Unknown;
    }

    private static IEnumerable<AppDownload> DownloadsForPackage(App app, string packageName) =>
        app.Downloads.Where(download => string.Equals(
            download.PackageName ?? app.PackageName,
            packageName,
            StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> SplitFingerprints(string? value) =>
        value?.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
