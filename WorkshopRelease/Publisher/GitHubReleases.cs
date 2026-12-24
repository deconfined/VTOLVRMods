using System.IO;
using System.Text.Json;

namespace WorkshopPublisher;

// One fresh GitHub inventory per review or submission. Never trust a hash supplied
// by a staged folder, a backup manifest or a previous upload receipt on its own.
internal sealed class GitHubReleases
{
    private sealed record Asset(string name, string? digest);
    private sealed record Release(string tag_name, bool? draft, bool? prerelease, Asset[] assets);
    private readonly Dictionary<(string Tag, string File), string?> hashes = [];

    internal GitHubReleases(string inventory)
    {
        foreach (var line in inventory.AsSpan().EnumerateLines())
        {
            if (line.IsWhiteSpace()) continue;
            var release = JsonSerializer.Deserialize<Release>(line);
            if (release is not { draft: false, prerelease: false, assets: not null }) continue;
            foreach (var asset in release.assets)
            {
                var digest = asset.digest;
                // An advertised PDB without a digest is not the same as a release without a PDB.
                var sha = digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal)
                    ? digest[7..] : null;
                if (!hashes.TryAdd((release.tag_name, asset.name), sha))
                    throw new InvalidDataException($"Ambiguous GitHub asset for {release.tag_name}: {asset.name}");
            }
        }
    }

    internal static string Tag(string name, Version version) => $"{name}/{Inventory.VersionLabel(version)}";

    internal bool MatchesDll(string name, Version version, string sha256) => version.Revision == 0 &&
        hashes.TryGetValue((Tag(name, version), name + ".dll"), out var expected) &&
        expected != null && expected.Equals(sha256, StringComparison.OrdinalIgnoreCase);

    // A legacy release without symbols can still supply a DLL. Missing or
    // unverifiable symbols on a release that advertises them are not optional.
    internal bool MatchesPdb(string name, Version version, string? sha256) =>
        hashes.TryGetValue((Tag(name, version), name + ".pdb"), out var expected)
            ? expected != null && expected.Equals(sha256, StringComparison.OrdinalIgnoreCase)
            : sha256 == null;

    internal void VerifyUploads(IEnumerable<Request> requests)
    {
        foreach (var request in requests)
        {
            if (request.ListingOnly) continue;
            var package = request.Package;
            var name = package.Name;
            if (package.Version == null || !MatchesDll(name, package.Version, package.Sha256))
                throw new InvalidDataException($"{name}: staged DLL does not match a verified GitHub release for this version. Stage from GitHub first.");

            string tag = Tag(name, package.Version);
            if (!hashes.TryGetValue((tag, "item.json"), out var manifest) || manifest == null ||
                (hashes.TryGetValue((tag, name + ".pdb"), out var symbols) && symbols == null) ||
                !Inventory.Fingerprint(package.Sha256, manifest, symbols).Equals(package.Fingerprint, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{tag}: item.json or PDB does not match the GitHub release. Stage from GitHub first.");
        }
    }
}
