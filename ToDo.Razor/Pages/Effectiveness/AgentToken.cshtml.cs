using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using ToDo.Context;
using ToDo.Entities;

namespace ToDo.Razor.Pages.Effectiveness;

public class AgentTokenModel : AgentEffectivenessPageModel
{
    public AgentTokenModel(ApplicationDbContext context, UserManager<ApplicationUser> userManager)
        : base(context, userManager) { }

    public long? TotalInputTokens { get; private set; }
    public long? TotalOutputTokens { get; private set; }
    public long? TotalTokens => TotalInputTokens == null && TotalOutputTokens == null
        ? null : TotalInputTokens.GetValueOrDefault() + TotalOutputTokens.GetValueOrDefault();
    public decimal? EstimatedCost { get; private set; }
    public List<Usage> CostDetails { get; private set; } = [];
    public int PartialCosts { get; private set; }
    public int CostSamples { get; private set; }
    public int SessionCount { get; private set; }
    public int CompleteSamples { get; private set; }
    public long? Cached { get; private set; }
    public long? CoveredInput { get; private set; }
    public List<string> TrendDays { get; } = [];
    public List<long?> TrendInputTokens { get; } = [];
    public List<long?> TrendOutputTokens { get; } = [];
    public List<string> AgentNames { get; } = [];
    public List<long> AgentTokens { get; } = [];
    public List<Row> Rows { get; private set; } = [];
    public record Row(string Name, string Model, int Sessions, long? Input, long? Output, decimal? Cost, int Priced);

    public static string ModelLabel(Usage s)
    {
        var models = s.Stages.Select(r => r.Model).Distinct().ToList();
        if (models.Count == 0) return string.IsNullOrWhiteSpace(s.ModelName) ? "未记录" : s.ModelName;
        if (s.Stages.Sum(r => r.Input) != (s.Input ?? 0) || s.Stages.Sum(r => r.Output) != (s.Output ?? 0)
            || s.Stages.Sum(r => r.Cost) != (s.Cost ?? 0)) return "含未分项用量";
        return models.Count == 1 ? models[0] : "多模型";
    }

    private static long? Sum(IEnumerable<int?> values)
    {
        var known = values.OfType<int>().ToArray();
        return known.Length == 0 ? null : known.Sum(v => (long)v);
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAgentScopeAsync()) return Challenge();
        var sessions = await SessionsAsync();
        SessionCount = sessions.Count;
        Filter = null;
        PartialCosts = sessions.Count(s => s.Cost.HasValue && s.Stages.Any(x => x.Calls != x.Priced));
        CostDetails = Paginate(sessions.OrderByDescending(s => s.Cost).ThenByDescending(s => s.Started).ThenByDescending(s => s.SessionId));
        CompleteSamples = sessions.Count(s => s.Input.HasValue && s.Output.HasValue);
        TotalInputTokens = Sum(sessions.Select(s => s.Input));
        TotalOutputTokens = Sum(sessions.Select(s => s.Output));
        CostSamples = sessions.Count(s => s.Cost.HasValue);
        EstimatedCost = CostSamples == 0 ? null : sessions.Sum(s => s.Cost);
        if (sessions.Any(s => s.Details.CacheSamples > 0))
        {
            Cached = sessions.Sum(s => s.Details.Cached);
            CoveredInput = sessions.Sum(s => s.Details.CoveredInput);
        }
        foreach (var bucket in Buckets(sessions.Select(s => s.Started)))
        {
            var part = sessions.Where(s => s.Started >= bucket.Start && s.Started < bucket.End).ToList();
            TrendDays.Add(bucket.Label);
            TrendInputTokens.Add(part.Count == 0 ? 0 : Sum(part.Select(s => s.Input)));
            TrendOutputTokens.Add(part.Count == 0 ? 0 : Sum(part.Select(s => s.Output)));
        }
        Rows = sessions.GroupBy(s => new { s.AgentId, ModelName = ModelLabel(s) }).Select(g => new Row(g.First().Name,
            string.IsNullOrWhiteSpace(g.Key.ModelName) ? "未记录" : g.Key.ModelName, g.Count(),
            Sum(g.Select(s => s.Input)), Sum(g.Select(s => s.Output)),
            g.Any(s => s.Cost.HasValue) ? g.Sum(s => s.Cost) : null, g.Count(s => s.Cost.HasValue)))
            .OrderByDescending(r => r.Input.GetValueOrDefault() + r.Output.GetValueOrDefault()).ToList();
        var ranking = sessions.Where(s => s.Input.HasValue || s.Output.HasValue).GroupBy(s => s.AgentId)
            .Select(g => new { g.First().Name, Tokens = g.Sum(x => (long)(x.Input ?? 0) + (x.Output ?? 0)) })
            .OrderByDescending(r => r.Tokens).Take(6);
        foreach (var row in ranking)
        {
            AgentNames.Add(row.Name);
            AgentTokens.Add(row.Tokens);
        }
        return Page();
    }
}
