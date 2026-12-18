using System.Text.Json;
using System.Text.Json.Nodes;
using ToDo.Domain.AI;
using ToDo.Entities;

namespace ToDo.Domain;

// Optional provider counters; keep the existing session source and execution policy intact.
public sealed record AgentUsageDetails(long CoveredInput = 0, long Cached = 0, int CacheSamples = 0,
    long FirstTokenMs = 0, int TimingSamples = 0)
{
    private const string Key = "agentUsageV1";

    public static AgentUsageDetails Read(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(Key, out var data))
                return data.Deserialize<AgentUsageDetails>() ?? new();
        }
        catch (JsonException) { }
        return new();
    }

    public static void Record(AiSession session, AICompletionResult response)
    {
        var cached = response.CachedInputTokens;
        var first = response.FirstTokenMilliseconds;
        if (cached == null && first == null) return;
        try
        {
            if (JsonNode.Parse(session.MetadataJson) is not JsonObject root) return;
            var prior = Read(session.MetadataJson);
            var cacheValid = cached is >= 0 && cached <= response.InputTokens;
            root[Key] = JsonSerializer.SerializeToNode(new AgentUsageDetails(
                prior.CoveredInput + (cacheValid ? response.InputTokens!.Value : 0),
                prior.Cached + (cacheValid ? cached!.Value : 0), prior.CacheSamples + (cacheValid ? 1 : 0),
                prior.FirstTokenMs + (first is >= 0 ? first.Value : 0), prior.TimingSamples + (first is >= 0 ? 1 : 0)));
            session.MetadataJson = root.ToJsonString();
        }
        catch (JsonException) { /* Do not overwrite malformed historical metadata. */ }
        catch (ArgumentException) { /* Duplicate JSON keys: leave policy untouched. */ }
    }
}
