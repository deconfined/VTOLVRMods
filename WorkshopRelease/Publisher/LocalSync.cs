using System.Diagnostics;
using System.IO;

namespace WorkshopPublisher;

// Review and restore use one guarded transaction for the DLL and its optional
// symbols. Local manifests, settings and the Steam queue are never part of it.
internal sealed class LocalSync
{
    internal sealed record Change(string Name, Version Installed, Version Target, string Before, string After,
        ManagedComparison? Code, SourceEvidence? Git, bool InstalledRelease, bool Restoring,
        string? BeforePdb, string? AfterPdb)
    {
        public bool PdbOnly => Before == After;
        public bool HasPdb => BeforePdb != null || AfterPdb != null;
        public bool Downgrade => Installed > Target;
        public bool Unreleased => Git?.Unreleased == true || Code?.InstalledDirty == true;
        private bool VerifiedUpgrade => !Restoring && Installed < Target && InstalledRelease;
        public bool Preselected => !Restoring && (PdbOnly || (!Unreleased && Git?.Known == true && Code?.Equivalent != null &&
            (VerifiedUpgrade || (Installed == Target && Code.Equivalent.Value))));
        private string Decision => Downgrade ? "Downgrade" : Unreleased ? "Unreleased changes" :
            Restoring ? "Restore from backup" : Git?.Known != true || Code?.Equivalent == null ? "Unknown · review required" :
            VerifiedUpgrade ? "Verified upgrade" : Code.Equivalent == false ? "Functional differences" :
            Installed == Target ? "Equivalent build" : "Unverified upgrade · review required";
        public string Files => PdbOnly ? "PDB only" : BeforePdb != AfterPdb ? "DLL + PDB" : "DLL only";
        private string PdbAction => AfterPdb == null ? "Remove the PDB added since this backup." :
            BeforePdb == null ? "Add missing PDB." : "Replace mismatched PDB.";
        public string Summary => PdbOnly ? $"{Name}   ·   {Inventory.VersionLabel(Target)}   ·   {Files}" :
            $"{Name}   ·   {Inventory.VersionLabel(Installed)} → {Inventory.VersionLabel(Target)}   ·   {Files}   ·   {Decision}";
        public string Explanation => PdbOnly ? $"{PdbAction} The DLL already matches GitHub and will not be rewritten." :
            $"{Code!.Summary}\n{Git!.Summary}" + (BeforePdb == AfterPdb ? "" : $"\n{PdbAction}");
        public string ResultHashes => $"DLL SHA-256: {After[..12]}" +
            (AfterPdb != null ? $"   PDB SHA-256: {AfterPdb[..12]}" : HasPdb ? "   PDB removed" : "");
        public string Details => (PdbOnly ? "" : $"{Code!.Summary}\n{Code.Details}\n\n{Git!.Summary}\n{Git.Details}\n\n") +
            $"Installed DLL SHA-256: {Before}\nTarget DLL SHA-256: {After}" +
            (HasPdb ? $"\nInstalled PDB SHA-256: {BeforePdb ?? "absent"}\nTarget PDB SHA-256: {AfterPdb ?? "absent"}" : "");
    }

    private readonly record struct Part(string Name, bool Symbols, string? Before, string? After)
    {
        public string FileName => Name + (Symbols ? ".pdb" : ".dll");
        public string Kind => Symbols ? "PDB" : "DLL";
        public string In(string folder) => Symbols ? Pdb(folder, Name) : Dll(folder, Name);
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
    public string Summary
    {
        get
        {
            int symbols = changes.Count(c => c.PdbOnly);
            return $"Matching: {Matching}   ·   DLL changes: {changes.Count - symbols}   ·   PDB only: {symbols}   ·   Skipped: {skipped.Count}";
        }
    }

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

    internal static string Pdb(string folder, string name) => ReleaseSource.SourcePath(
        ReleaseSource.SourcePath(folder, Inventory.RequireName(name)), name + ".pdb");

    private string Input(string name, bool symbols = false) => snapshot == null
        ? (symbols ? Pdb(root, name) : Dll(root, name))
        : ReleaseSource.SourcePath(backups.Folder(snapshot.Id), Inventory.RequireName(name) + (symbols ? ".pdb" : ".dll"));

    private SourceEvidence InspectGit(string name, Version target, ManagedComparison code, bool installedRelease) =>
        SourceEvidence.Inspect(repository, name, GitHubReleases.Tag(name, target), installedRelease ? null : code.InstalledCommit);

    private void Compare(string name, Version installed, Version target, string before, string after,
        string? beforePdb, string? afterPdb, GitHubReleases releases)
    {
        if (!releases.MatchesDll(name, target, after))
        {
            skipped.Add($"{GitHubReleases.Tag(name, target)}: " + (Restoring
                ? "backup DLL not verified against GitHub. The backup is retained but cannot be installed."
                : "staged DLL not verified. Stage from GitHub first."));
            return;
        }
        if ((!Restoring || afterPdb != null) && !releases.MatchesPdb(name, target, afterPdb))
        {
            skipped.Add($"{name}: " + (Restoring
                ? "backup PDB not verified for this DLL's release. The backup is retained."
                : "staged PDB missing or not verified for this DLL's release. Stage from GitHub first."));
            return;
        }
        if (before == after && beforePdb == afterPdb) { Matching++; return; }

        bool installedRelease = releases.MatchesDll(name, installed, before);
        if (Restoring && beforePdb != null && afterPdb == null &&
            (!installedRelease || !releases.MatchesPdb(name, installed, beforePdb)))
        {
            skipped.Add($"{name}: restore would remove unverified local symbols.");
            return;
        }
        // No code or source history can be overwritten by a PDB-only repair.
        var code = before == after ? null : ManagedComparison.Compare(Dll(Mods, name), Input(name));
        var git = code == null ? null : InspectGit(name, target, code, installedRelease);
        changes.Add(new Change(name, installed, target, before, after, code, git, installedRelease, Restoring, beforePdb, afterPdb));
    }

    internal static LocalSync Review(string root, LocalBackups backups, IReadOnlyList<Package> packages, GitHubReleases releases)
    {
        var review = new LocalSync(root, backups);
        foreach (var p in packages)
        {
            if (p.BlockReason != null) { review.skipped.Add($"{p.Name}: {p.BlockReason}"); continue; }
            if (p.Installed == null) { review.skipped.Add($"{p.Name}: not installed locally."); continue; }
            if (p.Version == null || p.InstalledHash == null) { review.skipped.Add($"{p.Name}: not staged."); continue; }
            if (p.LocalPdbError != null) { review.skipped.Add($"{p.Name}: {p.LocalPdbError}"); continue; }
            review.Compare(p.Name, p.Installed, p.Version, p.InstalledHash, p.Sha256, p.InstalledPdbHash, p.PdbHash, releases);
        }
        return review;
    }

    internal static LocalSync ReviewRestore(string root, LocalBackups backups, string id, IReadOnlyList<string> catalog, GitHubReleases releases)
    {
        var snapshot = backups.ForRestore(id);
        var review = new LocalSync(root, backups, snapshot);
        foreach (var file in snapshot.Data.Files)
        {
            if (!catalog.Contains(file.Name)) { review.skipped.Add($"{file.Name}: not in the release catalog."); continue; }
            var local = Dll(review.Mods, file.Name);
            if (!File.Exists(local)) { review.skipped.Add($"{file.Name}: not installed locally."); continue; }
            var saved = LocalBackups.Inspect(review.Input(file.Name), file.Name, file.Pdb == null ? null : review.Input(file.Name, true));
            if (saved.Pdb != file.Pdb)
                throw new InvalidDataException($"{file.Name}: backup PDB does not match the saved manifest.");
            if (saved != file)
                throw new InvalidDataException($"{file.Name}: backup DLL does not match the saved manifest.");
            var installed = LocalBackups.Inspect(local, file.Name, file.Pdb == null ? null : Pdb(review.Mods, file.Name));
            review.Compare(file.Name, installed.Version, file.Version, installed.Sha256, file.Sha256,
                installed.Pdb?.Sha256, file.Pdb?.Sha256, releases);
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
        string Next(Part part) => Path.Combine(work, part.FileName + ".next");
        string Backup(Part part) => Path.Combine(work, part.FileName + ".previous");
        var parts = new List<Part>(batch.Length * 2);
        var replaced = new Stack<Part>(batch.Length * 2);
        bool retain = false;
        try
        {
            // Recheck both sides of each reviewed pair, including a DLL that
            // won't be rewritten. Copy only the files we are about to install.
            string Prepare(Part part)
            {
                string input = Input(part.Name, part.Symbols);
                parts.Add(part);
                if (part.Before == part.After || part.After == null) return input;
                File.Copy(input, Next(part));
                return Next(part);
            }

            string origin = Restoring ? "backup" : "staged";
            foreach (var c in batch)
            {
                var dll = Prepare(new Part(c.Name, false, c.Before, c.After));
                var pdb = c.HasPdb ? Prepare(new Part(c.Name, true, c.BeforePdb, c.AfterPdb)) : null;
                var input = LocalBackups.Inspect(dll, c.Name, pdb);
                if (input.Version != c.Target || input.Sha256 != c.After)
                    throw new InvalidOperationException($"{c.Name}: {origin} DLL changed since review. Review again.");
                if (input.Pdb?.Sha256 != c.AfterPdb)
                    throw new InvalidOperationException($"{c.Name}: {origin} PDB changed since review. Review again.");
                if (c.Code != null && InspectGit(c.Name, c.Target, c.Code, c.InstalledRelease) != c.Git)
                    throw new InvalidOperationException($"{c.Name}: Git state changed since review. Review again.");
            }
            var saved = backups.Capture(batch.Select(c => new LocalBackups.Entry(c.Name, c.Installed, c.Before,
                c.HasPdb ? new LocalBackups.Symbols(c.BeforePdb) : null)).ToArray(), Restoring ? "Before restore" : "Before sync");
            foreach (var part in parts)
            {
                string target = part.In(Mods);
                if (Inventory.OptionalHash(target) != part.Before)
                    throw new InvalidOperationException($"{part.Name}: installed {part.Kind} changed since review. Review again.");
                if (part.Before == part.After) continue;
                RequireGameClosed();
                try
                {
                    if (part.Before == null) File.Move(Next(part), target);
                    else if (part.After == null) File.Move(target, Backup(part));
                    else File.Replace(Next(part), target, Backup(part));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Windows can move the original to the backup before reporting a failed replacement.
                    if (File.Exists(Backup(part))) replaced.Push(part);
                    throw new IOException($"Could not replace {part.FileName}: {ex.Message}", ex);
                }
                replaced.Push(part);
                if (Inventory.OptionalHash(Backup(part)) != part.Before || Inventory.OptionalHash(target) != part.After)
                    throw new IOException($"{part.Name}: local {part.Kind} verification failed.");
            }
            return saved;
        }
        catch (Exception error)
        {
            bool restore = replaced.Count > 0;
            while (replaced.TryPop(out var part))
            {
                try
                {
                    string target = part.In(Mods);
                    if (part.Before != null) File.Move(Backup(part), target, overwrite: true);
                    else if (Inventory.OptionalHash(target) == part.After) File.Delete(target);
                    else retain = true;
                }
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
