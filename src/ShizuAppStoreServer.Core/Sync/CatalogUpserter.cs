using Microsoft.EntityFrameworkCore;
using ShizuAppStoreServer.Core.Data;
using ShizuAppStoreServer.Core.History;
using ShizuAppStoreServer.Core.Overrides;
using ShizuAppStoreServer.Core.Parsing;
using ShizuAppStoreServer.Core.Sources;

namespace ShizuAppStoreServer.Core.Sync;

/// <summary>An identity conflict from one import pass that needs operator attention.</summary>
public sealed record CatalogWarning(string Rule, long? AppId, string Slug, string Message);

/// <summary>Row counts from one import pass.</summary>
public sealed record UpsertCounts(
    int Added, int Updated, int Removed, List<string> RemovedSlugs, List<CatalogWarning> Warnings);

/// <summary>
/// Imports parsed list documents into the catalog. Used by the initial
/// backfill and later by the scheduled fast loop.
///
/// Identity rules:
/// <list type="bullet">
/// <item>Categories are matched by <c>(section, name, parent)</c>; slugs are reused.</item>
/// <item>Entries are matched by <c>(listing, url, category)</c>. A matching URL
/// with a new name is a rename: the row keeps its id and slug.</item>
/// <item>The same URL may legitimately appear in several categories
/// (e.g. <c>fluffy</c>, <c>krude</c>); those stay separate rows.</item>
/// <item>An entry whose old <c>(url, category)</c> location vanished is treated
/// as a move: the row is reused, not deleted + recreated.</item>
/// <item>An entry that switched listings (main &lt;-&gt; closed_source) keeps its
/// URL, so it is a move of the same row: the <c>listing</c> column flips and
/// the row keeps id, slug, stats and overrides. A tombstone is recorded for the
/// listing it left, so clients scoped to that listing drop it, and
/// <c>GET /v1/changes</c> hides that tombstone from clients that also follow
/// the new listing (they receive the moved row itself instead).</item>
/// <item>An entry whose URL changed outright is adopted onto the vanished row
/// when exactly one row in the listing matches by name, or by author plus
/// description; the row keeps its id, stats and overrides, and reclaims its
/// original slug when it is still free (a retired row keeps its freed name
/// otherwise).</item>
/// <item>When no adoption applies and the parsed slug is taken by a row whose
/// URL vanished, the existing row is kept and the new entry is skipped with a
/// <see cref="IssueKind.Catalog"/> warning. A live collision takes the next
/// free suffix and is reported as a <c>slug_collision</c> catalog warning;
/// suffixes also cover category slugs, variant slugs and the parser's
/// per-document dedupe.</item>
/// <item>Rows whose <c>(url, category)</c> pair vanished from the parse and
/// hold no install history are hard-deleted, and a <see cref="RemovedApp"/>
/// tombstone is written (or refreshed) per deleted slug so
/// <c>GET /v1/changes</c> can report <c>removed[]</c>. Re-adding a deleted
/// slug clears its tombstone. Rows that hold install history are retired
/// instead: the row keeps its id, totals and daily/version history behind
/// <see cref="App.Retired"/>, frees its slug with a <c>-retired</c> suffix
/// so it blocks no future entry, and is tombstoned under the original slug.</item>
/// <item>Only the <c>## Apps</c> section is ingested: Development libraries
/// and Miscellaneous content stay out of the catalog entirely, so rows
/// from an earlier import of those sections sweep out as stale.</item>
/// </list>
/// </summary>
public sealed class CatalogUpserter(ShizuDbContext db)
{
    /// <summary>Operator-facing reason stamped on retired rows.</summary>
    public const string RetiredReason = "No longer listed.";

    /// <summary>Suffix freeing a retired row's slug for future entries.</summary>
    private const string RetiredSlugSuffix = "-retired";

    /// <summary>Logical category location, for move-vs-duplicate detection.</summary>
    private readonly record struct Location(Listing Listing, string Url, CategorySection Section, string Name, string? Sub);

    public static CategorySection MapSection(string section) => section switch
    {
        "Development libraries" => CategorySection.Libraries,
        "Apps" or "Closed-source apps" => CategorySection.Apps,
        _ => CategorySection.Misc,
    };

    public static Listing MapListing(string listingName) =>
        listingName.Contains("closed", StringComparison.OrdinalIgnoreCase)
            ? Listing.ClosedSource
            : Listing.Main;

    public static AppType MapType(CategorySection section, string categoryName, string? subcategory) =>
        section == CategorySection.Libraries ? AppType.Library
        : categoryName.Contains("Flows for", StringComparison.Ordinal)
            || subcategory?.Contains("Flows for", StringComparison.Ordinal) == true ? AppType.Flow
        : AppType.App;

    public async Task<UpsertCounts> UpsertAsync(
        IEnumerable<ParsedDocument> documents,
        IReadOnlyDictionary<string, EntryHistory> history,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        var docs = documents.ToList();
        var syncedListings = docs.Select(d => MapListing(d.ListingName)).ToHashSet();

        // The pass clock (`now`) is captured before fetch and history parsing,
        // so a client that syncs while this pass runs gets a cursor ahead of
        // it. New rows and tombstones carry the write clock instead, or they
        // would fall behind that cursor and never reach /v1/changes.
        var commitNow = DateTimeOffset.UtcNow;

        var categories = await db.Categories.ToListAsync(ct);
        var allApps = await db.Apps.ToListAsync(ct);
        // Extra packages of a multi-app repo are enrich-created children; they
        // share their root's URL and must never take part in list matching or
        // staling. Only the root rows are the list's rows.
        var apps = allApps.Where(a => a.RootAppId is null).ToList();
        var tombstones = await db.RemovedApps.ToListAsync(ct);
        // An active date override owns its column. Skipping the history refresh
        // for it keeps the operator value from flickering mid-pass and from
        // bumping updated_at through the summary interceptor every pass; the
        // applier re-asserts and restores it.
        var dateOverrides = await db.AppOverrides.AsNoTracking()
            .Where(o => o.Field == AppOverrideFields.AddedAtName || o.Field == AppOverrideFields.ListUpdatedAtName)
            .Select(o => new { o.AppSlug, o.Field, o.DeletedAt })
            .ToListAsync(ct);
        var addedAtProtected = dateOverrides
            .Where(o => o.DeletedAt == null && o.Field == AppOverrideFields.AddedAtName)
            .Select(o => o.AppSlug)
            .ToHashSet(StringComparer.Ordinal);
        var listUpdatedAtProtected = dateOverrides
            .Where(o => o.DeletedAt == null && o.Field == AppOverrideFields.ListUpdatedAtName)
            .Select(o => o.AppSlug)
            .ToHashSet(StringComparer.Ordinal);
        // A soft-deleted override hands the column back to history exactly, so
        // slugs that ever owned one must not go through the min/max guard
        // below or the removed operator value would stick forever.
        var addedAtRestorable = dateOverrides
            .Where(o => o.Field == AppOverrideFields.AddedAtName)
            .Select(o => o.AppSlug)
            .ToHashSet(StringComparer.Ordinal);
        var listUpdatedAtRestorable = dateOverrides
            .Where(o => o.Field == AppOverrideFields.ListUpdatedAtName)
            .Select(o => o.AppSlug)
            .ToHashSet(StringComparer.Ordinal);
        // Variants own slugs too, so root slug generation must avoid them.
        var usedSlugs = new HashSet<string>(
            categories.Select(c => c.Slug).Concat(allApps.Select(a => a.Slug)), StringComparer.Ordinal);

        // Id → category for rows loaded from the DB (navigations aren't included).
        var categoriesById = categories.Where(c => c.Id != 0).ToDictionary(c => c.Id);

        var added = 0;
        var updated = 0;
        var warnings = new List<CatalogWarning>();
        // (listing, url, categoryId) pairs present in the parse, anything else
        // stored under a synced listing is stale.
        var parsedKeys = new HashSet<(Listing, string, long)>();
        var parsedLocations = CollectLocations(docs);
        // URLs present in the parse (order independent), used to tell a row
        // that is leaving the list from one that is merely being adopted.
        var parsedUrls = CollectUrls(docs);
        // The source lists some apps under two categories. Keep the first
        // occurrence so the catalog holds one row per (listing, url); later
        // occurrences are left out and any existing duplicate rows go stale.
        var seenEntries = new HashSet<(Listing, string)>();

        // Renamed headings first: FindOrCreateCategory matches by name, so a
        // heading the parse dropped would orphan its old row (slug and links
        // dead) beside a fresh one.
        ApplyCategoryRenames(categories, apps, docs);

        foreach (var doc in docs)
        {
            var listing = MapListing(doc.ListingName);
            foreach (var parsed in doc.Categories)
            {
                // Only the Apps section is ingested; Development libraries
                // and Miscellaneous content (flows, CLI tools) are left out.
                if (MapSection(parsed.Section) != CategorySection.Apps)
                {
                    continue;
                }

                var category = FindOrCreateCategory(categories, usedSlugs, parsed);
                var type = MapType(category.Section, parsed.Name, parsed.Subcategory);
                foreach (var entry in parsed.Entries)
                {
                    UpsertEntry(apps, tombstones, categories, categoriesById, usedSlugs, parsedKeys, parsedLocations,
                        parsedUrls, seenEntries, warnings,
                        addedAtProtected, listUpdatedAtProtected, addedAtRestorable, listUpdatedAtRestorable,
                        listing, category, type, entry, parent: null, history, now, commitNow, ref added, ref updated);
                }
            }
        }

        // One-time heal for rows mangled before the retire sweep excluded
        // retired rows: each repeat pass appended another -retired suffix and
        // tombstoned the intermediate name. Collapse those back to a single
        // suffix anchored on the tombstoned original; fresh passes are
        // idempotent so the names stay put afterwards.
        RepairMangledRetiredSlugs(allApps, tombstones, usedSlugs);

        var stale = apps
            .Where(a => !a.Retired && syncedListings.Contains(a.Listing)
                && !parsedKeys.Contains((a.Listing, a.Url, EffectiveCategoryId(a, categories))))
            .ToList();
        // Retire threshold: rows holding install history are hidden but kept,
        // so their totals and daily/version rows survive for restore/migrate.
        var staleIds = stale.Where(a => a.Id != 0).Select(a => a.Id).ToHashSet();
        var withDayHistory = staleIds.Count == 0
            ? new HashSet<long>()
            : await db.AppInstallDays.AsNoTracking()
                .Where(d => staleIds.Contains(d.AppId))
                .Select(d => d.AppId)
                .Concat(db.AppVersionInstallDays.AsNoTracking()
                    .Where(d => staleIds.Contains(d.AppId))
                    .Select(d => d.AppId))
                .ToHashSetAsync(ct);
        var retiring = stale
            .Where(a => a.Id != 0 && !a.Retired && (a.InstallCount > 0 || withDayHistory.Contains(a.Id)))
            .ToList();
        var deleting = stale.Except(retiring).ToList();
        // Original slugs: tombstones and the removed list name, before the
        // retire rename frees them.
        var retiringSlugs = retiring.Select(a => a.Slug).ToList();
        var removedSlugs = deleting.Select(a => a.Slug).Concat(retiringSlugs).ToList();

        WriteTombstones(tombstones, retiring, commitNow);

        var retiredIds = retiring.Select(a => a.Id).ToHashSet();
        foreach (var app in retiring)
        {
            RetireApp(app, usedSlugs, commitNow);
        }

        // Retiree variants stay with their root: the root is never removed,
        // so no DB cascade fires and each child keeps its downloads, history
        // and freed slug. Only variants of hard-deleted roots are tombstoned.
        var deletedIds = deleting.Where(a => a.Id != 0).Select(a => a.Id).ToHashSet();
        foreach (var variant in allApps.Where(a => a.RootAppId is { } rootId && retiredIds.Contains(rootId) && !a.Retired))
        {
            RetireApp(variant, usedSlugs, commitNow);
        }

        WriteTombstones(tombstones, deleting, commitNow);
        WriteTombstones(
            tombstones,
            allApps.Where(a => a.RootAppId is { } rootId && deletedIds.Contains(rootId)).ToList(),
            commitNow);

        // Variants copy their root's listing once at creation and never take
        // part in list matching, so a root that switched listings this pass
        // would otherwise leave its children served under the old listing.
        var liveRoots = apps
            .Where(a => a.Id != 0 && !deletedIds.Contains(a.Id) && !retiredIds.Contains(a.Id))
            .ToDictionary(a => a.Id);
        foreach (var variant in allApps)
        {
            if (variant.RootAppId is not { } rootId
                || !liveRoots.TryGetValue(rootId, out var root)
                || variant.Listing == root.Listing)
            {
                continue;
            }

            var left = variant.Listing;
            variant.Listing = root.Listing;
            // The change clock, so clients of the new listing gain the child
            // row and clients of the old one see it go.
            variant.UpdatedAt = commitNow;
            RecordListingDeparture(tombstones, variant, left, commitNow);
            if (root.Listing == Listing.ClosedSource)
            {
                ClearUsageReport(variant);
            }
        }

        db.Apps.RemoveRange(deleting);

        await db.SaveChangesAsync(ct);
        return new UpsertCounts(added, updated, deleting.Count + retiring.Count, removedSlugs, warnings);
    }

    /// <summary>
    /// Hides a stale row with install history without deleting it: the row
    /// keeps its id, totals and daily/version history for restore/migrate,
    /// and frees its slug so it blocks no future entry. Read paths already
    /// drop excluded rows; the tombstone (written before the rename, under
    /// the original slug) tells cached clients to delete their copy.
    /// Idempotent: an already retired row is left alone, so a repeated pass
    /// never appends another <c>-retired</c> suffix.
    /// </summary>
    private static void RetireApp(App app, HashSet<string> usedSlugs, DateTimeOffset commitNow)
    {
        if (app.Retired)
        {
            return;
        }

        usedSlugs.Remove(app.Slug);
        app.Slug = UniqueSlug(usedSlugs, app.Slug + RetiredSlugSuffix);
        app.Retired = true;
        app.Availability = Availability.Excluded;
        app.ExcludedReason = RetiredReason;
        app.UpdatedAt = commitNow;
    }

    /// <summary>
    /// Original slug of a retired row, derived by stripping the retire
    /// suffix (<c>-retired</c> plus the <see cref="UniqueSlug"/> counter).
    /// Null when the slug was never freed by <see cref="RetireApp"/>.
    /// </summary>
    private static string? RetiredSlugOriginal(string slug)
    {
        var idx = slug.LastIndexOf(RetiredSlugSuffix, StringComparison.Ordinal);
        if (idx <= 0)
        {
            return null;
        }

        var rest = slug[(idx + RetiredSlugSuffix.Length)..];
        if (rest.Length == 0)
        {
            return slug[..idx];
        }

        return rest[0] == '-' && rest[1..].All(char.IsAsciiDigit) ? slug[..idx] : null;
    }

    /// <summary>
    /// Chain of retire-suffix strippings for a slug, outermost first. A
    /// singly retired row yields one entry (its original); a row mangled by
    /// repeat retires yields one per appended suffix.
    /// </summary>
    private static List<string> RetiredSlugChain(string slug)
    {
        var chain = new List<string>();
        var current = RetiredSlugOriginal(slug);
        while (current is not null)
        {
            chain.Add(current);
            current = RetiredSlugOriginal(current);
        }

        return chain;
    }

    /// <summary>
    /// Collapses <c>-retired</c> suffix runs that repeat retires appended
    /// before the sweep excluded retired rows. The true original is the
    /// deepest stripping anchored by a tombstone under the same listing
    /// (falling back to the deepest stripping for rows like variants that
    /// retire without a tombstone); a singly retired row already matches
    /// its normalized name and is left alone. Intermediate tombstones for
    /// the mangled names are dropped when no live row holds them, keeping
    /// only the original clients cached.
    /// </summary>
    private void RepairMangledRetiredSlugs(
        List<App> allApps, List<RemovedApp> tombstones, HashSet<string> usedSlugs)
    {
        var liveSlugs = allApps
            .Where(a => !a.Retired)
            .Select(a => a.Slug)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var app in allApps.Where(a => a.Retired))
        {
            var chain = RetiredSlugChain(app.Slug);
            if (chain.Count < 2)
            {
                continue;
            }

            string? original = null;
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                if (tombstones.Any(t => t.Slug == chain[i] && t.Listing == app.Listing))
                {
                    original = chain[i];
                    break;
                }
            }

            original ??= chain[^1];
            var normalizedBase = original + RetiredSlugSuffix;
            if (app.Slug == normalizedBase)
            {
                continue;
            }

            usedSlugs.Remove(app.Slug);
            app.Slug = UniqueSlug(usedSlugs, normalizedBase);
            foreach (var candidate in chain)
            {
                if (candidate == original || liveSlugs.Contains(candidate))
                {
                    continue;
                }

                var spurious = tombstones.FirstOrDefault(t => t.Slug == candidate && t.Listing == app.Listing);
                if (spurious is not null)
                {
                    tombstones.Remove(spurious);
                    db.RemovedApps.Remove(spurious);
                }
            }
        }
    }

    /// <summary>
    /// Records one tombstone per deleted row (refreshing any existing row
    /// for the slug) so <c>GET /v1/changes removed[]</c> stays correct.
    /// </summary>
    private void WriteTombstones(List<RemovedApp> tombstones, List<App> stale, DateTimeOffset removedAt)
    {
        foreach (var app in stale)
        {
            var existing = tombstones.FirstOrDefault(t => t.Slug == app.Slug);
            if (existing is null)
            {
                existing = new RemovedApp { Slug = app.Slug };
                tombstones.Add(existing);
                db.RemovedApps.Add(existing);
            }

            existing.Name = app.Name;
            existing.Listing = app.Listing;
            existing.RemovedAt = removedAt;
        }
    }

    /// <summary>
    /// Records (or refreshes) the tombstone for a listing a live row just left,
    /// so clients that only follow that listing drop it while clients of the
    /// new listing keep the row. Slugs are unique in <c>removed_apps</c>, so a
    /// tombstone naming the listing the row just re-entered is cleared instead,
    /// the same way a re-added slug clears its own.
    /// </summary>
    private void RecordListingDeparture(
        List<RemovedApp> tombstones, App app, Listing left, DateTimeOffset removedAt)
    {
        var existing = tombstones.FirstOrDefault(t => t.Slug == app.Slug);
        if (existing is not null && existing.Listing == app.Listing)
        {
            tombstones.Remove(existing);
            db.RemovedApps.Remove(existing);
            return;
        }

        if (existing is null)
        {
            existing = new RemovedApp { Slug = app.Slug };
            tombstones.Add(existing);
            db.RemovedApps.Add(existing);
        }

        existing.Name = app.Name;
        existing.Listing = left;
        existing.RemovedAt = removedAt;
    }

    /// <summary>
    /// Drops the stored AI source report (report columns plus the generation
    /// markers) so the row reads as never analyzed. A closed-source entry
    /// publishes no source for the agent to read, so text generated from the
    /// revision that was still public would keep serving code that is gone;
    /// clearing the release ref also keeps a later analysis from being skipped
    /// as already analyzed.
    /// </summary>
    private static void ClearUsageReport(App app)
    {
        app.UsageShort = null;
        app.UsageMarkdown = null;
        app.UsageMarkdownUsage = null;
        app.UsageMarkdownApiUsage = null;
        app.UsageMarkdownNotableDetails = null;
        app.UsageAnalyzedAt = null;
        app.UsageModel = null;
        app.UsageCommit = null;
        app.UsageReleaseRef = null;
        app.UsagePromptVersion = 0;
        app.UsageAnalysisVersion = 0;
    }

    private static HashSet<Location> CollectLocations(List<ParsedDocument> docs)
    {
        var set = new HashSet<Location>();
        foreach (var doc in docs)
        {
            var listing = MapListing(doc.ListingName);
            foreach (var cat in doc.Categories)
            {
                var section = MapSection(cat.Section);
                if (section != CategorySection.Apps)
                {
                    continue;
                }

                CollectEntries(set, listing, section, cat.Name, cat.Subcategory, cat.Entries);
            }
        }

        return set;
    }

    private static HashSet<(Listing, string)> CollectUrls(List<ParsedDocument> docs)
    {
        var set = new HashSet<(Listing, string)>();
        foreach (var doc in docs)
        {
            var listing = MapListing(doc.ListingName);
            foreach (var cat in doc.Categories)
            {
                if (MapSection(cat.Section) != CategorySection.Apps)
                {
                    continue;
                }

                CollectUrls(set, listing, cat.Entries);
            }
        }

        return set;
    }

    private static void CollectUrls(HashSet<(Listing, string)> set, Listing listing, List<ParsedEntry> entries)
    {
        foreach (var e in entries)
        {
            set.Add((listing, e.Url));
            CollectUrls(set, listing, e.Children);
        }
    }

    private static void CollectEntries(
        HashSet<Location> set, Listing listing, CategorySection section,
        string name, string? sub, List<ParsedEntry> entries)
    {
        foreach (var e in entries)
        {
            set.Add(new Location(listing, e.Url, section, name, sub));
            CollectEntries(set, listing, section, name, sub, e.Children);
        }
    }

    /// <summary>
    /// Category id usable before <c>SaveChanges</c>: tracked <c>Added</c> rows
    /// still carry temporary keys, so resolve those via the tracked instance.
    /// Must stay consistent with <see cref="ParsedCategoryKey"/>.
    /// </summary>
    private static long EffectiveCategoryId(App app, List<Category> categories)
    {
        if (app.Category is not null)
        {
            var idx = categories.IndexOf(app.Category);
            if (idx >= 0)
            {
                return categories[idx].Id != 0
                    ? categories[idx].Id
                    // EF leaves the dependent's FK at its old value while the
                    // principal key is still zero, so for a category created
                    // this pass only the tracked instance identifies it. The
                    // parse keys on the same instance via ParsedCategoryKey.
                    : ParsedCategoryKey(app.Category);
            }

            return app.CategoryId != 0 ? app.CategoryId : ParsedCategoryKey(app.Category);
        }

        return app.CategoryId;
    }

    private static long ParsedCategoryKey(Category category) =>
        category.Id != 0 ? category.Id : category.GetHashCode();

    private Category FindOrCreateCategory(
        List<Category> categories, HashSet<string> usedSlugs, ParsedCategory parsed)
    {
        var section = MapSection(parsed.Section);

        Category? parent = null;
        if (parsed.Subcategory is not null)
        {
            parent = categories.FirstOrDefault(c =>
                    c.Section == section && c.Name == parsed.Name && IsSameCategoryParent(c, null))
                ?? CreateCategory(categories, usedSlugs, section, parsed.Name, parsed.Name, parent: null);
        }

        var name = parsed.Subcategory ?? parsed.Name;
        return categories.FirstOrDefault(c =>
                c.Section == section && c.Name == name && IsSameCategoryParent(c, parent))
            ?? CreateCategory(categories, usedSlugs, section, name, parsed.Slug, parent);
    }

    /// <summary>
    /// Parent comparison that works for persisted rows (real ids) and for
    /// rows created earlier in this same pass (reference equality, since
    /// temporary keys are all zero).
    /// </summary>
    private static bool IsSameCategoryParent(Category candidate, Category? parent) =>
        ReferenceEquals(candidate.Parent, parent)
        || (parent is null ? candidate.ParentId is null
            : parent.Id != 0 && candidate.ParentId == parent.Id);

    private Category CreateCategory(
        List<Category> categories, HashSet<string> usedSlugs,
        CategorySection section, string name, string slugBase, Category? parent)
    {
        var category = new Category
        {
            Name = name,
            Slug = UniqueSlug(usedSlugs, Slug.Slugify(slugBase)),
            Section = section,
            Parent = parent,
        };
        categories.Add(category);
        db.Categories.Add(category);
        return category;
    }

    /// <summary>
    /// A heading renamed in the list has no name left for FindOrCreateCategory
    /// to match, which used to orphan the old row (empty, its slug dead to
    /// every cached link and filter) beside a fresh one. A heading that
    /// vanished and one that appeared in the same scope while sharing the
    /// vanished row's entry URLs is the same category, so the row is renamed
    /// in place: id, slug and parent stay put, and apps keep their category
    /// without touching a single row. Detection that does not fire falls back
    /// to create-new, which still keeps the apps via move reuse.
    /// </summary>
    private static void ApplyCategoryRenames(
        List<Category> categories, List<App> apps, List<ParsedDocument> docs)
    {
        var parsedTop = new Dictionary<(CategorySection Section, string Name), HashSet<string>>();
        var parsedSub = new Dictionary<(CategorySection Section, string Parent, string Name), HashSet<string>>();
        foreach (var doc in docs)
        {
            foreach (var parsed in doc.Categories)
            {
                var section = MapSection(parsed.Section);
                if (section != CategorySection.Apps)
                {
                    continue;
                }

                var urls = new HashSet<string>(StringComparer.Ordinal);
                CollectEntryUrls(urls, parsed.Entries);
                if (parsed.Subcategory is { } sub)
                {
                    Bucket(parsedSub, (section, parsed.Name, sub)).UnionWith(urls);
                }
                else
                {
                    Bucket(parsedTop, (section, parsed.Name)).UnionWith(urls);
                }
            }
        }

        // Top level first: the sub pass resolves parents by name, so it finds
        // the rows renamed here.
        foreach (var section in parsedTop.Keys.Select(k => k.Section)
                     .Concat(parsedSub.Keys.Select(k => k.Section)).Distinct())
        {
            var existing = categories.Where(c => c.Section == section && c.ParentId is null).ToList();
            var existingNames = existing.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            // A heading with only subheadings has no top-level ParsedCategory
            // of its own, yet is still present through its children.
            var present = parsedTop.Keys.Where(k => k.Section == section).Select(k => k.Name)
                .Concat(parsedSub.Keys.Where(k => k.Section == section).Select(k => k.Parent))
                .ToHashSet(StringComparer.Ordinal);

            var appeared = parsedTop
                .Where(kv => kv.Key.Section == section && !existingNames.Contains(kv.Key.Name))
                .Select(kv => (Name: kv.Key.Name, Urls: kv.Value))
                .ToList();
            var vanished = existing
                .Where(c => !present.Contains(c.Name))
                .Select(c => (Row: c, Urls: RowUrls(apps, c)))
                .ToList();
            RenameBySharedUrls(appeared, vanished);
        }

        // Subheadings pair per parent row, renamed parents included.
        foreach (var group in parsedSub.GroupBy(kv => (kv.Key.Section, kv.Key.Parent)))
        {
            var parentRow = categories.FirstOrDefault(c =>
                c.Section == group.Key.Section && c.ParentId is null && c.Name == group.Key.Parent);
            if (parentRow is null)
            {
                continue; // The parent is new, so its subheadings cannot be renames.
            }

            var existingSubs = categories.Where(c => c.ParentId == parentRow.Id).ToList();
            var existingNames = existingSubs.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            var present = group.Select(kv => kv.Key.Name).ToHashSet(StringComparer.Ordinal);
            var appeared = group
                .Where(kv => !existingNames.Contains(kv.Key.Name))
                .Select(kv => (Name: kv.Key.Name, Urls: kv.Value))
                .ToList();
            var vanished = existingSubs
                .Where(c => !present.Contains(c.Name))
                .Select(c => (Row: c, Urls: RowUrls(apps, c)))
                .ToList();
            RenameBySharedUrls(appeared, vanished);
        }
    }

    /// <summary>
    /// Pairs each appeared heading with the vanished row sharing entry URLs
    /// (strictly more than zero, or it is a delete plus a create) and renames
    /// the row in place. Greedy in parse order, one row per heading.
    /// </summary>
    private static void RenameBySharedUrls(
        List<(string Name, HashSet<string> Urls)> appeared,
        List<(Category Row, HashSet<string> Urls)> vanished)
    {
        var claimed = new HashSet<Category>();
        foreach (var (name, urls) in appeared)
        {
            Category? best = null;
            var bestOverlap = 0;
            foreach (var (row, rowUrls) in vanished)
            {
                if (claimed.Contains(row))
                {
                    continue;
                }

                var overlap = rowUrls.Count(urls.Contains);
                if (overlap > bestOverlap)
                {
                    bestOverlap = overlap;
                    best = row;
                }
            }

            if (best is not null)
            {
                claimed.Add(best);
                best.Name = name;
            }
        }
    }

    private static HashSet<string> Bucket<T>(Dictionary<T, HashSet<string>> map, T key)
        where T : notnull
    {
        if (!map.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            map[key] = set;
        }

        return set;
    }

    private static HashSet<string> RowUrls(List<App> apps, Category row) =>
        apps.Where(a => a.CategoryId == row.Id).Select(a => a.Url).ToHashSet(StringComparer.Ordinal);

    private static void CollectEntryUrls(HashSet<string> urls, List<ParsedEntry> entries)
    {
        foreach (var e in entries)
        {
            urls.Add(e.Url);
            CollectEntryUrls(urls, e.Children);
        }
    }

    private void UpsertEntry(
        List<App> apps, List<RemovedApp> tombstones, List<Category> categories, Dictionary<long, Category> categoriesById,
        HashSet<string> usedSlugs,
        HashSet<(Listing, string, long)> parsedKeys, HashSet<Location> parsedLocations,
        HashSet<(Listing, string)> parsedUrls, HashSet<(Listing, string)> seenEntries,
        List<CatalogWarning> warnings,
        HashSet<string> addedAtProtected, HashSet<string> listUpdatedAtProtected,
        HashSet<string> addedAtRestorable, HashSet<string> listUpdatedAtRestorable,
        Listing listing, Category category, AppType type,
        ParsedEntry entry, App? parent,
        IReadOnlyDictionary<string, EntryHistory> history,
        DateTimeOffset now, DateTimeOffset commitNow, ref int added, ref int updated)
    {
        if (!seenEntries.Add((listing, entry.Url)))
        {
            return;
        }
        var inCategory = apps
            .Where(a => a.Listing == listing && a.Url == entry.Url && IsSameCategory(a, category))
            .ToList();
        App? match = inCategory.Count switch
        {
            // Same URL listed twice under one category shouldn't happen, but
            // prefer the same-name row instead of crashing if it does.
            > 1 => inCategory.FirstOrDefault(a => a.Name == entry.Name) ?? inCategory[0],
            1 => inCategory[0],
            _ => FindMoveTarget(apps, categoriesById, parsedLocations, listing, category, entry),
        };

        history.TryGetValue(entry.Url, out var h);
        var baseSlug = Slug.Slugify(entry.Name);
        var created = false;

        // URL-change adoption runs before the clash guard: a rename that also
        // moved the repo keeps the row, its slug, its stats and its overrides.
        var adoptionMatches = 0;
        if (match is null)
        {
            var (adopted, matched) = FindAdoptionTarget(apps, parsedUrls, listing, entry);
            match = adopted;
            adoptionMatches = matched;
        }

        // An entry that switched lists carries the same URL, but adoption only
        // looks inside one listing, so without this the clash guard below would
        // keep the old listing's row and drop the entry from the new listing.
        if (match is null)
        {
            match = FindListingMoveTarget(apps, parsedUrls, listing, entry);
        }

        if (match is null)
        {
            var clash = FindSlugClash(apps, parsedUrls, entry.Slug);
            if (clash is not null)
            {
                // Keep the row that owns the slug instead of forking the app
                // into a suffixed duplicate nobody would find. Sparing it from
                // the stale sweep keeps its stats and overrides; the operator
                // decides the outcome.
                parsedKeys.Add((clash.Listing, clash.Url, EffectiveCategoryId(clash, categories)));
                warnings.Add(new CatalogWarning(
                    "slug_clash", clash.Id, clash.Slug,
                    $"New entry '{entry.Name}' ({entry.Url}) wants slug '{entry.Slug}' " +
                    $"held by '{clash.Name}' ({clash.Url}); kept the existing entry."));
                return;
            }

            if (adoptionMatches > 1)
            {
                warnings.Add(new CatalogWarning(
                    "ambiguous_identity", null, entry.Slug,
                    $"Entry '{entry.Name}' ({entry.Url}) matches {adoptionMatches} rows that left the list; imported it as a new entry."));
            }

            match = new App
            {
                Name = entry.Name,
                Slug = UniqueSlug(usedSlugs, entry.Slug),
                Url = entry.Url,
                Description = entry.Description,
                License = entry.License,
                Listing = listing,
                Type = type,
                IsRecommended = entry.IsRecommended,
                HasPaid = entry.HasPaid,
                HasIap = entry.HasIap,
                HasAds = entry.HasAds,
                TrialDays = entry.TrialDays,
                RequiresRoot = entry.RequiresRoot,
                SourceUrl = entry.SourceUrl,
                Category = category,
                Parent = parent,
                AddedAt = h?.AddedAt ?? now,
                ListUpdatedAt = h?.UpdatedAt,
                // Change clock, so the write time: a first-seen row must be
                // newer than any cursor already handed to a client.
                UpdatedAt = commitNow,
            };
            apps.Add(match);
            db.Apps.Add(match);
            created = true;
            added++;

            // Resurrection: the slug is live again, so a tombstone from an
            // earlier deletion no longer applies (otherwise /v1/changes would
            // report the slug as both removed and added).
            var tombstone = tombstones.FirstOrDefault(t => t.Slug == match.Slug);
            if (tombstone is not null)
            {
                tombstones.Remove(tombstone);
                db.RemovedApps.Remove(tombstone);
            }
        }
        else
        {
            var leftListing = match.Listing;
            var urlChanged = match.Url != entry.Url;
            var changed = match.Listing != listing
                || match.Name != entry.Name
                || urlChanged
                || match.Description != entry.Description
                || match.License != entry.License
                || match.SourceUrl != entry.SourceUrl
                || match.Type != type
                || match.IsRecommended != entry.IsRecommended
                || match.HasPaid != entry.HasPaid
                || match.HasIap != entry.HasIap
                || match.HasAds != entry.HasAds
                || match.TrialDays != entry.TrialDays
                || match.RequiresRoot != entry.RequiresRoot
                || !IsSameCategory(match, category)
                || !IsSameAppParent(match, parent);

            match.Name = entry.Name;
            match.Url = entry.Url;
            match.Description = entry.Description;
            match.License = entry.License;
            match.SourceUrl = entry.SourceUrl;
            match.Type = type;
            match.IsRecommended = entry.IsRecommended;
            match.HasPaid = entry.HasPaid;
            match.HasIap = entry.HasIap;
            match.HasAds = entry.HasAds;
            match.TrialDays = entry.TrialDays;
            match.RequiresRoot = entry.RequiresRoot;
            match.Listing = listing;
            match.Category = category;
            match.Parent = parent;

            if (changed)
            {
                var ts = h?.UpdatedAt ?? commitNow;
                if (ts > match.UpdatedAt)
                {
                    match.UpdatedAt = ts;
                }
                else if (commitNow > match.UpdatedAt)
                {
                    // Silent commits are filtered out of the history, so a row
                    // moved by one carries a date older than its enrichment
                    // stamps. Fall back to the write clock: the change must
                    // still cross a client's /v1/changes cursor. `changed` only
                    // fires on a real write, so this cannot churn every pass.
                    match.UpdatedAt = commitNow;
                }

                updated++;
            }

            if (urlChanged)
            {
                // The repo moved: the recorded release state belongs to the
                // old URL, so force a re-enrichment in this same pass (the
                // upsert saves before due selection runs) instead of serving
                // the old owner's artifacts until the recheck window lapses.
                match.LastCheckedAt = null;
                match.LastError = null;
                match.EnrichEtag = null;
                match.ScreenshotsCheckedAt = null;
            }

            if (match.Retired)
            {
                // The entry is back on the list: revive the row with its id,
                // totals and history intact, and reclaim the tombstoned slug
                // when it is still free. A taken slug keeps the freed name
                // and is reported like any other clash; unlist/ARCHIVED and
                // the Shizuku gate re-apply afterwards when they still hold.
                match.Retired = false;
                var original = RetiredSlugOriginal(match.Slug);
                var tombstone = original is null ? null : tombstones.FirstOrDefault(t =>
                    t.Slug == original && t.Listing == match.Listing);
                if (original is not null && tombstone is not null && !usedSlugs.Contains(original))
                {
                    usedSlugs.Remove(match.Slug);
                    match.Slug = original;
                    usedSlugs.Add(original);
                    tombstones.Remove(tombstone);
                    db.RemovedApps.Remove(tombstone);
                }
                else if (original is not null && tombstone is not null)
                {
                    warnings.Add(new CatalogWarning(
                        "slug_clash", match.Id, match.Slug,
                        $"Restored entry '{entry.Name}' ({entry.Url}) could not reclaim slug '{original}'; kept the freed name."));
                }

                match.ExcludedReason = null;
                match.LastCheckedAt = null; // force re-enrichment (re-classifies availability)
                match.LastError = null;
                match.UpdatedAt = commitNow;
                updated++;
            }

            if (leftListing != listing)
            {
                // The row left a listing: its clients only learn that from a
                // tombstone, because the row itself now rides in the other
                // listing's buckets.
                RecordListingDeparture(tombstones, match, leftListing, commitNow);

                if (listing == Listing.ClosedSource)
                {
                    ClearUsageReport(match);
                }
            }

            // History is authoritative for both the introduction and the
            // list-change dates (silent commits already filtered out), and
            // refreshes them even when the parsed entry itself is unchanged.
            // An active override wins instead: the applier owns that column.
            // A removed override restores the exact history date; otherwise
            // min/max keep an adopted row's original dates when the new URL's
            // history starts later (added) or keeps an older last edit.
            if (h is not null)
            {
                if (!addedAtProtected.Contains(match.Slug))
                {
                    match.AddedAt = addedAtRestorable.Contains(match.Slug) || h.AddedAt < match.AddedAt
                        ? h.AddedAt
                        : match.AddedAt;
                }

                if (!listUpdatedAtProtected.Contains(match.Slug))
                {
                    match.ListUpdatedAt = listUpdatedAtRestorable.Contains(match.Slug)
                        ? h.UpdatedAt
                        : match.ListUpdatedAt is { } existing && existing > h.UpdatedAt
                            ? existing
                            : h.UpdatedAt;
                }
            }
        }

        var slugOwner = FindLiveSlugOwner(apps, parsedUrls, match, baseSlug);
        if (match.Slug != baseSlug && (created || entry.Slug != baseSlug || slugOwner is not null))
        {
            var reason = slugOwner is null
                ? $"'{baseSlug}' is already in use"
                : $"'{baseSlug}' is held by '{slugOwner.Name}' ({slugOwner.Url})";
            warnings.Add(new CatalogWarning(
                "slug_collision", match.Id == 0 ? null : match.Id, match.Slug,
                $"Entry '{entry.Name}' ({entry.Url}) uses slug '{match.Slug}' because {reason}."));
        }

        parsedKeys.Add((listing, match.Url, ParsedCategoryKey(category)));

        foreach (var child in entry.Children)
        {
            UpsertEntry(apps, tombstones, categories, categoriesById, usedSlugs, parsedKeys, parsedLocations,
                parsedUrls, seenEntries, warnings,
                addedAtProtected, listUpdatedAtProtected, addedAtRestorable, listUpdatedAtRestorable,
                listing, category, type, child, parent: match, history, now, commitNow, ref added, ref updated);
        }
    }

    /// <summary>
    /// URL-change adoption: exactly one root row in this listing lost its URL
    /// from the parse and matches the entry by name, or by author plus
    /// description (a rename that also moved the repo). Zero matches means a
    /// genuinely new entry; several matches stay untouched and are reported.
    /// </summary>
    private static (App? Target, int Matches) FindAdoptionTarget(
        List<App> apps, HashSet<(Listing, string)> parsedUrls, Listing listing, ParsedEntry entry)
    {
        var candidates = apps
            .Where(a => a.Id != 0 && a.Listing == listing && !parsedUrls.Contains((a.Listing, a.Url)))
            .Where(a => MatchesEntry(a, entry))
            .ToList();
        return candidates.Count == 1 ? (candidates[0], 1) : (null, candidates.Count);
    }

    private static bool MatchesEntry(App app, ParsedEntry entry)
    {
        if (string.Equals(app.Name.Trim(), entry.Name.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // The author key is set by enrichment, so only enriched rows can match
        // this way; an identical description keeps the false-positive rate low
        // (cebian -> XGesture kept both name-independent columns).
        return app.AuthorKey is not null
            && app.AuthorKey == DeriveAuthorKey(entry.Url)
            && string.Equals(app.Description, entry.Description, StringComparison.Ordinal);
    }

    /// <summary>
    /// Author identity derived from an entry URL, mirroring the enrichment
    /// services so a pre-change row compares equal to its new URL.
    /// </summary>
    private static string? DeriveAuthorKey(string? url)
    {
        if (SourceClassifier.TryParseGitHubRepo(url, out var owner, out _))
        {
            return $"github:{owner.ToLowerInvariant()}";
        }

        if (SourceClassifier.TryParseGitLabRepo(url, out var projectPath))
        {
            var group = projectPath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return group is null ? null : $"gitlab:{group.ToLowerInvariant()}";
        }

        return null;
    }

    /// <summary>
    /// A live root row that owns the parsed slug while its own URL left the
    /// list: inserting the entry under a suffixed slug would bury the row that
    /// carries the install history, so it is kept and the entry is reported.
    /// </summary>
    private static App? FindSlugClash(List<App> apps, HashSet<(Listing, string)> parsedUrls, string slug) =>
        apps.FirstOrDefault(a => a.Id != 0 && a.Slug == slug && !parsedUrls.Contains((a.Listing, a.Url)));

    /// <summary>
    /// The live row currently on the list that owns the unsuffixed slug, if
    /// any. A row that left the parse does not count: it is about to be
    /// deleted or retired, which frees the name again.
    /// </summary>
    private static App? FindLiveSlugOwner(
        List<App> apps, HashSet<(Listing, string)> parsedUrls, App self, string slug) =>
        apps.FirstOrDefault(a => !ReferenceEquals(a, self)
            && a.Slug == slug
            && !a.Retired
            && parsedUrls.Contains((a.Listing, a.Url)));

    /// <summary>
    /// Listing move: exactly one root row of another listing carries this URL
    /// and that listing no longer parses it, so the entry switched lists
    /// (main &lt;-&gt; closed_source) instead of forking. The row is reused and
    /// its <c>listing</c> flips; a URL still listed in both files is a genuine
    /// per-listing duplicate and stays out of this.
    /// </summary>
    private static App? FindListingMoveTarget(
        List<App> apps, HashSet<(Listing, string)> parsedUrls, Listing listing, ParsedEntry entry)
    {
        var candidates = apps
            .Where(a => a.Id != 0
                && a.Listing != listing
                && a.Url == entry.Url
                && !parsedUrls.Contains((a.Listing, a.Url)))
            .ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// Move reuse: exactly one row carries this URL elsewhere in the listing
    /// <i>and</i> its old location is gone from the parse. When the old
    /// location is still listed the entry is a deliberate duplicate, return
    /// null so a new row is created instead of stealing the existing one.
    /// </summary>
    private static App? FindMoveTarget(
        List<App> apps, Dictionary<long, Category> categoriesById,
        HashSet<Location> parsedLocations,
        Listing listing, Category category, ParsedEntry entry)
    {
        var sameUrl = apps.Where(a => a.Listing == listing && a.Url == entry.Url).ToList();
        if (sameUrl.Count != 1)
        {
            return null;
        }

        var row = sameUrl[0];
        var rowCategory = row.Category ?? (categoriesById.TryGetValue(row.CategoryId, out var c) ? c : null);
        if (rowCategory is null)
        {
            return row; // Orphaned row; adopt it rather than duplicating.
        }

        if (!TryLocationKey(rowCategory, categoriesById, out var key))
        {
            return null; // Uncertain, never steal, create a new row.
        }

        var section = rowCategory.Section;
        return parsedLocations.Contains(new Location(listing, entry.Url, section, key.Name, key.Sub))
            ? null
            : row;
    }

    private static bool TryLocationKey(
        Category category, Dictionary<long, Category> byId, out (string Name, string? Sub) key)
    {
        if (category.Parent is not null)
        {
            key = (category.Parent.Name, category.Name);
            return true;
        }

        if (category.ParentId is null)
        {
            key = (category.Name, null);
            return true;
        }

        if (byId.TryGetValue(category.ParentId.Value, out var parent))
        {
            key = (parent.Name, category.Name);
            return true;
        }

        key = default;
        return false;
    }

    private static bool IsSameCategory(App app, Category category) =>
        ReferenceEquals(app.Category, category)
        || (category.Id != 0 && app.CategoryId == category.Id);

    private static bool IsSameAppParent(App app, App? parent) =>
        ReferenceEquals(app.Parent, parent)
        || (parent is null ? app.ParentId is null
            : parent.Id != 0 && app.ParentId == parent.Id);

    private static string UniqueSlug(HashSet<string> usedSlugs, string candidate)
    {
        if (usedSlugs.Add(candidate))
        {
            return candidate;
        }

        var i = 2;
        while (!usedSlugs.Add($"{candidate}-{i}"))
        {
            i++;
        }

        return $"{candidate}-{i}";
    }
}
