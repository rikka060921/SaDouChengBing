using System.Text.Json;
using System.Text.Json.Nodes;
using ToDo.Domain.AI;
using ToDo.Entities;

namespace ToDo.Domain;

// Optional provider counters; keep the existing session source and execution policy intact.
public sealed record AgentUsageDetails(long CoveredInput = 0, long Cached = 0, int CacheSamples = 0,
    long FirstTokenMs = 0, int TimingSamples = 0)
{
    public sealed record Stage(string Name, string Model, int Calls, long? Input, long? Output, decimal? Cost, int Priced);
    private const string StageKey = "agentStagesV1";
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

    public static IReadOnlyList<Stage> Stages(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(StageKey, out var data))
                return (data.Deserialize<List<Stage>>() ?? []).Where(s => s != null && !string.IsNullOrWhiteSpace(s.Name)
                    && !string.IsNullOrWhiteSpace(s.Model) && s.Calls > 0 && s.Priced >= 0 && s.Priced <= s.Calls
                    && s.Input is not < 0 && s.Output is not < 0 && s.Cost is not < 0).ToList();
        }
        catch (JsonException) { }
        return [];
    }

    // 一次模型返回只累计一次；辅助调用不创建额外对话轮次，也不替换主模型名称。
    public static void RecordCall(AiSession session, AICompletionResult response, string stage, long durationMs)
    {
        if (response.InputTokens.HasValue) session.InputTokens = (session.InputTokens ?? 0) + response.InputTokens.Value;
        if (response.OutputTokens.HasValue) session.OutputTokens = (session.OutputTokens ?? 0) + response.OutputTokens.Value;
        if (response.EstimatedCost.HasValue) session.EstimatedCost = (session.EstimatedCost ?? 0) + response.EstimatedCost.Value;
        session.DurationMilliseconds += Math.Max(0, durationMs);
        Record(session, response, stage);
    }

    public static void Record(AiSession session, AICompletionResult response, string? stage = null)
    {
        var cached = response.CachedInputTokens;
        var first = response.FirstTokenMilliseconds;
        if (cached == null && first == null && stage == null) return;
        try
        {
            if (JsonNode.Parse(session.MetadataJson) is not JsonObject root) return;
            var prior = Read(session.MetadataJson);
            var cacheValid = cached is >= 0 && cached <= response.InputTokens;
            root[Key] = JsonSerializer.SerializeToNode(new AgentUsageDetails(
                prior.CoveredInput + (cacheValid ? response.InputTokens!.Value : 0),
                prior.Cached + (cacheValid ? cached!.Value : 0), prior.CacheSamples + (cacheValid ? 1 : 0),
                prior.FirstTokenMs + (first is >= 0 ? first.Value : 0), prior.TimingSamples + (first is >= 0 ? 1 : 0)));
            if (stage != null)
            {
                var stages = Stages(session.MetadataJson).ToList();
                var model = string.IsNullOrWhiteSpace(response.ModelName) ? "未记录" : response.ModelName;
                var old = stages.FirstOrDefault(r => r.Name == stage && r.Model == model)
                    ?? new Stage(stage, model, 0, null, null, null, 0);
                stages.Remove(old);
                stages.Add(new Stage(stage, model, old.Calls + 1,
                    response.InputTokens is int input ? (old.Input ?? 0) + input : old.Input,
                    response.OutputTokens is int output ? (old.Output ?? 0) + output : old.Output,
                    response.EstimatedCost is decimal cost ? (old.Cost ?? 0) + cost : old.Cost,
                    old.Priced + (response.EstimatedCost.HasValue ? 1 : 0)));
                root[StageKey] = JsonSerializer.SerializeToNode(stages);
            }
            session.MetadataJson = root.ToJsonString();
        }
        catch (JsonException) { /* Do not overwrite malformed historical metadata. */ }
        catch (ArgumentException) { /* Duplicate JSON keys: leave policy untouched. */ }
    }
}
