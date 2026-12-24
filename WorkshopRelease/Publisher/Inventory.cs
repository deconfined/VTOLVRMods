using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WorkshopPublisher;

internal static class Inventory
{
    private static readonly Dictionary<string, ulong> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CustomAircraftAdapter"] = 3854413030, ["AGM89SeaskimFix"] = 3854414086,
        ["F22RealismMod"] = 3854414769, ["F16RealismMod"] = 3854415833,
        ["A10RealismMod"] = 3854416304, ["AH94StabilityMod"] = 3859394666
    };
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private sealed record Meta(string DllName, bool? AllowLoadOnStart, bool? ShowOnMainList, string? DllHash);
    private sealed record Item(string Title, string Description, Meta MetaData, string[]? Tags);

    internal static string VersionLabel(Version v) => "v" + v.ToString(v.Revision > 0 ? 4 : 3);

    internal static string RequireName(string name) => ReleaseSource.IsModName(name)
        ? name : throw new InvalidDataException("Invalid mod folder name: " + name);

    private static Meta? Decode(Listing item)
    {
        try { return JsonSerializer.Deserialize<Meta>(item.Metadata, Json); }
        catch (JsonException) { return null; }
    }

    internal static Catalog Scan(string root, string mods, IReadOnlyList<string> defaults, string account,
        IReadOnlyList<Listing>? listings)
    {
        var packages = new List<Package>(defaults.Count);
        foreach (string name in defaults)
        {
            Package package;
            try
            {
                var source = ReleaseSource.ProjectFolder(root, name);
                var folder = Path.Combine(root, name);
                package = Directory.Exists(folder) ? Read(folder, name) : Empty(name, State.Unstaged, "Stage this mod first.");
                if (File.Exists(ReleaseSource.SourcePath(source, WorkshopMetadata.FileName)))
                    package = WorkshopMetadata.Load(source, package);
                else
                {
                    // Seed new pages from the source manifest, never an older staged release.
                    var manifest = ReadManifest(Path.Combine(source, "item.json"), name);
                    package = package with { Title = manifest.Title, Description = manifest.Description ?? "", Tags = manifest.Tags ?? [] };
                }
                string installed = Path.Combine(mods, name, name + ".dll");
                if (File.Exists(installed))
                {
                    var assembly = AssemblyName.GetAssemblyName(installed);
                    if (assembly.Name != name) throw new InvalidDataException($"Installed DLL is not {name}.");
                    var version = assembly.Version!;
                    var hash = package.Version == null ? null : Hash(installed);
                    string? warning = null;
                    if (package.Version != null && version != package.Version)
                        warning = $"Installed {VersionLabel(version)} is {(version > package.Version ? "newer" : "older")} than staged {VersionLabel(package.Version)}.";
                    else if (hash != null && hash != package.Sha256)
                        warning = "Local and staged DLLs have the same version but different SHA-256 hashes.";
                    if (package.PdbHash != null)
                    {
                        try
                        {
                            var symbols = OptionalHash(LocalSync.Pdb(mods, name));
                            package = package with { InstalledPdbHash = symbols };
                            if (symbols != package.PdbHash)
                                warning ??= symbols == null ? "Local PDB is missing." : "Local PDB differs from the staged PDB.";
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                        {
                            // A local debug file must not block an unrelated Workshop upload.
                            string error = "Cannot check the installed PDB: " + e.Message;
                            package = package with { LocalPdbError = error };
                            warning = (warning + " " + error).Trim();
                        }
                    }
                    package = package with { Installed = version, InstalledHash = hash, Warning = warning };
                }
                if (listings != null) package = Match(package, listings);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or BadImageFormatException or InvalidDataException or FormatException)
            {
                package = Empty(name, State.Blocked, e.Message);
            }
            packages.Add(package);
        }
        var assigned = packages.Where(p => p.Listing != null).Select(p => p.Listing!.Id).ToHashSet();
        return new Catalog(account, packages, listings?.Where(i => !assigned.Contains(i.Id)).ToArray() ?? []);
    }

    private static Package Empty(string name, State state, string reason) =>
        new(name, name, "", null, null, state, null, null, reason, null, [], "", "", "", "");

    internal static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static string? OptionalHash(string file)
    {
        if (Directory.Exists(file)) throw new InvalidDataException($"Expected a file, not a directory: {file}");
        return File.Exists(file) ? Hash(file) : null;
    }

    private static Item ReadManifest(string path, string name)
    {
        var item = JsonSerializer.Deserialize<Item>(File.ReadAllText(path), Json);
        var meta = item?.MetaData;
        if (meta?.DllName != name + ".dll" || meta.AllowLoadOnStart == null || meta.ShowOnMainList == null)
            throw new InvalidDataException("Expected item.json with matching DllName and both loader flags.");
        if (string.IsNullOrWhiteSpace(item!.Title)) throw new InvalidDataException("Missing mod title.");
        return item;
    }

    internal static string Fingerprint(string dllHash, string manifestHash, string? symbolsHash) =>
        dllHash + manifestHash + symbolsHash;

    internal static Package Read(string folder, string name)
    {
        RequireName(name);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linked package folders are not allowed.");
        string dllName = name + ".dll", pdbName = name + ".pdb";
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            if (entry is not FileInfo || (entry.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (entry.Name != dllName && entry.Name != pdbName && entry.Name != "item.json"))
                throw new InvalidDataException("Unexpected package entry: " + entry.Name);
        string path = Path.Combine(folder, "item.json");
        var item = ReadManifest(path, name);
        var meta = item.MetaData;
        string dll = Path.Combine(folder, dllName);
        var assembly = AssemblyName.GetAssemblyName(dll);
        if (assembly.Name != name) throw new InvalidDataException("The DLL assembly name is not " + name + ".");
        string sha = Hash(dll);
        // MD5 is the Mod Loader's compatibility field, not an integrity check.
        using var stream = File.OpenRead(dll);
        string md5 = Convert.ToHexStringLower(MD5.HashData(stream));
        string metadata = JsonSerializer.Serialize(meta with { DllHash = md5 });
        string? pdbHash = OptionalHash(Path.Combine(folder, pdbName));
        string fingerprint = Fingerprint(sha, Hash(path), pdbHash);
        return new Package(name, item.Title, item.Description ?? "", assembly.Version, null, State.Offline,
            null, null, null, null, item.Tags ?? [], sha, md5, metadata, fingerprint) { PdbHash = pdbHash };
    }

    private static Package Match(Package p, IReadOnlyList<Listing> listings)
    {
        var matched = listings.Where(l => Names.Equals(Decode(l)?.DllName, p.Name + ".dll")).ToArray();
        Package Block(string why) => p with { State = State.Blocked, BlockReason = why };
        if (matched.Length > 1) return Block("Multiple listings specify this DLL. Resolve the duplicate on Steam.");
        var live = matched.SingleOrDefault();
        if (Known.TryGetValue(p.Name, out ulong id) && live?.Id != id)
            return Block($"Expected owned Workshop #{id} with matching DLL metadata. Check account and listing.");
        if (p.Source?.WorkshopId is ulong pinned && live?.Id != pinned)
            return Block($"workshop.json expects owned Workshop #{pinned} with matching DLL metadata. Check the listing and account.");
        if (live == null && listings.Any(l => Names.Equals(l.Title.Trim(), p.Title.Trim())))
            return Block("A matching title already exists without matching DLL metadata. Check Steam first.");
        if (p.State == State.Unstaged) return p with { Listing = live };
        if (live == null && p.Source is { Visibility: not "Private" })
            return Block("Set Visibility to Private in workshop.json before creating a new listing.");
        if (live == null) return p with { State = State.New };
        // Carry over extra, possibly newer loader keys instead of dropping them.
        var fields = JsonNode.Parse(live.Metadata)!.AsObject();
        var next = JsonNode.Parse(p.Metadata)!.AsObject();
        foreach (var pair in fields)
            if (!next.Any(f => Names.Equals(f.Key, pair.Key))) next[pair.Key] = pair.Value?.DeepClone();
        // A legacy item without a hash can still have a listing-only update. It
        // must never acquire a new payload or DLL hash from Select changed.
        State content = !HasHash(Decode(live)) ? State.Unverified : Matches(live, p) ? State.Current : State.Changed;
        var changes = WorkshopMetadata.Differences(p, live);
        string? warning = p.Warning;
        if (content != State.Current) warning = (Difference(live, p) + " " + warning).TrimEnd();
        if (changes != ListingFields.None)
            warning = ($"Pending workshop.json fields: {changes}. " + warning).TrimEnd();
        return p with
        {
            Listing = live, Metadata = next.ToJsonString(), State = changes != ListingFields.None ? State.Changed : content,
            Changes = changes, ContentState = content, Warning = warning
        };
    }

    private static bool HasHash(Meta? metadata) =>
        metadata?.DllHash is { Length: 32 } hash && hash.All(char.IsAsciiHexDigit);

    internal static string Difference(Listing item, Package package)
    {
        var metadata = Decode(item);
        if (!HasHash(metadata)) return "No valid DLL hash on Steam. A binary upload will write the staged DLL hash.";
        if (!Names.Equals(metadata!.DllHash, package.Md5)) return "Staged DLL hash differs from Steam.";
        return "The DLL hash matches, but the loader settings differ.";
    }

    internal static bool Matches(Listing item, Package package)
    {
        var a = Decode(item);
        var b = JsonSerializer.Deserialize<Meta>(package.Metadata, Json)!;
        return a != null && Names.Equals(a.DllName, b.DllName) && Names.Equals(a.DllHash, package.Md5)
            && a.AllowLoadOnStart == b.AllowLoadOnStart && a.ShowOnMainList == b.ShowOnMainList;
    }
}
