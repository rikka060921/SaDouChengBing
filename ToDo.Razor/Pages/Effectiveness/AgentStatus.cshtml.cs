using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using ToDo.Context;
using ToDo.Entities;

namespace ToDo.Razor.Pages.Effectiveness;

public class AgentStatusModel : AgentEffectivenessPageModel
{
    public AgentStatusModel(ApplicationDbContext context, UserManager<ApplicationUser> userManager)
        : base(context, userManager) { }

    public int TotalExecutions { get; private set; }
    public int FailedCount { get; private set; }
    public int TimeoutCount { get; private set; }
    public int Recovered { get; private set; }
    public List<string> AgentNames { get; } = [];
    public List<object> StatusSeries { get; } = [];
    public List<object> ErrorReasonData { get; } = [];
    public List<Execution> RecentRuns { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAgentScopeAsync()) return Challenge();
        var jobs = await RunsAsync();
        TotalExecutions = jobs.Count;
        Recovered = jobs.Count(j => j.Status == AgentWorkItemStatus.Completed && j.Retries > 0);
        var groups = jobs.GroupBy(j => j.AgentId).OrderByDescending(g => g.Count()).Take(6).ToList();
        AgentNames.AddRange(groups.Select(g => g.First().Name));
        foreach (var label in jobs.Select(StatusLabel).Distinct())
            StatusSeries.Add(new { name = label, type = "bar", stack = "total",
                data = groups.Select(g => g.Count(j => StatusLabel(j) == label)).ToArray() });
        var failed = jobs.Where(j => j.Status == AgentWorkItemStatus.Failed).ToList();
        FailedCount = failed.Count;
        TimeoutCount = failed.Count(j => Category(j.Error) == "超时");
        foreach (var group in failed.GroupBy(j => Category(j.Error)))
            ErrorReasonData.Add(new { name = group.Key, value = group.Count() });
        RecentRuns = jobs.OrderByDescending(j => j.Created).Take(50).ToList();
        return Page();
    }

    public static string StatusLabel(Execution j) => j.Status switch
    {
        AgentWorkItemStatus.Completed => j.Retries > 0 ? "重试后成功" : "成功",
        AgentWorkItemStatus.Retrying => "等待重试",
        AgentWorkItemStatus.Failed => "失败",
        AgentWorkItemStatus.Cancelled => "已取消",
        AgentWorkItemStatus.Pending => "排队",
        AgentWorkItemStatus.Running => "运行中",
        AgentWorkItemStatus.WaitingPlanConfirmation => "待确认计划",
        AgentWorkItemStatus.WaitingApproval => "待审批",
        _ => "已暂停"
    };

    // Raw provider errors can contain URLs, credentials or user text. Only expose fixed categories.
    public static string Category(string? error)
    {
        var text = error ?? "";
        bool Has(params string[] terms) => terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
        if (Has("timeout", "timed out", "超时")) return "超时";
        if (Has("401", "403", "unauthorized", "权限", "授权")) return "授权或权限";
        if (Has("429", "rate limit", "限流", "额度")) return "限流或额度";
        if (Has("json", "格式", "解析")) return "响应格式";
        if (Has("validate", "校验", "验收")) return "结果校验";
        if (Has("connection", "network", "网络", "连接")) return "网络连接";
        return "其他";
    }
}
