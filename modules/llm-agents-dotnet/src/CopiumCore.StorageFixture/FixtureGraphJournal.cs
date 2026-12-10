using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;

internal sealed record GraphJournalEntry(StorageProposal Proposal, StorageEvent? Event, StorageElement[] Updates);

internal sealed class FixtureGraphJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string? path;

    public FixtureGraphJournal(string? path)
    {
        this.path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
    }

    public void Read(Action<GraphJournalEntry> apply)
    {
        if (path is null || !File.Exists(path)) return;
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        using var reader = new StreamReader(file);
        long durableLength = 0;
        while (reader.ReadLine() is { } line)
        {
            var lineLength = System.Text.Encoding.UTF8.GetByteCount(line) + 1;
            if (durableLength + lineLength > file.Length)
            {
                // A complete journal record always ends with a newline.
                file.SetLength(durableLength);
                return;
            }

            var entry = JsonSerializer.Deserialize<GraphJournalEntry>(line, JsonOptions)
                ?? throw new InvalidDataException("The local graph journal contains an empty record.");
            apply(entry);
            durableLength += lineLength;
        }
    }

    public void Append(GraphJournalEntry entry)
    {
        if (path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        var start = file.Position;
        try
        {
            file.Write(JsonSerializer.SerializeToUtf8Bytes(entry, JsonOptions));
            file.WriteByte((byte)'\n');
            file.Flush(flushToDisk: true);
        }
        catch (IOException)
        {
            file.SetLength(start);
            throw;
        }
    }

    public void Clear()
    {
        if (path is not null) File.Delete(path);
    }
}
