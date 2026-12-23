using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace WorkshopPublisher;

internal sealed class Publisher : IDisposable
{
    public static readonly string[] Visibilities = ["Private", "FriendsOnly", "Unlisted", "Public"];
    public static readonly string[] TagNames = ["Vehicle", "Helmet", "Weapon", "Sound", "Skin", "Multiplayer Compatible", "Host Enforced", "Client Side"];
    private readonly ReleaseSource releases;
    private readonly string mods;
    private readonly string journalRoot;
    private IWorkshop? workshop;
    private IWorkshop Steam => workshop ??= new SteamWorkshop();
    private PublishingJournal Journal => new(journalRoot, Steam.UserId);
    public string Root { get; }
    public IReadOnlyList<string> ReleaseNames => releases.ReleaseNames;
    public LocalBackups Backups => new(Path.Combine(journalRoot, "Backups"), mods);

    internal Publisher(string root, string? mods = null, string? journalRoot = null)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        releases = new ReleaseSource(Root);
        this.mods = mods ?? SteamInstallation.Mods;
        this.journalRoot = journalRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VTOLVRMods", "WorkshopPublisher");
    }

    public Task StageAsync(IReadOnlyList<string> names, Action<string> log) => releases.StageAsync(names, log);

    public async Task<LocalSync> ReviewLocalSyncAsync()
    {
        LocalSync.RequireGameClosed();
        var catalog = Inventory.Scan(Root, mods, ReleaseNames, "Local", null);
        var assets = catalog.Packages.Any(p => p.Installed != null && p.Version != null)
            ? await releases.ReleaseAssetsAsync() : new GitHubReleases("");
        return LocalSync.Review(Root, Backups, catalog.Packages, assets);
    }

    public async Task<LocalSync> ReviewRestoreAsync(string id)
    {
        LocalSync.RequireGameClosed();
        return LocalSync.ReviewRestore(Root, Backups, id, ReleaseNames, await releases.ReleaseAssetsAsync());
    }

    internal static string ListingNotes(Package package) =>
        $"Updated Workshop listing: {package.Changes.ToString().ToLowerInvariant()}.";

    public Task<string> NotesAsync(Package package, bool forceBinary = false) =>
        package.ListingChangeOnly && !forceBinary
            ? Task.FromResult(ListingNotes(package))
            : releases.NotesAsync(package);

    public async Task<Catalog> ScanAsync(bool offline, bool initialize = false)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (offline) return Inventory.Scan(Root, mods, ReleaseNames, "Offline", null);
        var catalog = await DiscoverAsync();
        var journal = Journal;
        var packages = catalog.Packages.Select(p =>
        {
            var record = journal.Read(p.Name);
            if (record is null) return p;
            if (record.Phase == Phase.Verified)
            {
                if (record.Id != p.Listing?.Id)
                    return p with { State = State.Blocked, BlockReason = $"Previously published as #{record.Id}. Check ownership and metadata." };
                return p;
            }
            if (record.Phase == Phase.Rejected && (!record.Request.Create || record.Id == null))
                return p with { Warning = (p.Warning + " Previous upload rejected: " + record.Error).Trim() };
            return p with { State = State.Blocked, BlockReason = record.Phase == Phase.Rejected
                ? $"Steam reserved #{record.Id}. Use retry {p.Name}, not a new listing."
                : $"Previous upload pending verification. Run verify {p.Name} before retrying." };
        }).ToArray();
        if (initialize)
        {
            for (int i = 0; i < packages.Length; i++)
            {
                var p = packages[i];
                try
                {
                    packages[i] = WorkshopMetadata.Initialize(Root, p);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
                {
                    packages[i] = p with { State = State.Blocked, BlockReason = $"Could not initialize workshop.json: {ex.Message}" };
                }
            }
        }
        return catalog with { Packages = packages };
    }

    private async Task<Catalog> DiscoverAsync() =>
        Inventory.Scan(Root, mods, ReleaseNames, Steam.Account, await Steam.DiscoverAsync());

    internal static Package Select(Catalog catalog, string name) =>
        catalog.Packages.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown package: {name}. Run status to see staged mods.");

    internal static void CheckText(string field, string value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0') || Encoding.UTF8.GetByteCount(value) > limit)
            throw new ArgumentException($"{field} must be 1–{limit} UTF-8 bytes without NUL characters.");
    }

    internal static string[] NormalizeTags(string[] tags)
    {
        if (tags.Length == 0 || tags.Any(t => !TagNames.Contains(t, StringComparer.OrdinalIgnoreCase)) ||
            tags.Distinct(StringComparer.OrdinalIgnoreCase).Count() != tags.Length)
            throw new ArgumentException($"Select at least one valid, unique Workshop tag: {string.Join(", ", TagNames)}.");
        string[] normalized = tags.Select(t => TagNames.First(n => n.Equals(t, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (normalized.Contains("Host Enforced") && normalized.Contains("Client Side"))
            throw new ArgumentException("Choose either Host Enforced or Client Side, not both.");
        return normalized;
    }

    internal static FileInfo Thumbnail(string path)
    {
        var image = new FileInfo(path);
        if (!image.Exists || image.Extension.ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png") ||
            image.Length is <= 0 or >= 1048576 || image.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException($"Thumbnail must be a local JPG or PNG smaller than 1 MiB: {path}");
        return image;
    }

    internal static void ValidateImage(string path)
    {
        using var stream = Thumbnail(path).OpenRead();
        ValidateImage(stream);
    }

    private static void ValidateImage(FileStream stream)
    {
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
        bool png = Path.GetExtension(stream.Name).Equals(".png", StringComparison.OrdinalIgnoreCase);
        if (png ? decoder is not PngBitmapDecoder : decoder is not JpegBitmapDecoder)
            throw new InvalidDataException("Thumbnail format must match its JPG or PNG extension.");
    }

    internal static Request Normalize(Request request, bool allowOlder)
    {
        var p = request.Package;
        if (request.Create ? p.State != State.New || p.Listing != null : !p.CanUpdate || p.Listing == null)
            throw new InvalidOperationException($"{p.Name}: {p.BlockReason ?? (request.Create ? "Already on Steam; use publish." : "No matched listing. Use create explicitly for a new mod.")}");
        if (request.ForceBinary && request.Create)
            throw new ArgumentException("Force binary update applies only to existing Workshop items.");
        request = request.WithMetadata();
        bool edits = request.Title != null || request.Description != null || request.Preview != null ||
            request.Visibility != null || request.Tags != null;
        bool listingOnly = !request.Create && !request.ForceBinary && edits && p.ContentState is State.Unverified or State.Current;
        if (!request.ForceBinary && p.ListingChangeOnly && !edits)
            throw new InvalidOperationException($"{p.Name}: no listing changes selected. Refresh or deselect this item.");
        if (!listingOnly && p.IsOlder && !allowOlder) throw new InvalidOperationException($"{p.Name}: {p.Warning} Stage a newer release or explicitly allow older builds.");
        string? visibility = request.Visibility;
        if (request.Create && visibility is not (null or "Private")) throw new ArgumentException("New items must start private.");
        if (visibility != null && !Visibilities.Contains(visibility)) throw new ArgumentException("Invalid visibility: " + visibility);
        var next = request with
        {
            Notes = ChangeNotes.Plain(request.Notes),
            Title = request.Title ?? (request.Create ? p.Title : null),
            Description = request.Description ?? (request.Create ? p.Description : null),
            Preview = request.Preview ?? (request.Create ? p.Preview : null),
            Tags = request.Tags ?? (request.Create ? p.Tags : null),
            Visibility = request.Create ? "Private" : visibility,
            ApplyMetadata = false, ListingOnly = listingOnly
        };
        CheckText(p.Name + ": change notes", next.Notes, 7999);
        if (!listingOnly) CheckText(p.Name + ": loader metadata", p.Metadata, 4999);
        if (next.Title != null) CheckText(p.Name + ": title", next.Title, 128);
        if (next.Description != null) CheckText(p.Name + ": description", next.Description, 7999);
        if (next.Tags != null) next = next with { Tags = NormalizeTags(next.Tags) };
        if (next.Preview != null)
        {
            var image = Thumbnail(next.Preview);
            using var stream = image.OpenRead();
            ValidateImage(stream);
            stream.Position = 0;
            string hash = Convert.ToHexString(SHA256.HashData(stream));
            stream.Position = 0;
            string previewId = Convert.ToHexString(SHA1.HashData(stream));
            if ((request.PreviewHash != null && hash != request.PreviewHash) ||
                (p.Source != null && image.FullName == p.Preview && previewId != p.Source.PreviewId))
                throw new InvalidOperationException($"{p.Name}: thumbnail changed after review. Review the new image before publishing.");
            next = next with { Preview = image.FullName, PreviewHash = hash, PreviewId = previewId };
        }
        else if (request.Create) throw new ArgumentException($"{p.Name}: choose a thumbnail for the new listing.");
        return next;
    }

    internal static string Describe(Request r)
    {
        string target = r.Reservation != null ? $"RESUME PRIVATE #{r.Reservation}" :
            r.Create ? "CREATE PRIVATE" : $"UPDATE #{r.Package.Listing!.Id}";
        var fields = new List<string>();
        if (r.Title != null) fields.Add("title: " + r.Title);
        if (r.Description != null) fields.Add("replace description");
        if (r.Preview != null) fields.Add("preview: " + Path.GetFileName(r.Preview));
        if (r.Tags != null) fields.Add("tags: " + string.Join(", ", r.Tags));
        if (r.Visibility != null) fields.Add("visibility: " + r.Visibility);
        string scope = r.ListingOnly ? "listing only · keep files" :
            $"GitHub {Inventory.VersionLabel(r.Package.Version!)}  sha256:{r.Package.Sha256[..12]}";
        if (r.ForceBinary) scope = $"Force binary update · {scope} · DllHash: {r.Package.Md5}";
        return $"{target}  {r.Package.Name}  {scope}" +
            (fields.Count == 0 ? "  ·  keep listing" : "  ·  " + string.Join("; ", fields));
    }

    // The live batch validates the entire queue again after confirmation. Work on
    // snapshots so neither restaging nor an extra file can change the upload in flight.
    public async Task<IReadOnlyList<Receipt>> PublishAsync(IReadOnlyList<Request> requests, bool dryRun,
        bool allowOlder, Action<string> log)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (requests.Count == 0) throw new ArgumentException("Select at least one package.");
        if (requests.Select(r => r.Package.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != requests.Count)
            throw new ArgumentException("Duplicate package in batch.");
        var journal = Journal;
        using var gate = dryRun ? null : journal.Lock();
        var scan = await ScanAsync(false);
        var queue = new List<Request>();
        var ids = new HashSet<ulong>();
        foreach (var request in requests.OrderBy(r => r.Package.Name == "CustomAircraftAdapter" ? 0 : 1))
        {
            var old = request.Package;
            var current = Select(scan, old.Name);
            if (request.Reservation != null)
                current = ResumePrivate(scan, current, journal.Read(current.Name), request.Reservation.Value);
            if (!current.SameRevision(old))
                throw new InvalidOperationException($"{old.Name} or its Workshop item changed since review. Refresh before publishing.");
            var next = Normalize(request with { Package = current }, allowOlder);
            if (current.Listing != null && !ids.Add(current.Listing.Id)) throw new InvalidOperationException("Duplicate target ID.");
            if (next.Create && (scan.Packages.Any(p => p.Listing != null && SameTitle(p.Listing.Title, next.Title!)) ||
                scan.Unmatched.Any(l => l.Id != next.Reservation && SameTitle(l.Title, next.Title!)) ||
                queue.Any(r => r.Create && SameTitle(r.Title!, next.Title!))))
                throw new InvalidOperationException("An item with that title already exists: " + next.Title);
            queue.Add(next);
        }
        // Validate the whole batch before creating an item or writing a journal entry.
        // PrepareUpload binds the copied files to these same fingerprints after approval.
        if (queue.Any(r => !r.ListingOnly))
        {
            var published = await releases.ReleaseAssetsAsync();
            published.VerifyUploads(queue);
        }
        if (dryRun) return queue.Select(r => new Receipt(r.Package.Name, r.Reservation ?? r.Package.Listing?.Id, true, Describe(r))).ToList();
        return await SendAsync(queue, journal, log);
    }

    private static bool SameTitle(string a, string b) => a.Trim().Equals(b.Trim(), StringComparison.OrdinalIgnoreCase);

    internal void PrepareUpload(Request r, string folder)
    {
        if (!r.ListingOnly)
        {
            Directory.CreateDirectory(folder);
            foreach (string file in new[] { "item.json", r.Package.Name + ".dll", r.Package.Name + ".pdb" })
            {
                var staged = Path.Combine(Root, r.Package.Name, file);
                if (File.Exists(staged)) File.Copy(staged, Path.Combine(folder, file));
            }
            if (Inventory.Read(folder, r.Package.Name).Fingerprint != r.Package.Fingerprint)
                throw new InvalidOperationException($"{r.Package.Name}: staged files changed during preparation.");
        }
        if (r.Preview != null)
        {
            var image = folder + Path.GetExtension(r.Preview);
            File.Copy(r.Preview, image);
            if (Inventory.Hash(image) != r.PreviewHash)
                throw new InvalidOperationException($"{r.Package.Name}: thumbnail changed during preparation.");
        }
    }

    private async Task<List<Receipt>> SendAsync(List<Request> queue, PublishingJournal journal, Action<string> log)
    {
        var results = new List<Receipt>();
        var work = Directory.CreateTempSubdirectory("VTOL-Publish-");
        try
        {
            foreach (var r in queue) PrepareUpload(r, Path.Combine(work.FullName, r.Package.Name));
            foreach (var r in queue)
            {
                string name = r.Package.Name;
                string folder = Path.Combine(work.FullName, name);
                string? preview = r.Preview == null ? null : folder + Path.GetExtension(r.Preview);
                var entry = new Entry(r, Phase.Sending, r.Reservation ?? r.Package.Listing?.Id, r.PreviewHash);
                log(Describe(r));
                journal.Save(entry);
                try
                {
                    var id = await Steam.SubmitAsync(r with { Preview = preview }, folder, allocated =>
                    {
                        entry = entry with { Phase = Phase.Reserved, Id = allocated };
                        journal.Save(entry);
                        log($"{name}: Steam reserved #{allocated}.");
                    }, log);
                    if (entry.Id != id) throw new InvalidOperationException("Steam returned a different item ID. Inspect Workshop before retrying.");
                    entry = entry with { Phase = Phase.Submitted };
                    journal.Save(entry);
                    results.Add(await VerifyAsync(entry, journal));
                }
                catch (SubmissionRejected e)
                {
                    journal.Save(entry with { Phase = Phase.Rejected, Error = e.Message });
                    results.Add(new Receipt(name, entry.Id, false, e.Message + " Use retry after correcting the issue."));
                }
                catch (Exception e) when (e is not (IOException or UnauthorizedAccessException))
                {
                    results.Add(new Receipt(name, entry.Id, false, $"Not verified: {e.Message} Run verify {name} before retrying."));
                }
                log($"{name}: {results[^1].Message}");
                if (!results[^1].Verified && name == "CustomAircraftAdapter")
                {
                    foreach (var skipped in queue.Skip(1)) results.Add(new Receipt(skipped.Package.Name, skipped.Package.Listing?.Id,
                        false, "Skipped because the aircraft adapter was not verified."));
                    break;
                }
            }
        }
        finally { work.Delete(true); }
        return results;
    }

    private async Task<Receipt> VerifyAsync(Entry entry, PublishingJournal journal)
    {
        var r = entry.Request;
        if (entry.Id == null) throw new InvalidOperationException("Unknown create outcome. Check your Workshop submissions before taking further action.");
        var actual = await Steam.ReadAsync(entry.Id.Value);
        bool confirmed = Confirmed(r, actual);
        if (!confirmed) return new Receipt(r.Package.Name, entry.Id, false,
            $"Steam readback does not yet match #{actual.Id}. Use verify {r.Package.Name}; do not resubmit.");
        journal.Save(entry with { Phase = Phase.Verified, Error = null });
        string message = $"Verified Workshop #{actual.Id}: " + (r.ListingOnly ? "listing updated; files unchanged." : "DLL metadata and listing fields match.");
        if (r.Create && entry.Phase != Phase.Verified && r.Package.Source is { WorkshopId: null } original)
        {
            try
            {
                new WorkshopMetadata(actual.Id, r.Package.Title, r.Package.Description, r.Package.Tags, original.Visibility,
                    Path.GetFileName(r.Package.Preview)).Save(Root, r.Package);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or ArgumentException)
            {
                message += $" Set WorkshopId to {actual.Id} in workshop.json: {e.Message}";
            }
        }
        return new Receipt(r.Package.Name, entry.Id, true, message);
    }

    internal static bool Confirmed(Request r, Listing actual)
    {
        var before = r.Package.Listing;
        if (before != null && before.Id != actual.Id) return false;
        if (r.ListingOnly ? before?.Metadata != actual.Metadata : !Inventory.Matches(actual, r.Package)) return false;
        return actual.Title == (r.Title ?? before?.Title) &&
            WorkshopMetadata.SameText(actual.Description, r.Description ?? before?.Description ?? "") &&
            actual.Visibility == (r.Visibility ?? before?.Visibility) &&
            WorkshopMetadata.SameTags(actual.Tags, r.Tags ?? before?.Tags ?? []) &&
            (r.Preview == null || (r.PreviewId != null ? WorkshopMetadata.SteamPreviewId(actual.PreviewUrl) == r.PreviewId
                : !string.IsNullOrEmpty(actual.PreviewUrl))) &&
            (before == null || actual.Updated > before.Updated || r.ListingOnly || !Inventory.Matches(before, r.Package));
    }

    public async Task<IReadOnlyList<Receipt>> VerifyAsync(IReadOnlyList<string> names)
    {
        var journal = Journal;
        using var gate = journal.Lock();
        var catalog = await DiscoverAsync();
        var results = new List<Receipt>();
        foreach (var p in Choose(catalog, names))
        {
            var entry = journal.Read(p.Name);
            if (entry == null || (entry.Phase == Phase.Verified && p.Source != null && entry.Id == p.Listing?.Id))
            {
                if (p.Listing == null || !p.CanUpdate)
                {
                    if (names.Count != 0)
                        results.Add(new Receipt(p.Name, p.Listing?.Id, false, p.BlockReason ?? "No owned listing for this package."));
                    continue;
                }
                // An old verified receipt is not proof that today's desired listing matches.
                var item = await Steam.ReadAsync(p.Listing.Id);
                var changes = WorkshopMetadata.Differences(p, item);
                bool match = Inventory.Matches(item, p);
                string message = match ? "Staged DLL hash and loader flags match Steam." : Inventory.Difference(item, p);
                if (p.Source != null) message += changes == ListingFields.None ? " Listing matches workshop.json." : $" Listing differs: {changes}.";
                results.Add(new Receipt(p.Name, item.Id, match && changes == ListingFields.None, message));
                continue;
            }
            if (entry.Id == null && entry.Request.Create && p.Listing != null) entry = entry with { Id = p.Listing.Id };
            try { results.Add(await VerifyAsync(entry, journal)); }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                results.Add(new Receipt(p.Name, entry.Id, false, ex.Message));
            }
        }
        return results;
    }

    // A failed initial upload can already have allocated a Steam ID. Never repeat
    // CreateItem for it, and never target an item with an unrelated DLL or title.
    internal static Package ResumePrivate(Catalog catalog, Package package, Entry? record, ulong reserved)
    {
        var shell = catalog.Unmatched.SingleOrDefault(l => l.Id == reserved);
        if (record?.Phase != Phase.Rejected || record.Id != reserved || !record.Request.Create ||
            record.Request.Package.Fingerprint != package.Fingerprint || package.Listing != null ||
            shell?.Visibility != "Private" || !string.IsNullOrWhiteSpace(shell.Metadata) ||
            (!string.IsNullOrWhiteSpace(shell.Title) && !SameTitle(shell.Title, record.Request.Title!)))
            throw new InvalidOperationException($"Cannot safely resume reserved #{reserved}. Inspect the existing item in VTOL VR Mod Uploader; do not create another.");
        return package with { State = State.New, BlockReason = null };
    }

    internal static IEnumerable<Package> Choose(Catalog catalog, IReadOnlyList<string> names) =>
        names.Count == 0 ? catalog.Packages : names.Select(n => Select(catalog, n));

    internal IReadOnlyList<Request> RetryRequests(Catalog catalog, IReadOnlyList<string> names)
    {
        var result = new List<Request>();
        foreach (var p in Choose(catalog, names))
        {
            var record = Journal.Read(p.Name);
            if (record?.Phase != Phase.Rejected)
            {
                if (names.Count != 0) throw new InvalidOperationException($"{p.Name}: no confirmed rejection. Use verify for uncertain submissions.");
                continue;
            }
            var r = record.Request;
            if (!p.SameRevision(r.Package) || (!r.Create && p.Listing?.Id != record.Id) ||
                (r.Preview != null && Inventory.Hash(r.Preview) != record.PreviewHash))
                throw new InvalidOperationException($"{p.Name}: files or listing changed. Review a new request instead of replaying stale edits.");
            if (r.Create && record.Id is ulong id)
                result.Add(r with { Package = ResumePrivate(catalog, p, record, id), Reservation = id });
            else result.Add(r with { Package = p });
        }
        return result;
    }

    public void Dispose() => workshop?.Dispose();
}
