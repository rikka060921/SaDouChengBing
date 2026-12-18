using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Entities;

namespace ToDo.Razor.Pages.Effectiveness;

public abstract class AgentEffectivenessPageModel(ApplicationDbContext context, UserManager<ApplicationUser> users)
    : EffectivenessPageModel(context, users)
{
    protected List<int> ProjectIds => ProjectId.HasValue ? [ProjectId.Value] : AccessibleProjectIds;

    protected async Task<bool> LoadAgentScopeAsync()
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!await LoadAsync(includeTasks: false)) return false;
        ScopeLabel = $"{(ProjectId.HasValue ? ProjectOptions.First(p => p.Selected).Text : "全部可见项目")} · " +
            (MemberId.HasValue ? $"发起人：{MemberOptions.First(m => m.Selected).Text}" : "全部发起人");
        return true;
    }

    // Only project-bound executions. Never materialize prompts, responses or tool payloads.
    protected async Task<List<Execution>> RunsAsync(bool includeLive = false)
    {
        var ids = ProjectIds;
        var ct = HttpContext.RequestAborted;
        var work = Context.AgentWorkItems.AsNoTracking().Where(w => ids.Contains(w.ProjectId));
        var jobs = Context.AgentRunJobs.AsNoTracking().Where(j => j.ProjectId.HasValue && ids.Contains(j.ProjectId.Value)
            && j.AiSession!.ProjectId == j.ProjectId && !j.AiSession.SessionKey.StartsWith(AgentSessionExecutionPolicy.AssistanceKeyPrefix));
        if (MemberId.HasValue)
        {
            work = work.Where(w => w.RequestedByUserId == MemberId);
            jobs = jobs.Where(j => j.RequestedByUserId == MemberId);
        }
        if (!IsAllHistory)
        {
            var yesterday = Now.Date.AddDays(-1);
            work = work.Where(w => (w.CreatedAt >= RangeStart && w.CreatedAt < RangeEndExclusive)
                || (includeLive && (w.StartedAt >= yesterday || w.Status == AgentWorkItemStatus.Running || w.Status == AgentWorkItemStatus.Pending || w.Status == AgentWorkItemStatus.Retrying)));
            jobs = jobs.Where(j => (j.CreatedAt >= RangeStart && j.CreatedAt < RangeEndExclusive)
                || (includeLive && (j.StartedAt >= yesterday || j.Status == AgentRunJobStatus.Running || j.Status == AgentRunJobStatus.Pending || j.Status == AgentRunJobStatus.Retrying)));
        }
        var rows = await work.Select(w => new Execution(w.AgentDefinitionId, w.AgentDefinition!.Name, w.Status,
            w.CreatedAt, w.StartedAt, w.CompletedAt, w.NextRunAt, w.AttemptCount, w.TaskId,
            w.Task != null && !w.Task.IsDeleted && w.Task.ProjectId == w.ProjectId ? w.Task.Title : null,
            w.Status == AgentWorkItemStatus.Failed ? w.ErrorMessage : null,
            Context.AgentDeliveryReceipts.Where(r => r.AgentWorkItemId == w.Id && r.ProjectId == w.ProjectId)
                .OrderByDescending(r => r.Id).Select(r => (AgentDeliveryAcceptanceStatus?)r.AcceptanceStatus).FirstOrDefault())).ToListAsync(ct);
        var manual = await jobs.Select(j => new { j.AgentDefinitionId, j.AgentDefinition!.Name, j.Status,
            j.CreatedAt, j.StartedAt, j.CompletedAt, j.NextRunAt, j.AttemptCount, j.TaskId,
            Title = j.Task != null && !j.Task.IsDeleted && j.Task.ProjectId == j.ProjectId ? j.Task.Title : null,
            Error = j.Status == AgentRunJobStatus.Failed ? j.ErrorMessage : null,
            Review = j.DeliveryReceipt != null && j.DeliveryReceipt.ProjectId == j.ProjectId
                ? (AgentDeliveryAcceptanceStatus?)j.DeliveryReceipt.AcceptanceStatus : null,
            j.AiSession!.MetadataJson }).ToListAsync(ct);
        rows.AddRange(manual.Where(j => !AgentSessionExecutionPolicy.IsTaskAssistanceMetadata(j.MetadataJson))
            .Select(j => new Execution(j.AgentDefinitionId, j.Name, Enum.Parse<AgentWorkItemStatus>(j.Status.ToString()),
                j.CreatedAt, j.StartedAt, j.CompletedAt, j.NextRunAt, j.AttemptCount, j.TaskId, j.Title, j.Error, j.Review)));
        return rows;
    }

    protected async Task<List<Usage>> SessionsAsync()
    {
        var ids = ProjectIds;
        // Session totals already include multiple turns and may be referenced by several queue rows.
        var query = Context.AiSessions.AsNoTracking().Where(s => s.ProjectId.HasValue && ids.Contains(s.ProjectId.Value)
            && !s.SessionKey.StartsWith(AgentSessionExecutionPolicy.AssistanceKeyPrefix)
            && !Context.AgentTestRuns.Any(t => t.AiSessionId == s.Id));
        if (MemberId.HasValue) query = query.Where(s => s.UserId == MemberId);
        if (!IsAllHistory) query = query.Where(s => s.StartedAt >= RangeStart && s.StartedAt < RangeEndExclusive);
        var data = await (from s in query
                          join agent in Context.AgentDefinitions on s.AgentKey equals agent.AgentKey
                          select new { agent.Id, agent.Name, s.ModelName, s.StartedAt, s.InputTokens, s.OutputTokens,
                              s.EstimatedCost, s.DurationMilliseconds, s.MetadataJson }).ToListAsync(HttpContext.RequestAborted);
        return data.Where(s => !AgentSessionExecutionPolicy.IsTaskAssistanceMetadata(s.MetadataJson))
            .Select(s => new Usage(s.Id, s.Name, s.ModelName, s.StartedAt, s.InputTokens, s.OutputTokens,
                s.EstimatedCost, s.DurationMilliseconds, AgentUsageDetails.Read(s.MetadataJson))).ToList();
    }

    // Bound chart density even for all history, without clipping either end of the selection.
    protected IEnumerable<(DateTime Start, DateTime End, string Label)> Buckets(IEnumerable<DateTime> dates, int minimumDays = 1)
    {
        var earliest = dates.Min(d => (DateTime?)d);
        if (earliest == null) yield break;
        var first = IsAllHistory ? earliest.Value.Date : RangeStart;
        var days = (RangeEndExclusive - first).Days;
        var step = Math.Max(minimumDays, (int)Math.Ceiling(days / 90d));
        for (var day = first; day < RangeEndExclusive;)
        {
            var end = day.AddDays(Math.Min(step, (RangeEndExclusive - day).Days));
            yield return (day, end, day.ToString(days > 365 ? "yyyy-MM-dd" : "MM-dd"));
            day = end;
        }
    }

    public sealed record Execution(int AgentId, string Name, AgentWorkItemStatus Status, DateTime Created,
        DateTime? Started, DateTime? Completed, DateTime Next, int Attempts, int? TaskId, string? Title,
        string? Error, AgentDeliveryAcceptanceStatus? Review)
    {
        public int Retries => Math.Max(0, Attempts - 1);
        public double? Seconds => Completed.HasValue && Started.HasValue && Completed >= Started
            ? (Completed.Value - Started.Value).TotalSeconds : null;
    }

    public sealed record Usage(int AgentId, string Name, string ModelName, DateTime Started, int? Input, int? Output,
        decimal? Cost, long DurationMs, AgentUsageDetails Details);
}
