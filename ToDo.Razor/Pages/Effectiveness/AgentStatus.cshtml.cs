using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ToDo.Domain;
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

    public HashSet<int> Retryable { get; private set; } = [];
    public HashSet<(int Request, int Project)> ViewableApprovals { get; } = [];
    public HashSet<int> Editable { get; private set; } = [];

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
        if (Filter is not ("failed" or "timeout" or "waiting")) Filter = null;
        var detail = Filter switch
        {
            "failed" => failed,
            "timeout" => failed.Where(j => Category(j.Error) == "超时"),
            "waiting" => jobs.Where(j => j.Status is AgentWorkItemStatus.WaitingApproval or AgentWorkItemStatus.WaitingPlanConfirmation),
            _ => jobs
        };
        RecentRuns = Paginate(detail.OrderByDescending(j => j.Created).ThenByDescending(j => j.WorkId));
        var approvals = RecentRuns.Where(r => r.Status == AgentWorkItemStatus.WaitingApproval && r.ApprovalId.HasValue)
            .Select(r => r.ApprovalId!.Value).ToList();
        if (approvals.Count > 0)
        {
            var visible = await Context.ApprovalRequests.AsNoTracking().Where(a => approvals.Contains(a.Id)
                && a.Status == ApprovalRequestStatus.Pending && a.ReviewMode == AgentToolReviewMode.HumanApproval
                && a.Project!.Status == ProjectStatus.Active
                && (CurrentUserIsSystemAdmin || a.RequestedById == CurrentUserId || a.Project.LeaderUserId == CurrentUserId
                    || Context.ProjectUsers.Any(p => p.ProjectId == a.ProjectId && p.UserId == CurrentUserId && p.ProjectRole == (int)ProjectRole.Admin)))
                .Select(a => new { a.Id, a.ProjectId }).ToListAsync(HttpContext.RequestAborted);
            foreach (var a in visible) ViewableApprovals.Add((a.Id, a.ProjectId));
        }
        var ids = RecentRuns.Where(r => r.Status == AgentWorkItemStatus.Failed && r.WorkId.HasValue && r.Title != null)
            .Select(r => r.WorkId!.Value).ToList();
        if (ids.Count > 0)
        {
            var ct = HttpContext.RequestAborted;
            if (CurrentUserIsSystemAdmin)
                Retryable = (await AgentWorkQueueService.RetryCandidates(Context).Where(w => ids.Contains(w.Id))
                    .Select(w => w.Id).ToListAsync(ct)).ToHashSet();
            Editable = (await Context.AgentWorkItems.AsNoTracking().Where(w => ids.Contains(w.Id)
                && w.Project!.Status == ProjectStatus.Active && w.Task!.AgentDefinitionId == w.AgentDefinitionId
                && w.Task.AgentExecutionStatus == AgentTaskExecutionStatus.Failed
                && (w.Task.Status == Entities.TaskStatus.NotStarted || w.Task.Status == Entities.TaskStatus.InProgress)
                && !Context.AgentWorkItems.Any(other => other.TaskId == w.TaskId && other.Id > w.Id)
                && (CurrentUserIsSystemAdmin || w.Project.LeaderUserId == CurrentUserId || w.Task.CreatorId == CurrentUserId
                    || Context.ProjectUsers.Any(p => p.ProjectId == w.ProjectId && p.UserId == CurrentUserId && p.ProjectRole == (int)ProjectRole.Admin)))
                .Select(w => w.Id).ToListAsync(ct)).ToHashSet();
        }
        return Page();
    }

    public async Task<IActionResult> OnPostRetryAsync(int workItemId, [FromServices] AgentWorkQueueService queue)
    {
        var project = ProjectId;
        var member = MemberId;
        if (!await LoadAgentScopeAsync()) return Challenge();
        if (!CurrentUserIsSystemAdmin || project != ProjectId || member != MemberId) return Forbid();
        if (!ModelState.IsValid || workItemId <= 0) return BadRequest();
        var ct = HttpContext.RequestAborted;
        var ids = ProjectIds;
        var candidate = AgentWorkQueueService.RetryCandidates(Context)
            .Where(w => w.Id == workItemId && ids.Contains(w.ProjectId));
        if (MemberId.HasValue) candidate = candidate.Where(w => w.RequestedByUserId == MemberId);
        if (!IsAllHistory) candidate = candidate.Where(w => w.CreatedAt >= RangeStart && w.CreatedAt < RangeEndExclusive);
        if (!await candidate.AnyAsync(ct)) return NotFound();
        try
        {
            await queue.RetryAsync(workItemId, CurrentUserId, ct);
            TempData["RetryResult"] = "已重新入队，原失败记录保留。可在全部记录中查看新进度。";
        }
        catch (InvalidOperationException)
        {
            TempData["RetryResult"] = "任务状态已变化或不再允许重试，请核对最新记录。";
        }
        return RedirectToPage(new { ProjectId, MemberId, Range, StartDate, EndDate, Filter, DetailPage });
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
