using System.Text.Json;
using System.Text.Json.Serialization;

namespace CopiumCore.Infrastructure.Metagraph;

public sealed record StorageHealth(string Status, ulong HeadRevision, string Engine);
public sealed record StorageRevision(ulong Revision, DateTimeOffset CommittedAtUtc, string? Author = null, string? Comment = null);
public sealed record TypedLiteral(string DataType, JsonElement Value);
public sealed record StorageLink(string Kind, [property: JsonConverter(typeof(GepIdConverter))] string FromId,
    [property: JsonConverter(typeof(GepIdConverter))] string ToId, bool Active, ulong Revision,
    string? SourcePort = null, string? TargetPort = null);
public sealed record StorageElement([property: JsonConverter(typeof(GepIdConverter))] string Id, string Kind, string Type,
    ulong Revision, Dictionary<string, TypedLiteral> Attributes,
    [property: JsonConverter(typeof(GepIdListConverter))] List<string>? Children = null, List<StorageLink>? Links = null);
public sealed record ProposalOperation(string OperationType,
    [property: JsonConverter(typeof(GepIdConverter))] string? TargetId = null, JsonElement? Payload = null);
public sealed record CreateStorageProposal(string AgentId, ulong BaseRevision, string Reason,
    IReadOnlyList<ProposalOperation> Operations, string? SessionId = null);
public sealed record StorageProposalDecision(bool Approve, string Reviewer, string? Comment = null);
public sealed record StorageProposal(string ProposalId, string Status, ulong BaseRevision,
    IReadOnlyList<ProposalOperation> Operations, ulong? CommittedRevision = null, string? AgentId = null, string? Reason = null);

public sealed class GepIdConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Number when reader.TryGetUInt64(out var value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        JsonTokenType.Null => null,
        _ => throw new JsonException("Expected a string or unsigned 64-bit GEP identifier.")
    };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

public sealed class GepIdListConverter : JsonConverter<List<string>>
{
    public override List<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Expected an array of GEP identifiers.");
        var result = new List<string>();
        var converter = new GepIdConverter();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            result.Add(converter.Read(ref reader, typeof(string), options) ?? throw new JsonException("GEP identifier cannot be null."));
        if (reader.TokenType != JsonTokenType.EndArray) throw new JsonException("Incomplete GEP identifier array.");
        return result;
    }

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var id in value) writer.WriteStringValue(id);
        writer.WriteEndArray();
    }
}
