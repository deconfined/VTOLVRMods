using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace WorkshopPublisher;

// Review and restore use the same guarded DLL-only transaction, never the Steam queue.
internal sealed class LocalSync
{
    private sealed record Asset(string name, string? digest);
    private sealed record Release(string tag_name, bool? draft, bool? prerelease, Asset[] assets);
    internal sealed record Change(string Name, Version Installed, Version Target, string Before, string After,
        ManagedComparison Code, SourceEvidence Git, bool InstalledRelease, bool Restoring)
    {
        public bool Downgrade => Installed > Target;
        public bool Unreleased => Git.Unreleased || Code.InstalledDirty;
        private bool VerifiedUpgrade => !Restoring && Installed < Target && InstalledRelease;
        public bool Preselected => !Restoring && !Unreleased && Git.Known && Code.Equivalent.HasValue &&
            (VerifiedUpgrade || (Installed == Target && Code.Equivalent.Value));
        public string Decision => Downgrade ? "Downgrade" : Unreleased ? "Unreleased changes" :
            Restoring ? "Restore from backup" : !Git.Known || Code.Equivalent == null ? "Unknown · review required" :
            VerifiedUpgrade ? "Verified upgrade" : Code.Equivalent == false ? "Functional differences" :
            Installed == Target ? "Equivalent build" : "Unverified upgrade · review required";
        public string Summary => $"{Name}   ·   {Inventory.VersionLabel(Installed)} → {Inventory.VersionLabel(Target)}   ·   {Decision}";
        public string Details => $"{Code.Summary}\n{Code.Details}\n\n{Git.Summary}\n{Git.Details}\n\n" +
            $"Installed SHA-256: {Before}\n{(Restoring ? "Backup" : "GitHub release")} SHA-256: {After}";
    }

    private readonly string repository;
    private readonly string root;
    private readonly LocalBackups backups;
    private readonly LocalBackups.Snapshot? snapshot;
    private readonly List<Change> changes = [];
    private readonly List<string> skipped = [];
    public string Mods => backups.Mods;
    public bool Restoring => snapshot != null;
    public IReadOnlyList<Change> Changes => changes;
    public IReadOnlyList<string> Skipped => skipped;
    public int Matching { get; private set; }

    private LocalSync(string root, LocalBackups backups, LocalBackups.Snapshot? snapshot = null)
    {
        CheckFolder(root);
        CheckFolder(backups.Mods);
        this.root = root;
        repository = Directory.GetParent(root)!.FullName;
        this.backups = backups;
        this.snapshot = snapshot;
    }

    internal static void RequireGameClosed()
    {
        foreach (string name in new[] { "VTOLVR", "VTOL VR" })
        {
            var running = Process.GetProcessesByName(name);
            foreach (var process in running) process.Dispose();
            if (running.Length > 0) throw new InvalidOperationException("Close VTOL VR before syncing or restoring local DLLs.");
        }
    }

    private static void CheckFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder) ||
            File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"Expected an existing, unlinked directory: {folder}");
    }

    internal static string Dll(string folder, string name) => ReleaseSource.SourcePath(
        ReleaseSource.SourcePath(folder, Inventory.RequireName(name)), name + ".dll");

    private string Input(string name) => snapshot == null ? Dll(root, name) :
        ReleaseSource.SourcePath(backups.Folder(snapshot.Id), Inventory.RequireName(name) + ".dll");

    private static string Tag(string name, Version version) => $"{name}/{Inventory.VersionLabel(version)}";

    private SourceEvidence InspectGit(string name, Version target, ManagedComparison code, bool installedRelease) =>
        SourceEvidence.Inspect(repository, name, Tag(name, target), installedRelease ? null : code.InstalledCommit);

    private void Compare(string name, Version installed, Version target, string before, string after, bool installedRelease)
    {
        var code = ManagedComparison.Compare(Dll(Mods, name), Input(name));
        var git = InspectGit(name, target, code, installedRelease);
        changes.Add(new Change(name, installed, target, before, after, code, git, installedRelease, Restoring));
    }

    internal static LocalSync Review(string root, LocalBackups backups, IReadOnlyList<Package> packages, string releases)
    {
        var review = new LocalSync(root, backups);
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
        bool Published(string name, Version version, string hash) => version.Revision == 0 &&
            hashes.TryGetValue((Tag(name, version), name + ".dll"), out var digest) &&
            string.Equals(digest, "sha256:" + hash, StringComparison.OrdinalIgnoreCase);

        foreach (var p in packages)
        {
            if (p.BlockReason != null) { review.skipped.Add($"{p.Name}: {p.BlockReason}"); continue; }
            if (p.Installed == null) { review.skipped.Add($"{p.Name}: not installed locally."); continue; }
            if (p.Version == null || p.InstalledHash == null) { review.skipped.Add($"{p.Name}: not staged."); continue; }
            if (!p.LocalMismatch) { review.Matching++; continue; }
            if (!Published(p.Name, p.Version, p.Sha256))
            {
                review.skipped.Add($"{Tag(p.Name, p.Version)}: staged DLL not verified. Stage from GitHub first.");
                continue;
            }
            review.Compare(p.Name, p.Installed, p.Version, p.InstalledHash, p.Sha256, Published(p.Name, p.Installed, p.InstalledHash));
        }
        return review;
    }

    internal static LocalSync ReviewRestore(string root, LocalBackups backups, string id, IReadOnlyList<string> catalog)
    {
        var snapshot = backups.ForRestore(id);
        var review = new LocalSync(root, backups, snapshot);
        foreach (var file in snapshot.Data.Files)
        {
            if (!catalog.Contains(file.Name)) { review.skipped.Add($"{file.Name}: not in the release catalog."); continue; }
            var local = Dll(review.Mods, file.Name);
            if (!File.Exists(local)) { review.skipped.Add($"{file.Name}: not installed locally."); continue; }
            if (LocalBackups.Inspect(review.Input(file.Name), file.Name) != file)
                throw new InvalidDataException($"{file.Name}: backup DLL does not match the saved manifest.");
            var installed = LocalBackups.Inspect(local, file.Name);
            if (installed == file) { review.Matching++; continue; }
            review.Compare(file.Name, installed.Version, file.Version, installed.Sha256, file.Sha256, false);
        }
        return review;
    }

    public LocalBackups.Snapshot Apply(IReadOnlyCollection<string> selected, bool approved)
    {
        RequireGameClosed();
        CheckFolder(root);
        CheckFolder(Mods);
        var batch = Changes.Where(c => selected.Contains(c.Name)).ToArray();
        if (batch.Length == 0 || batch.Length != selected.Count)
            throw new InvalidOperationException("Select verified local replacements from this review only.");
        if (!approved && batch.Any(c => c.Downgrade))
            throw new InvalidOperationException("Replacing newer local builds requires explicit downgrade approval.");
        if (!approved && batch.Any(c => !c.Preselected))
            throw new InvalidOperationException("Review and explicitly approve these local replacements before continuing.");
        if (snapshot != null) backups.ForRestore(snapshot.Id);

        using var gate = new FileStream(Path.Combine(Mods, ".publisher-sync.lock"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        var work = Directory.CreateDirectory(Path.Combine(Mods, ".sync-" + Path.GetRandomFileName())).FullName;
        string Next(Change c) => Path.Combine(work, c.Name + ".next");
        string Backup(Change c) => Path.Combine(work, c.Name + ".previous");
        var replaced = new Stack<Change>(batch.Length);
        bool retain = false;
        try
        {
            // Snapshot the approved inputs, then durably save every original before any replacement.
            foreach (var c in batch)
            {
                File.Copy(Input(c.Name), Next(c));
                if (LocalBackups.Inspect(Next(c), c.Name) != new LocalBackups.Entry(c.Name, c.Target, c.After))
                    throw new InvalidOperationException($"{c.Name}: {(Restoring ? "backup" : "staged")} DLL changed since review. Review again.");
                if (InspectGit(c.Name, c.Target, c.Code, c.InstalledRelease) != c.Git)
                    throw new InvalidOperationException($"{c.Name}: Git state changed since review. Review again.");
            }
            var saved = backups.Capture(batch.Select(c => new LocalBackups.Entry(c.Name, c.Installed, c.Before)).ToArray(),
                Restoring ? "Before restore" : "Before sync");
            foreach (var c in batch)
            {
                string target = Dll(Mods, c.Name);
                if (Inventory.Hash(target) != c.Before)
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
            return saved;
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
