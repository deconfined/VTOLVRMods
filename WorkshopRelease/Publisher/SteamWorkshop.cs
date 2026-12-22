using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Steamworks;
using Steamworks.Data;
using Steamworks.Ugc;

namespace WorkshopPublisher;

internal static class SteamInstallation
{
    private static string Common => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        "Steam", "steamapps", "common");
    internal static string Mods => Environment.GetEnvironmentVariable("VTOL_MODS_DIR") ??
        Path.Combine(Common, "VTOL VR", "@Mod Loader", "Mods");

    // Resolve only the uploader's Steamworks dependency. Never search staged mod folders.
    internal static void Configure()
    {
        AssemblyLoadContext.Default.Resolving += (context, assembly) =>
        {
            if (assembly.Name != "Facepunch.Steamworks.Win64") return null;
            string dir = Environment.GetEnvironmentVariable("VTOL_UPLOADER_DIR") ??
                Path.Combine(Common, "VTOL VR 3018440", "@Mod Loader", "Mod Uploader");
            if (!Path.IsPathFullyQualified(dir)) throw new InvalidOperationException("VTOL_UPLOADER_DIR must be absolute.");
            var managed = Path.Combine(dir, assembly.Name + ".dll");
            var native = Path.Combine(dir, "steam_api64.dll");
            if (!File.Exists(managed) || !File.Exists(native))
                throw new FileNotFoundException("Install VTOL VR Mod Uploader in Steam Tools or set VTOL_UPLOADER_DIR.");
            var sdk = context.LoadFromAssemblyPath(managed);
            NativeLibrary.SetDllImportResolver(sdk, (name, _, _) =>
                name is "steam_api64" or "steam_api64.dll" ? NativeLibrary.Load(native) : IntPtr.Zero);
            return sdk;
        };
    }
}

internal sealed class SteamWorkshop : IWorkshop
{
    private const uint Uploader = 3018440, Loader = 3018410;
    public string Account { get; }
    public ulong UserId { get; }

    internal SteamWorkshop()
    {
        try
        {
            SteamClient.Init(Uploader, true);
            UserId = SteamClient.SteamId.Value;
            CheckSession();
            Account = SteamClient.Name;
        }
        catch (Exception e)
        {
            Dispose();
            throw new InvalidOperationException("Steam unavailable. Run Steam as the signed-in mod owner, or use status --offline. " + e.Message, e);
        }
    }

    private void CheckSession()
    {
        if (!SteamClient.IsValid || !SteamClient.IsLoggedOn || UserId == 0 || SteamClient.SteamId.Value != UserId)
            throw new InvalidOperationException("Steam login lost or changed. Restart Workshop Publisher.");
    }

    private Listing Owned(Item item)
    {
        if (item.Result != Result.OK || item.Id.Value == 0 || item.Owner.Id.Value != UserId ||
            item.ConsumerApp.Value != Loader || item.CreatorApp.Value != Uploader || item.IsBanned)
            throw new InvalidOperationException($"Workshop #{item.Id.Value} is not an editable VTOL VR mod owned by this account ({item.Result}).");
        string visibility = item.IsUnlisted ? "Unlisted" : item.IsPublic ? "Public" :
            item.IsFriendsOnly ? "FriendsOnly" : "Private";
        return new Listing(item.Id.Value, item.Title, item.Description, visibility,
            (item.Tags ?? []).Select(t => Publisher.TagNames.FirstOrDefault(known =>
                known.Equals(t, StringComparison.OrdinalIgnoreCase)) ?? t).ToArray(),
            item.Metadata ?? "", item.Updated, item.PreviewImageUrl);
    }

    private static Query Details() => Query.Items.WithDifferentApp(Loader, Uploader)
        .WithMetadata(true).WithLongDescription(true).AllowCachedResponse(0);

    private async Task<ResultPage> FetchAsync(Query query, int page)
    {
        CheckSession();
        var result = await query.GetPageAsync(page).WaitAsync(TimeSpan.FromSeconds(35));
        return result ?? throw new InvalidOperationException("Steam could not return Workshop data. No empty inventory assumed.");
    }

    public async Task<IReadOnlyList<Listing>> DiscoverAsync()
    {
        var result = new Dictionary<ulong, Listing>();
        for (int page = 1; ; page++)
        {
            using var response = await FetchAsync(Details().WhereUserPublished(SteamClient.SteamId), page);
            int previous = result.Count;
            foreach (var item in response.Entries)
            {
                var listing = Owned(item);
                if (!result.TryAdd(listing.Id, listing)) throw new InvalidOperationException("Workshop inventory changed while paging. Refresh and try again.");
            }
            if (result.Count - previous != response.ResultCount || result.Count > response.TotalCount)
                throw new InvalidOperationException("Incomplete Steam inventory. Refresh before publishing.");
            if (result.Count == response.TotalCount) return result.Values.ToList();
            if (response.ResultCount == 0) throw new InvalidOperationException("Steam returned a partial inventory.");
        }
    }

    public async Task<Listing> ReadAsync(ulong id)
    {
        using var response = await FetchAsync(Details().WithFileId(new PublishedFileId[] { id }), 1);
        if (response.ResultCount != 1) throw new InvalidOperationException($"Steam did not return item #{id}.");
        var item = Owned(response.Entries.Single());
        if (item.Id != id) throw new InvalidOperationException("Steam returned another Workshop item.");
        return item;
    }

    public async Task<ulong> SubmitAsync(Request request, string directory, Action<ulong> created, Action<string> progress)
    {
        CheckSession();
        Editor editor = request.Create
            ? (request.Reservation is ulong id ? new Editor(id) : Editor.NewCommunityFile).WithPrivateVisibility()
            : new Editor(request.Package.Listing!.Id);
        editor = editor.ForAppId(Loader).WithChangeLog(request.Notes);
        if (!request.ListingOnly) editor = editor.WithContent(directory).WithMetaData(request.Package.Metadata);
        if (request.Title != null) editor = editor.WithTitle(request.Title);
        if (request.Description != null) editor = editor.WithDescription(request.Description);
        if (request.Preview != null) editor = editor.WithPreviewFile(request.Preview);
        if (request.Tags != null)
            foreach (var tag in request.Tags) editor = editor.WithTag(tag);
        if (request.Visibility != null && !request.Create)
            editor = request.Visibility switch
            {
                "Private" => editor.WithPrivateVisibility(), "FriendsOnly" => editor.WithFriendsOnlyVisibility(),
                "Unlisted" => editor.WithUnlistedVisibility(), "Public" => editor.WithPublicVisibility(),
                _ => throw new InvalidOperationException("Invalid visibility.")
            };

        var result = await editor.SubmitAsync(new UploadProgress(progress), allocation => created(allocation.FileId.Value))
            .WaitAsync(TimeSpan.FromMinutes(5));
        if (result.NeedsWorkshopAgreement)
            throw new InvalidOperationException($"Steam requires the Workshop agreement for #{result.FileId.Value}. Review https://steamcommunity.com/sharedfiles/workshoplegalagreement");
        if (result.Result is Result.Timeout or Result.NoConnection)
            throw new InvalidOperationException($"Steam connection failed during submission: {result.Result}.");
        if (!result.Success) throw new SubmissionRejected($"Steam rejected the upload: {result.Result}.");
        if (result.FileId.Value == 0) throw new InvalidOperationException("Steam returned no published file ID.");
        return result.FileId.Value;
    }

    private sealed class UploadProgress(Action<string> log) : IProgress<float>
    {
        private int last;
        public void Report(float value)
        {
            int step = Math.Clamp((int)(value * 10), 0, 10);
            if (step <= last) return;
            last = step;
            log($"Upload progress {step * 10}%");
        }
    }

    public void Dispose()
    {
        if (SteamClient.IsValid) SteamClient.Shutdown();
    }
}

internal sealed class SubmissionRejected(string message) : Exception(message);
