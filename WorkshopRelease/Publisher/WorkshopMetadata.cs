using System.IO;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkshopPublisher;

[Flags]
internal enum ListingFields { None = 0, Title = 1, Description = 2, Tags = 4, Visibility = 8, Thumbnail = 16 }

// Keep the mutable listing separate from the release fingerprint and the loader's item.json.
internal sealed record ListingSource(ulong? WorkshopId, string Visibility, string FileHash, string? PreviewId);

internal sealed record WorkshopMetadata(ulong? WorkshopId, string Title, string Description, string[] Tags,
    string Visibility, string? Thumbnail)
{
    internal const string FileName = "workshop.json";
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static bool SameText(string a, string b) => a == b || a.ReplaceLineEndings("\n") == b.ReplaceLineEndings("\n");
    internal static bool SameTags(string[] a, string[] b) => a.Length == b.Length &&
        a.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b);

    // Steam's /ugc/<handle>/<content-id>/ URL contains the SHA-1 of the original
    // preview. This identifies the artwork; the approval/snapshot guard uses SHA-256.
    internal static string? SteamPreviewId(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var id = Path.GetFileName(uri.AbsolutePath.TrimEnd('/'));
        return id.Length == 40 && id.All(char.IsAsciiHexDigit) ? id.ToUpperInvariant() : null;
    }

    internal static string PreviewId(string path)
    {
        var image = Publisher.Thumbnail(path);
        using var stream = image.OpenRead();
        return Convert.ToHexString(SHA1.HashData(stream));
    }

    internal static ListingFields Differences(Package package, Listing live)
    {
        if (package.Source is not { } source) return ListingFields.None;
        var changes = ListingFields.None;
        if (package.Title != live.Title) changes |= ListingFields.Title;
        if (!SameText(package.Description, live.Description)) changes |= ListingFields.Description;
        if (!SameTags(package.Tags, live.Tags)) changes |= ListingFields.Tags;
        if (source.Visibility != live.Visibility) changes |= ListingFields.Visibility;
        if (source.PreviewId != null && source.PreviewId != SteamPreviewId(live.PreviewUrl))
            changes |= ListingFields.Thumbnail;
        return changes;
    }

    private static string ResolveThumbnail(string folder, string thumbnail)
    {
        if (thumbnail is not ("thumbnail.jpg" or "thumbnail.png"))
            throw new InvalidDataException("Thumbnail must be thumbnail.jpg or thumbnail.png beside workshop.json.");
        return ReleaseSource.SourcePath(folder, thumbnail);
    }

    internal static Package Load(string folder, Package package)
    {
        string path = ReleaseSource.SourcePath(folder, FileName);
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            ReadOnlySpan<byte> json = bytes;
            if (json.StartsWith(System.Text.Encoding.UTF8.Preamble)) json = json[3..];
            var file = JsonSerializer.Deserialize<WorkshopMetadata>(json, Json) ?? throw new InvalidDataException("Empty file.");
            if (file.WorkshopId == 0) throw new InvalidDataException("Use a positive WorkshopId or null for a new listing.");
            Publisher.CheckText("title", file.Title, 128);
            Publisher.CheckText("description", file.Description, 7999);
            if (!Publisher.Visibilities.Contains(file.Visibility)) throw new InvalidDataException("Invalid visibility: " + file.Visibility);
            var tags = file.Tags.Length == 0 ? [] : Publisher.NormalizeTags(file.Tags);
            string? preview = file.Thumbnail == null ? null : ResolveThumbnail(folder, file.Thumbnail);
            var source = new ListingSource(file.WorkshopId, file.Visibility, Convert.ToHexString(SHA256.HashData(bytes)),
                preview == null ? null : PreviewId(preview));
            return package with { Title = file.Title, Description = file.Description, DescriptionPath = path,
                Source = source, Preview = preview, Tags = tags };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            throw new InvalidDataException($"{FileName}: {ex.Message}", ex);
        }
    }

    internal static Package Initialize(string root, Package package)
    {
        if (package.Source != null || package.State == State.Blocked) return package;
        var folder = ReleaseSource.ProjectFolder(root, package.Name);
        var live = package.Listing;
        string? image = null;
        foreach (var name in new[] { "thumbnail.jpg", "thumbnail.png" })
        {
            var file = ResolveThumbnail(folder, name);
            if (!File.Exists(file)) continue;
            var id = PreviewId(file);
            // Seeding an owned page must not queue an unreviewed image replacement.
            if (live != null && id != SteamPreviewId(live.PreviewUrl)) continue;
            if (image != null) throw new InvalidDataException("Keep only one source thumbnail before initialization.");
            image = name;
        }
        var initial = new WorkshopMetadata(live?.Id, live?.Title ?? package.Title, live?.Description ?? package.Description,
            live?.Tags ?? package.Tags, live?.Visibility ?? "Private", image);
        initial.Save(root, package);
        return Load(folder, package);
    }

    internal void Save(string root, Package package, string? import = null)
    {
        var folder = ReleaseSource.ProjectFolder(root, package.Name);
        var path = ReleaseSource.SourcePath(folder, FileName);
        var target = Thumbnail == null ? null : ResolveThumbnail(folder, Thumbnail);
        var original = package.Source;
        if (original != null && (!File.Exists(path) || Inventory.Hash(path) != original.FileHash))
            throw new InvalidOperationException($"{FileName} changed on disk. Refresh before saving.");
        if (original == null && File.Exists(path))
            throw new InvalidOperationException($"{FileName} already exists. Refresh before saving.");

        string? previous = package.Preview == null ? null : ResolveThumbnail(folder, Path.GetFileName(package.Preview));
        if (previous != null && (!File.Exists(previous) || PreviewId(previous) != original?.PreviewId))
            throw new InvalidOperationException("Thumbnail changed on disk. Refresh before saving.");

        // Commit a picked image and the listing together. Never overwrite an unrelated
        // file or write through an existing thumbnail (which may be hard-linked).
        var temp = Path.Combine(folder, ".workshop-" + Path.GetRandomFileName());
        string? pending = null, backup = null;
        bool installed = false;
        try
        {
            var saved = this with { Description = Description.ReplaceLineEndings("\n") };
            File.WriteAllText(temp, JsonSerializer.Serialize(saved, Json) + "\n");
            if (import != null && target != null)
            {
                var selected = Publisher.Thumbnail(import);
                pending = temp + selected.Extension;
                File.Copy(selected.FullName, pending);
                Publisher.ValidateImage(pending);
                if (!File.Exists(target) || Inventory.Hash(pending) != Inventory.Hash(target))
                {
                    if (target == previous)
                    {
                        backup = temp + ".bak";
                        File.Replace(pending, target, backup);
                    }
                    else File.Move(pending, target);
                    installed = true;
                }
            }
            else if (target != null) Publisher.Thumbnail(target);
            File.Move(temp, path, overwrite: original != null);
            installed = false;
            if (backup != null) File.Delete(backup);
            // A format switch supersedes only the previously managed image.
            if (import != null && previous != null && target != null && previous != target &&
                File.Exists(previous) && PreviewId(previous) == original?.PreviewId)
                File.Delete(previous);
        }
        finally
        {
            if (installed)
            {
                if (backup != null) File.Move(backup, target!, overwrite: true);
                else File.Delete(target!);
            }
            if (pending != null) File.Delete(pending);
            File.Delete(temp);
        }
    }
}
