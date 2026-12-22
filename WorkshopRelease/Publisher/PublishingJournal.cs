using System.IO;
using System.Text.Json;

namespace WorkshopPublisher;

// A Steam batch isn't transactional. Keep one durable receipt per account/mod, outside
// the staged folders. A timeout is never permission to repeat a create or append a note.
internal enum Phase { Sending, Reserved, Rejected, Submitted, Verified }
internal sealed record Entry(Request Request, Phase Phase, ulong? Id, string? PreviewHash, string? Error = null);

internal sealed class PublishingJournal(string root, ulong account)
{
    private readonly string directory = Path.Combine(root, account.ToString());
    private string FileFor(string name) => Path.Combine(directory, Inventory.RequireName(name) + ".json");

    internal FileStream Lock()
    {
        Directory.CreateDirectory(directory);
        try { return new FileStream(Path.Combine(directory,"batch.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) { throw new IOException("Another batch is active or the receipt directory is locked.", e); }
    }

    internal Entry? Read(string name)
    {
        var path = FileFor(name);
        if (!File.Exists(path)) return null;
        var record = JsonSerializer.Deserialize<Entry>(File.ReadAllText(path));
        if (record?.Request?.Package?.Name != name) throw new InvalidDataException("Invalid receipt: " + path);
        return record;
    }

    internal void Save(Entry record)
    {
        string path = FileFor(record.Request.Package.Name);
        string pending = path + ".pending";
        using (var stream = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, record);
            stream.Flush(true);
        }
        File.Move(pending, path, overwrite: true);
    }
}
