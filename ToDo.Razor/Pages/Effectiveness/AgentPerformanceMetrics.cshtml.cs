using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using ToDo.Context;
using ToDo.Entities;

namespace ToDo.Razor.Pages.Effectiveness;

public class AgentPerformanceMetricsModel : AgentEffectivenessPageModel
{
    public AgentPerformanceMetricsModel(ApplicationDbContext context, UserManager<ApplicationUser> userManager)
        : base(context, userManager) { }

    public double? AverageResponseTime { get; private set; }
    public double? P50ResponseTime { get; private set; }
    public double? P95ResponseTime { get; private set; }
    public double? RetryRate { get; private set; }
    public double? OutputRate { get; private set; }
    public double? FirstTokenMs { get; private set; }
    public int TimingSamples { get; private set; }
    public List<string> AgentNames { get; } = [];
    public List<double[]> BoxplotData { get; } = [];
    public List<string> RetryLabels { get; } = ["0 次", "1 次", "2 次", "3 次及以上"];
    public List<int> RetryValues { get; } = [];
    public List<string> TimingDates { get; } = [];
    public List<double?> TimingTrend { get; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAgentScopeAsync()) return Challenge();
        var jobs = await RunsAsync();
        var attempted = jobs.Where(j => j.Attempts > 0).ToList();
        for (int i = 0; i < 4; i++) RetryValues.Add(attempted.Count(j => Math.Min(j.Retries, 3) == i));
        if (attempted.Count > 0) RetryRate = Math.Round(100d * RetryValues.Skip(1).Sum() / attempted.Count, 1);

        var sessions = await SessionsAsync();
        var timed = sessions.Where(s => s.DurationMs > 0).ToList();
        var times = timed.Select(s => s.DurationMs / 1000d).Order().ToList();
        if (times.Count > 0)
        {
            AverageResponseTime = Math.Round(times.Average(), 2);
            P50ResponseTime = Math.Round(GetPercentile(times, .5), 2);
            P95ResponseTime = Math.Round(GetPercentile(times, .95), 2);
        }
        var withOutput = timed.Where(s => s.Output.HasValue).ToList();
        if (withOutput.Count > 0)
            OutputRate = Math.Round(withOutput.Sum(s => (double)s.Output!.Value) * 1000 / withOutput.Sum(s => (double)s.DurationMs), 2);
        foreach (var group in timed.GroupBy(s => s.AgentId).OrderByDescending(g => g.Count()).Take(6))
        {
            var sorted = group.Select(s => s.DurationMs / 1000d).Order().ToList();
            AgentNames.Add(group.First().Name);
            BoxplotData.Add(new[] { 0, .25, .50, .75, 1 }.Select(q => Math.Round(GetPercentile(sorted, q), 2)).ToArray());
        }
        var first = sessions.Where(s => s.Details.TimingSamples > 0).ToList();
        TimingSamples = first.Sum(s => s.Details.TimingSamples);
        if (TimingSamples > 0)
        {
            FirstTokenMs = Math.Round(first.Sum(s => (double)s.Details.FirstTokenMs) / TimingSamples, 1);
            foreach (var bucket in Buckets(first.Select(s => s.Started)))
            {
                var values = first.Where(s => s.Started >= bucket.Start && s.Started < bucket.End).ToList();
                TimingDates.Add(bucket.Label);
                TimingTrend.Add(values.Count == 0 ? null : Math.Round(values.Sum(s => (double)s.Details.FirstTokenMs)
                    / values.Sum(s => s.Details.TimingSamples), 1));
            }
        }
        return Page();
    }

    // 计算分位数 (样本排序后插值)
    private static double GetPercentile(List<double> sortedValues, double percentile)
    {
        if (sortedValues.Count == 0) return 0;
        if (sortedValues.Count == 1) return sortedValues[0];

        var index = (percentile * (sortedValues.Count - 1));
        var lower = (int)Math.Floor(index);
        var upper = (int)Math.Ceiling(index);
        var weight = index - lower;

        if (upper >= sortedValues.Count)
            return sortedValues[lower];

        return sortedValues[lower] * (1 - weight) + sortedValues[upper] * weight;
    }
}
