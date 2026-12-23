using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WorkshopPublisher;

// A snapshot belongs to one Mods directory, not to a Steam login or a particular checkout.
internal sealed class LocalBackups(string directory, string mods)
{
    internal sealed record Entry(string Name, Version Version, string Sha256);
    internal sealed record Manifest(string Mods, DateTimeOffset CreatedUtc, string Reason, Entry[] Files);
    internal sealed record Snapshot(string Id, Manifest Data)
    {
        public string Label => $"{Data.CreatedUtc.LocalDateTime:yyyy-MM-dd HH:mm:ss}   ·   {Data.Reason}   ·   " +
            $"{Data.Files.Length} {(Data.Files.Length == 1 ? "DLL" : "DLLs")}";
    }

    private const string ManifestFile = "manifest.json";
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };
    public string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    public string Mods { get; } = Path.IsPathFullyQualified(mods)
        ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(mods))
        : throw new InvalidDataException("The Mods folder must be an absolute path.");

    internal static Entry Inspect(string file, string name)
    {
        var assembly = AssemblyName.GetAssemblyName(file);
        if (assembly.Name != name || assembly.Version == null)
            throw new InvalidDataException($"Unexpected assembly identity for {name}.dll.");
        return new Entry(name, assembly.Version, Inventory.Hash(file));
    }

    private static string Identity(DateTimeOffset time, byte[] manifest) =>
        time.UtcDateTime.ToString("yyyyMMdd-HHmmss'Z'-", CultureInfo.InvariantCulture) + Convert.ToHexString(SHA256.HashData(manifest));

    private void CheckRoot()
    {
        if (Root.Equals(Mods, StringComparison.OrdinalIgnoreCase) ||
            Root.StartsWith(Mods + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            (Directory.Exists(Root) && File.GetAttributes(Root).HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidDataException($"Backups require an unlinked directory outside the Mods folder: {Root}");
    }

    internal Snapshot Capture(Entry[] originals, string reason)
    {
        if (originals.Length == 0) throw new InvalidOperationException("No installed DLLs to back up.");
        CheckRoot();
        var pending = Path.Combine(Root, ".pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pending);
        try
        {
            foreach (var expected in originals)
            {
                var source = LocalSync.Dll(Mods, expected.Name);
                string copy = Path.Combine(pending, expected.Name + ".dll");
                using (var input = File.OpenRead(source))
                using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
                if (Inspect(copy, expected.Name) != expected)
                    throw new InvalidOperationException($"{expected.Name}: installed DLL changed since review. Review again.");
            }
            var data = new Manifest(Mods, DateTimeOffset.UtcNow, reason, originals);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json);
            var id = Identity(data.CreatedUtc, bytes);
            using (var stream = new FileStream(Path.Combine(pending, ManifestFile), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            Directory.Move(pending, Path.Combine(Root, id));
            return Read(id);
        }
        finally
        {
            if (Directory.Exists(pending)) Directory.Delete(pending, recursive: true);
        }
    }

    internal string Folder(string id)
    {
        if (!Regex.IsMatch(id, @"\A[0-9]{8}-[0-9]{6}Z-[0-9A-F]{64}\z"))
            throw new InvalidDataException("Invalid backup identifier.");
        CheckRoot();
        return ReleaseSource.SourcePath(Root, id);
    }

    private Snapshot Read(string id)
    {
        var path = ReleaseSource.SourcePath(Folder(id), ManifestFile);
        byte[] bytes = File.ReadAllBytes(path);
        var data = JsonSerializer.Deserialize<Manifest>(bytes, Json);
        if (data == null || Identity(data.CreatedUtc, bytes) != id || data.Files.Length == 0)
            throw new InvalidDataException("The backup manifest is incomplete or has changed.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in data.Files)
            if (entry == null || !names.Add(Inventory.RequireName(entry.Name)) ||
                entry.Sha256.Length != 64 || !entry.Sha256.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Invalid or duplicate DLL in the backup manifest.");
        return new Snapshot(id, data);
    }

    internal Snapshot ForRestore(string id)
    {
        var snapshot = Read(id);
        if (!snapshot.Data.Mods.Equals(Mods, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Backup belongs to another installation.");
        return snapshot;
    }

    internal List<Snapshot> History(Action<string> warn)
    {
        CheckRoot();
        var snapshots = new List<Snapshot>();
        if (!Directory.Exists(Root)) return snapshots;
        foreach (var dir in new DirectoryInfo(Root).EnumerateDirectories())
        {
            if (dir.Name.StartsWith('.')) continue;
            try
            {
                var snapshot = Read(dir.Name);
                if (snapshot.Data.Mods.Equals(Mods, StringComparison.OrdinalIgnoreCase)) snapshots.Add(snapshot);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                warn($"Skipped unreadable backup {dir.Name}: {e.Message}");
            }
        }
        snapshots.Sort((a, b) => b.Data.CreatedUtc.CompareTo(a.Data.CreatedUtc));
        return snapshots;
    }
}
