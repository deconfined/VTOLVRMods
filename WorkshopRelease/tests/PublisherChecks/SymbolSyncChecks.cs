using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;

namespace WorkshopPublisher;

internal static class SymbolSyncChecks
{
    private static void Expect(bool result, string message)
    {
        if (!result) throw new Exception(message);
    }

    private static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (Exception e) when (e.Message.Contains(reason, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new Exception("Expected rejection: " + reason);
    }

    internal static void Run(string sandbox)
    {
        var repo = Directory.CreateDirectory(Path.Combine(sandbox, "symbol-sync")).FullName;
        string root = Path.Combine(repo, "WorkshopRelease"), game = Path.Combine(repo, "Mods");
        var backups = new LocalBackups(Path.Combine(repo, "Backups"), game);
        string[] names = ["Repair", "Upgrade"];
        string Dll(string folder, string name) => Path.Combine(folder, name, name + ".dll");
        string Pdb(string folder, string name) => Path.ChangeExtension(Dll(folder, name), ".pdb");
        foreach (var name in names)
        {
            string project = Directory.CreateDirectory(Path.Combine(repo, name)).FullName;
            File.WriteAllText(Path.Combine(project, name + ".csproj"), "<Project />");
            string manifest = JsonSerializer.Serialize(new { Title = name,
                MetaData = new { DllName = name + ".dll", AllowLoadOnStart = true, ShowOnMainList = true } });
            File.WriteAllText(Path.Combine(project, "item.json"), manifest);
            foreach (string folder in new[] { root, game })
            {
                Directory.CreateDirectory(Path.Combine(folder, name));
                File.WriteAllText(Path.Combine(folder, name, "item.json"), folder == game ? "local settings" : manifest);
                if (name == "Repair" && folder == game)
                {
                    File.Copy(Dll(root, name), Dll(game, name));
                    continue;
                }
                int version = folder == root ? 2 : 1;
                var assembly = new PersistedAssemblyBuilder(new AssemblyName(name) { Version = new Version(version, 0, 0, 0) }, typeof(object).Assembly);
                assembly.DefineDynamicModule(name);
                assembly.Save(Dll(folder, name));
                File.WriteAllText(Pdb(folder, name), $"{name} symbols v{version}");
            }
        }

        string Release(string name, int version, string folder, string? digest) => JsonSerializer.Serialize(new
        {
            tag_name = $"{name}/v{version}.0.0", draft = false, prerelease = false,
            assets = new[] { new { name = name + ".dll", digest = (string?)("sha256:" + Inventory.Hash(Dll(folder, name))) },
                new { name = name + ".pdb", digest } }
        });
        string Current(string name) => Release(name, 2, root, "sha256:" + Inventory.Hash(Pdb(root, name)).ToLowerInvariant());
        var oldDll = Inventory.Hash(Dll(game, "Upgrade"));
        string oldSymbols = Pdb(game, "Upgrade"), missing = Pdb(game, "Repair"), staged = Pdb(root, "Repair");
        var oldHash = Inventory.Hash(oldSymbols);
        string current = string.Join('\n', names.Select(Current));
        var releases = new GitHubReleases(current + "\n" + Release("Upgrade", 1, game, "sha256:" + oldHash));
        IReadOnlyList<Package> Catalog() => Inventory.Scan(root, game, names, "Local", null).Packages;
        LocalSync Review() => LocalSync.Review(root, backups, Catalog(), releases);
        LocalSync Restore(LocalBackups.Snapshot s) => LocalSync.ReviewRestore(root, backups, s.Id, names, releases);

        var initial = Catalog();
        var review = Review();
        Expect(initial[0].LocalMismatch && review.Changes[0] is { PdbOnly: true, Preselected: true, BeforePdb: null } &&
            review.Changes[1] is { PdbOnly: false, Preselected: false } && review.Matching == 0,
            "A matching DLL hid a missing PDB or bypassed DLL approval");
        foreach (var digest in new[] { null, "sha256:" + oldHash })
        {
            var invalid = new GitHubReleases(Release("Repair", 2, root, digest));
            var rejected = LocalSync.Review(root, backups, [initial[0]], invalid);
            Expect(rejected.Changes.Count == 0 && rejected.Skipped.Single().Contains("PDB"), "Unverified release symbols offered for sync");
        }
        var original = File.ReadAllBytes(staged);
        File.Delete(staged);
        Expect(Review().Skipped.Single().Contains("PDB"), "Missing advertised PDB treated as a legacy release");
        File.WriteAllText(staged, "changed after review");
        Reject(() => review.Apply(names, true), "staged PDB changed");
        File.WriteAllBytes(staged, original);
        File.AppendAllText(Dll(root, "Repair"), "changed after review");
        Reject(() => review.Apply(["Repair"], false), "staged DLL changed");
        File.Copy(Dll(game, "Repair"), Dll(root, "Repair"), true);
        File.WriteAllText(missing, "appeared after review");
        Reject(() => review.Apply(names, true), "installed PDB changed");
        Expect(File.ReadAllText(missing) == "appeared after review", "Overwrote a newly created symbol file");
        File.Delete(missing);

        // A locked second PDB must roll back both the first addition and its own DLL.
        using (File.Open(oldSymbols, FileMode.Open, FileAccess.Read, FileShare.Read))
            Reject(() => review.Apply(names, true), "Could not replace Upgrade.pdb");
        Expect(!File.Exists(missing) && Inventory.Hash(Dll(game, "Upgrade")) == oldDll && Inventory.Hash(oldSymbols) == oldHash &&
            !Directory.EnumerateFileSystemEntries(game, ".*").Any(), "A PDB lock left a partial installation");

        LocalBackups.Snapshot saved;
        // This handle allows reading, but would prevent even a byte-identical DLL replacement.
        using (File.Open(Dll(game, "Repair"), FileMode.Open, FileAccess.Read, FileShare.Read))
            saved = review.Apply(names, true);
        var savedPdb = Path.Combine(backups.Folder(saved.Id), "Upgrade.pdb");
        Expect(Review().Matching == 2 && Inventory.Hash(savedPdb) == oldHash &&
            saved.Data.Files[0].Pdb is { Sha256: null } && names.All(n => File.ReadAllText(Path.Combine(game, n, "item.json")) == "local settings"),
            "DLL/PDB sync did not preserve originals, missing-symbol state or local settings");
        var restore = Restore(saved);
        Reject(() => restore.Apply(["Repair"], false), "explicitly approve");
        var undo = restore.Apply(names, true);
        Expect(!File.Exists(missing) && Inventory.Hash(oldSymbols) == oldHash && Inventory.Hash(Dll(game, "Upgrade")) == oldDll,
            "Restore did not reinstate the old release pair and original PDB absence");
        Restore(undo).Apply(names, true);
        Expect(Review().Matching == 2, "Undo did not recover both verified PDBs");

        File.WriteAllText(missing, "stale local symbols");
        var repair = Review();
        Expect(repair.Changes.Single() is { PdbOnly: true, Preselected: true } && repair.Matching == 1,
            "A stale PDB beside a current DLL was not independently repairable");
        File.AppendAllText(missing, " changed");
        Reject(() => repair.Apply(["Repair"], false), "installed PDB changed");
        var stale = Review().Apply(["Repair"], false);
        Expect(Inventory.Hash(missing) == Inventory.Hash(staged) && Restore(stale).Changes.Count == 0 &&
            File.ReadAllText(Path.Combine(backups.Folder(stale.Id), "Repair.pdb")) == "stale local symbols changed",
            "Unverified symbols must be backed up but never reinstalled");
        File.AppendAllText(savedPdb, "tampered");
        Reject(() => restore.Apply(["Upgrade"], true), "backup PDB changed");
        Reject(() => Restore(saved), "backup PDB does not match");
        Expect(Review().Matching == 2, "Tampered symbol backup changed the installation");
        Console.WriteLine("Passed: missing and stale PDBs, exact-tag trust, mixed rollback, paired restore, undo and tampering");
    }
}
