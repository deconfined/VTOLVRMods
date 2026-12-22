using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace WorkshopPublisher;

// An immutable review of existing local DLLs, independent of the Steam upload queue.
internal sealed class LocalSync
{
    private sealed record Asset(string name, string? digest);
    private sealed record Release(string tag_name, bool? draft, bool? prerelease, Asset[] assets);
    internal sealed record Change(string Name, Version Installed, Version Staged, string Before, string After)
    {
        public bool Downgrade => Installed > Staged;
        public string Summary => Installed == Staged ? $"{Name}   ·   {Inventory.VersionLabel(Staged)}   ·   different build" :
            $"{Name}   ·   {Inventory.VersionLabel(Installed)} → {Inventory.VersionLabel(Staged)}{(Downgrade ? "   ·   DOWNGRADE" : "")}";
    }

    private readonly string root;
    public string Mods { get; }
    public IReadOnlyList<Change> Changes { get; }
    public IReadOnlyList<string> Skipped { get; }
    public int Matching { get; }

    private LocalSync(string root, string mods, List<Change> changes, List<string> skipped, int matching)
    {
        this.root = root;
        Mods = mods;
        Changes = changes.AsReadOnly();
        Skipped = skipped.AsReadOnly();
        Matching = matching;
    }

    internal static void RequireGameClosed()
    {
        foreach (string name in new[] { "VTOLVR", "VTOL VR" })
        {
            var running = Process.GetProcessesByName(name);
            foreach (var process in running) process.Dispose();
            if (running.Length > 0) throw new InvalidOperationException("Close VTOL VR before syncing the local installation.");
        }
    }

    private static void CheckFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder) ||
            File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"Expected an existing, unlinked directory: {folder}");
    }

    private static string Dll(string folder, string name) => ReleaseSource.SourcePath(
        ReleaseSource.SourcePath(folder, Inventory.RequireName(name)), name + ".dll");

    internal static LocalSync Review(string root, string mods, IReadOnlyList<Package> packages, string releases)
    {
        CheckFolder(root);
        CheckFolder(mods);
        var hashes = new Dictionary<(string Tag, string File), string?>();
        foreach (var line in releases.AsSpan().EnumerateLines())
        {
            if (line.IsWhiteSpace()) continue;
            var release = JsonSerializer.Deserialize<Release>(line);
            if (release is not { draft: false, prerelease: false, assets: not null }) continue;
            foreach (var asset in release.assets)
                if (asset.name.EndsWith(".dll", StringComparison.Ordinal) &&
                    !hashes.TryAdd((release.tag_name, asset.name), asset.digest))
                    throw new InvalidDataException($"Ambiguous GitHub asset for {release.tag_name}: {asset.name}");
        }

        var changes = new List<Change>();
        var skipped = new List<string>();
        int matching = 0;
        foreach (var p in packages)
        {
            if (p.BlockReason != null) { skipped.Add($"{p.Name}: {p.BlockReason}"); continue; }
            if (p.Installed == null) { skipped.Add($"{p.Name}: not installed locally."); continue; }
            if (p.Version == null || p.InstalledHash == null) { skipped.Add($"{p.Name}: not staged."); continue; }
            if (!p.LocalMismatch) { matching++; continue; }
            var tag = $"{p.Name}/{Inventory.VersionLabel(p.Version)}";
            if (p.Version.Revision != 0 || !hashes.TryGetValue((tag, p.Name + ".dll"), out var digest) ||
                !string.Equals(digest, "sha256:" + p.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                skipped.Add($"{tag}: staged DLL not verified. Stage from GitHub first.");
                continue;
            }
            _ = Dll(mods, p.Name); // Reject linked destinations before offering a replacement.
            changes.Add(new Change(p.Name, p.Installed, p.Version, p.InstalledHash, p.Sha256));
        }
        return new LocalSync(root, mods, changes, skipped, matching);
    }

    public void Apply(IReadOnlyCollection<string> selected, bool allowOlder)
    {
        RequireGameClosed();
        CheckFolder(root);
        CheckFolder(Mods);
        var batch = Changes.Where(c => selected.Contains(c.Name)).ToArray();
        if (batch.Length == 0 || batch.Length != selected.Count)
            throw new InvalidOperationException("Select verified local replacements from this review only.");
        if (!allowOlder && batch.Any(c => c.Downgrade))
            throw new InvalidOperationException("Replacing newer local builds requires explicit downgrade approval.");

        using var gate = new FileStream(Path.Combine(Mods, ".publisher-sync.lock"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        var work = Directory.CreateDirectory(Path.Combine(Mods, ".sync-" + Path.GetRandomFileName())).FullName;
        string Next(Change c) => Path.Combine(work, c.Name + ".next");
        string Backup(Change c) => Path.Combine(work, c.Name + ".previous");
        var replaced = new Stack<Change>(batch.Length);
        bool retain = false;
        try
        {
            // Snapshot all inputs on the installation volume before the first replacement.
            foreach (var c in batch)
            {
                File.Copy(Dll(root, c.Name), Next(c));
                if (Inventory.Hash(Next(c)) != c.After || AssemblyName.GetAssemblyName(Next(c)).Version != c.Staged)
                    throw new InvalidOperationException($"{c.Name}: staged DLL changed since review. Review again.");
            }
            foreach (var c in batch)
            {
                string target = Dll(Mods, c.Name);
                if (Inventory.Hash(target) != c.Before || AssemblyName.GetAssemblyName(target).Version != c.Installed)
                    throw new InvalidOperationException($"{c.Name}: installed DLL changed since review. Review again.");
                RequireGameClosed();
                try { File.Replace(Next(c), target, Backup(c)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Windows can move the original to the backup before reporting a failed replacement.
                    if (File.Exists(Backup(c))) replaced.Push(c);
                    throw new IOException($"Could not replace {c.Name}.dll: {ex.Message}", ex);
                }
                replaced.Push(c);
                if (Inventory.Hash(Backup(c)) != c.Before || Inventory.Hash(target) != c.After)
                    throw new IOException($"{c.Name}: local DLL verification failed.");
            }
        }
        catch (Exception error)
        {
            bool restore = replaced.Count > 0;
            while (replaced.TryPop(out var c))
            {
                try { File.Move(Backup(c), Dll(Mods, c.Name), overwrite: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    retain = true;
                }
            }
            if (retain) throw new IOException($"{error.Message} Rollback incomplete. Original files retained in {work}.", error);
            if (restore) throw new IOException($"{error.Message} The batch was rolled back.", error);
            throw;
        }
        finally
        {
            if (!retain) Directory.Delete(work, recursive: true);
        }
    }
}
