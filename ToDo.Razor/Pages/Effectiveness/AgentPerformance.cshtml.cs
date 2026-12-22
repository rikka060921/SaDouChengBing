using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ToDo.Domain;
using ToDo.Domain.Options;
using ToDo.Context;
using ToDo.Entities;

namespace ToDo.Razor.Pages.Effectiveness;

public class AgentPerformanceModel : AgentEffectivenessPageModel
{
    public AgentPerformanceModel(ApplicationDbContext context, UserManager<ApplicationUser> userManager, IOptions<AgentAutomationOptions> options)
        : base(context, userManager) => ConcurrencyLimit = Math.Clamp(options.Value.MaxConcurrency, 1, 16);

    public AgentAutomationMetrics Automation { get; private set; } = new();
    public int FailedInRange { get; private set; }
    public int RunningTaskCount { get; private set; }
    public int RunningCount { get; private set; }
    public int ConcurrencyLimit { get; }
    public int ExecutionCount { get; private set; }
    public int TodayCount { get; private set; }
    public int YesterdayCount { get; private set; }
    public int QueueWaitingCount { get; private set; }
    public long MaxQueueWaitSeconds { get; private set; }
    public List<string> TrendDays { get; } = [];
    public List<object> TrendSeries { get; } = [];
    public List<Row> AgentRows { get; } = [];
    public record Row(string Name, int Running, int Started, int Failed, string CurrentTaskTitle);

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAgentScopeAsync()) return Challenge();
        Automation = await AgentAutomationMetrics.LoadAsync(Context, ProjectIds, MemberId,
            IsAllHistory ? null : RangeStart, IsAllHistory ? null : RangeEndExclusive, HttpContext.RequestAborted);
        var runs = await RunsAsync(includeLive: true);
        TodayCount = runs.Count(r => r.Started?.Date == Now.Date);
        YesterdayCount = runs.Count(r => r.Started?.Date == Now.Date.AddDays(-1));
        var active = runs.Where(r => r.Status == AgentWorkItemStatus.Running).ToList();
        RunningCount = active.Count;
        RunningTaskCount = active.Where(r => r.TaskId.HasValue).DistinctBy(r => r.TaskId).Count();
        var pending = runs.Where(r => (r.Status is AgentWorkItemStatus.Pending or AgentWorkItemStatus.Retrying)
            && r.Next <= Now).ToList();
        QueueWaitingCount = pending.Count;
        MaxQueueWaitSeconds = pending.Count == 0 ? 0 : (long)pending.Max(r => (Now - r.Next).TotalSeconds);
        var selected = runs.Where(r => InSelectedRange(r.Created)).ToList();
        ExecutionCount = selected.Count;
        FailedInRange = selected.Count(r => r.Status == AgentWorkItemStatus.Failed);
        var buckets = Buckets(selected.Select(r => r.Created)).ToList();
        TrendDays.AddRange(buckets.Select(b => b.Label));
        var top = selected.GroupBy(r => r.AgentId).OrderByDescending(g => g.Count()).Take(4).Select(g => g.Key).ToHashSet();
        foreach (var group in selected.GroupBy(r => top.Contains(r.AgentId) ? r.AgentId : 0))
            TrendSeries.Add(new { name = group.Key == 0 ? "其他" : group.First().Name, type = "bar", stack = "total",
                data = buckets.Select(b => group.Count(r => r.Created >= b.Start && r.Created < b.End)).ToArray() });
        foreach (var group in runs.Where(r => InSelectedRange(r.Created) ||
                     r.Status is AgentWorkItemStatus.Running or AgentWorkItemStatus.Pending or AgentWorkItemStatus.Retrying)
            .GroupBy(r => r.AgentId)
            .OrderByDescending(g => g.Count(r => r.Status == AgentWorkItemStatus.Running)))
        {
            var live = group.Where(r => r.Status == AgentWorkItemStatus.Running).ToList();
            var period = group.Where(r => InSelectedRange(r.Created)).ToList();
            AgentRows.Add(new Row(group.First().Name, live.Count, period.Count, period.Count(r => r.Status == AgentWorkItemStatus.Failed),
                string.Join("、", live.Select(r => r.Title ?? "独立运行").Distinct().Take(3))));
        }
        return Page();
    }
}
