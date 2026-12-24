namespace WorkshopPublisher;

internal enum State { Changed, Current, Unverified, New, Blocked, Offline, Unstaged }

internal sealed record Listing(ulong Id, string Title, string Description, string Visibility,
    string[] Tags, string Metadata, DateTime Updated, string? PreviewUrl = null);

internal sealed record Catalog(string Account, IReadOnlyList<Package> Packages, IReadOnlyList<Listing> Unmatched);

// Scan snapshots are immutable. Missing edit values mean 'leave this field alone',
// never 'replace it with the local item.json value'.
internal sealed record Package(string Name, string Title, string Description, Version? Version,
    Version? Installed, State State, Listing? Listing, string? Warning, string? BlockReason,
    string? Preview, string[] Tags, string Sha256, string Md5, string Metadata, string Fingerprint,
    string? DescriptionPath = null, ListingSource? Source = null, ListingFields Changes = ListingFields.None,
    State? ContentState = null, string? InstalledHash = null)
{
    public string? PdbHash { get; init; }
    public string? InstalledPdbHash { get; init; }
    public string? LocalPdbError { get; init; }
    public bool CanUpdate => State is State.Changed or State.Current or State.Unverified;
    public bool IsOlder => Installed != null && Version != null && Version < Installed;
    public bool LocalMismatch => Version != null && Installed != null &&
        (Version != Installed || (InstalledHash != null && InstalledHash != Sha256) ||
         (PdbHash != null && PdbHash != InstalledPdbHash));
    public bool ListingChangeOnly => Changes != ListingFields.None && ContentState != State.Changed;

    internal bool SameRevision(Package other) => Fingerprint == other.Fingerprint && Source == other.Source &&
        (Listing == null ? other.Listing == null : other.Listing is { } b && Listing.Id == b.Id &&
            Listing.Updated == b.Updated && Listing.Metadata == b.Metadata && Listing.Title == b.Title &&
            WorkshopMetadata.SameText(Listing.Description, b.Description) && Listing.Visibility == b.Visibility &&
            WorkshopMetadata.SameTags(Listing.Tags, b.Tags) && Listing.PreviewUrl == b.PreviewUrl);
}

internal sealed record Request(Package Package, string Notes, bool Create = false,
    string? Title = null, string? Description = null, string? Preview = null,
    string? Visibility = null, string[]? Tags = null, ulong? Reservation = null, string? PreviewHash = null,
    bool ApplyMetadata = true, bool ListingOnly = false, string? PreviewId = null, bool ForceBinary = false)
{
    internal Request WithMetadata()
    {
        if (!ApplyMetadata || Create || Package.Source == null) return this;
        var fields = Package.Changes;
        return this with
        {
            Title = Title ?? (fields.HasFlag(ListingFields.Title) ? Package.Title : null),
            Description = Description ?? (fields.HasFlag(ListingFields.Description) ? Package.Description : null),
            Tags = Tags ?? (fields.HasFlag(ListingFields.Tags) ? Package.Tags : null),
            Visibility = Visibility ?? (fields.HasFlag(ListingFields.Visibility) ? Package.Source.Visibility : null),
            Preview = Preview ?? (fields.HasFlag(ListingFields.Thumbnail) ? Package.Preview : null),
            ApplyMetadata = false
        };
    }
}

internal sealed record Receipt(string Name, ulong? Id, bool Verified, string Message);

internal interface IWorkshop : IDisposable
{
    string Account { get; }
    Task<IReadOnlyList<Listing>> DiscoverAsync();
    ulong UserId { get; }
    Task<ulong> SubmitAsync(Request request, string directory, Action<ulong> created, Action<string> progress);
    Task<Listing> ReadAsync(ulong id);
}
