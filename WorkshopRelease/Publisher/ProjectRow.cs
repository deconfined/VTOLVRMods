using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace WorkshopPublisher;

// A draft belongs to the scan snapshot, never to the currently focused grid cell.
internal sealed class ProjectRow : INotifyPropertyChanged
{
    internal sealed class TagChoice(string name, bool selected)
    {
        public string Name { get; } = name;
        public bool Selected { get; set; } = selected;
    }

    private readonly Action selectionChanged;
    private Task? notesLoad;
    private bool notesEdited;
    private bool included;
    private string notes = "";
    private string? preview;
    private string description = "";

    public Package Package { get; }
    public bool CanUpdate { get; }
    public bool IsNew { get; }
    public bool Editable => CanUpdate || IsNew;
    public bool HasListing => Package.Listing != null;
    public string IdText => Package.Listing is { } item ? $"#{item.Id}" : "—";
    public string WorkshopLink => $"Open Workshop {IdText}  ↗";
    public string ListingTitle => Package.Listing is { } item ? $"{item.Title}  ·  {item.Visibility}" : Package.Title;
    public string Status => Package.State.ToString();
    public string Staged => Package.Version?.ToString() ?? "—";
    public string Installed => (Package.Installed?.ToString() ?? "—") + (Mismatch ? "  !" : "");
    public bool Mismatch => Package.Version != null && Package.Installed != null && Package.Version != Package.Installed;
    public string? Notice { get; }
    public bool HasNotice => Notice != null;

    public bool Included
    {
        get => included;
        set
        {
            if (!Editable || included == value) return;
            included = value;
            Changed();
            selectionChanged();
        }
    }

    public string Notes
    {
        get => notes;
        set { notesEdited = true; notes = value; }
    }
    public string NotesHint { get; private set; } = "Loading notes for the staged version…";
    public string Title { get; set; }
    public string Description
    {
        get => description;
        set
        {
            description = value;
            Changed();
            Changed(nameof(DescriptionSource));
        }
    }
    public string DescriptionSource => WorkshopMetadata.SameText(Description, Package.Description) && Package.DescriptionPath != null
        ? Path.GetFileName(Package.DescriptionPath)
        : Package.Listing is { } item && WorkshopMetadata.SameText(Description, item.Description) ? "Current Steam description"
        : IsNew && WorkshopMetadata.SameText(Description, Package.Description) ? "From item.json" : "Edited description";
    public bool HasPreview => !string.IsNullOrEmpty(preview);
    public string? PreviewName => Path.GetFileName(preview);
    public BitmapImage? PreviewImage
    {
        get
        {
            if (preview == null) return null;
            try
            {
                using var stream = File.OpenRead(preview);
                if (stream.Length is 0 or >= 1048576) return null;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 320;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
            {
                // A missing or invalid file will still fail upload preflight with its path.
                return null;
            }
        }
    }
    public string? Visibility { get; set; }
    public string[] Visibilities => Publisher.Visibilities;
    public TagChoice[] Tags { get; }
    public string PreviewLabel => preview ?? (IsNew ? "No image selected" : "Keep the current Workshop image");

    private bool UsesFile => Package.Source != null || IsNew;
    private string[] SelectedTags => Tags.Where(tag => tag.Selected).Select(tag => tag.Name).ToArray();

    public ProjectRow(Package package, bool offline, Action selectionChanged, ProjectRow? previous)
    {
        Package = package;
        this.selectionChanged = selectionChanged;
        CanUpdate = !offline && package.CanUpdate;
        IsNew = !offline && package.State == State.New;
        var notices = new[]
        {
            package.BlockReason, package.Warning,
            Mismatch && string.IsNullOrWhiteSpace(package.Warning)
                ? $"Staged {package.Version} differs from installed {package.Installed}." : null,
            package.State == State.Unstaged ? "Stage a release before publishing this project." : null,
            offline ? "Offline · Workshop discovery and publishing are disabled." : null
        };
        var notice = string.Join(Environment.NewLine, notices.Where(s => !string.IsNullOrWhiteSpace(s)));
        Notice = notice.Length == 0 ? null : notice;

        var item = package.Listing;
        Title = UsesFile ? package.Title : item?.Title ?? package.Title;
        Description = UsesFile ? package.Description : item?.Description ?? package.Description;
        Visibility = package.Source?.Visibility ?? item?.Visibility ?? "Private";
        preview = UsesFile ? package.Preview : null;
        var tags = UsesFile ? package.Tags : item?.Tags ?? package.Tags;
        Tags = Publisher.TagNames.Union(tags, StringComparer.OrdinalIgnoreCase)
            .Select(name => new TagChoice(name, tags.Contains(name, StringComparer.OrdinalIgnoreCase))).ToArray();

        // Keep local edits on a refresh, but don't apply them to a different release or listing.
        if (!Editable || previous == null || package.Fingerprint != previous.Package.Fingerprint ||
            item?.Id != previous.Package.Listing?.Id || IsNew != previous.IsNew) return;
        if (previous.notesEdited)
        {
            Notes = previous.Notes;
            NotesHint = "Using your edited notes.";
        }
        if (item?.Updated != previous.Package.Listing?.Updated || package.Source != previous.Package.Source) return;
        var old = previous.Package;
        if (previous.Title != (previous.UsesFile ? old.Title : old.Listing?.Title)) Title = previous.Title;
        if (previous.Visibility != (old.Source?.Visibility ?? old.Listing?.Visibility ?? "Private")) Visibility = previous.Visibility;
        if (!WorkshopMetadata.SameText(previous.Description, previous.UsesFile ? old.Description : old.Listing!.Description))
            Description = previous.Description;
        if (previous.preview != (previous.UsesFile ? old.Preview : null)) preview = previous.preview;
        if (!WorkshopMetadata.SameTags(previous.UsesFile ? old.Tags : old.Listing!.Tags, previous.SelectedTags))
            Tags = previous.Tags;
    }

    internal void SaveMetadata(string root)
    {
        Publisher.CheckText("title", Title, 128);
        Publisher.CheckText("description", Description, 7999);
        string[] tags = SelectedTags;
        if (tags.Length != 0 || Package.Listing?.Tags.Length != 0) tags = Publisher.NormalizeTags(tags);
        string? image = Path.GetExtension(preview)?.ToLowerInvariant() switch
        {
            null => null, ".png" => "thumbnail.png", ".jpg" or ".jpeg" => "thumbnail.jpg",
            _ => throw new InvalidDataException("Choose a JPG or PNG thumbnail.")
        };
        new WorkshopMetadata(Package.Listing?.Id, Title, Description, tags, Visibility ?? "Private", image)
            .Save(root, Package, preview == Package.Preview ? null : preview);
    }

    public void SetPreview(string? path)
    {
        preview = path;
        Changed(nameof(PreviewLabel));
        Changed(nameof(PreviewImage));
        Changed(nameof(PreviewName));
        Changed(nameof(HasPreview));
    }

    public Task LoadNotesAsync(Publisher publisher) =>
        !Editable || notesEdited ? Task.CompletedTask : notesLoad ??= FetchNotesAsync(publisher);

    private async Task FetchNotesAsync(Publisher publisher)
    {
        try
        {
            var text = await Task.Run(() => publisher.NotesAsync(Package));
            if (!notesEdited)
            {
                notes = ChangeNotes.Plain(text);
                Changed(nameof(Notes));
            }
            NotesHint = "Review the notes before publishing.";
        }
        catch (Exception ex)
        {
            NotesHint = $"Enter notes manually. Could not load release notes: {ex.Message}";
        }
        Changed(nameof(NotesHint));
    }

    public Request BuildRequest()
    {
        var plain = ChangeNotes.Plain(Notes);
        var tags = SelectedTags;
        if (IsNew)
        {
            if (string.IsNullOrWhiteSpace(Title) || string.IsNullOrWhiteSpace(Description) ||
                string.IsNullOrWhiteSpace(preview) || tags.Length == 0)
                throw new InvalidOperationException("A private listing requires a title, description, local thumbnail and at least one tag.");
            return new Request(Package, plain, true, Title, Description, preview, "Private", tags);
        }

        var item = Package.Listing!;
        bool sameImage = preview == Package.Preview && !Package.Changes.HasFlag(ListingFields.Thumbnail);
        return new Request(Package, plain,
            Title: Title == item.Title ? null : Title,
            Description: WorkshopMetadata.SameText(Description, item.Description) ? null : Description,
            Preview: sameImage ? null : preview,
            Visibility: Visibility == item.Visibility ? null : Visibility,
            Tags: WorkshopMetadata.SameTags(tags, item.Tags) ? null : tags, ApplyMetadata: false);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
