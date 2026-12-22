using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Entities;
using Acceptance = ToDo.Entities.AgentDeliveryAcceptanceStatus;

namespace ToDo.Domain;

// 以任务首次正式委托划分批次，跟踪至当前。人工试跑、任务内私有协助不参与。
public sealed class AgentAutomationMetrics
{
    public int Tasks { get; private set; }
    public int Automatic { get; private set; }
    public int HumanHandled { get; private set; }
    public int Reviewed { get; private set; }
    public int FirstPass { get; private set; }
    public int Interventions { get; private set; }
    public int Successful { get; private set; }
    public int Priced { get; private set; }
    private decimal _cost;

    public double? AutomaticRate => Rate(Automatic, Tasks);
    public double? HumanRate => Rate(HumanHandled, Tasks);
    public double? FirstPassRate => Rate(FirstPass, Reviewed);
    public double? AverageInterventions => Tasks == 0 ? null : Math.Round((double)Interventions / Tasks, 2);
    public decimal? CostPerSuccess => Priced == 0 ? null : Math.Round(_cost / Priced, 6);
    private static double? Rate(int count, int total) => total == 0 ? null : Math.Round(count * 100d / total, 1);

    public static async Task<AgentAutomationMetrics> LoadAsync(ApplicationDbContext db, List<int> projectIds,
        int? memberId, DateTime? from, DateTime? until, CancellationToken ct)
    {
        var result = new AgentAutomationMetrics();
        var works = db.AgentWorkItems.AsNoTracking().Where(w => projectIds.Contains(w.ProjectId)
            && w.Task != null && !w.Task.IsDeleted && w.Task.ProjectId == w.ProjectId);
        var first = works.Where(w => !db.AgentWorkItems.Any(prior => prior.TaskId == w.TaskId
            && prior.ProjectId == w.ProjectId && prior.Id < w.Id));
        if (memberId.HasValue) first = first.Where(w => w.RequestedByUserId == memberId);
        if (from.HasValue) first = first.Where(w => w.CreatedAt >= from);
        if (until.HasValue) first = first.Where(w => w.CreatedAt < until);
        var taskIds = first.Select(w => w.TaskId);
        var rows = await works.Where(w => taskIds.Contains(w.TaskId)).OrderBy(w => w.Id).Select(w => new
        {
            w.TaskId, w.ProjectId, w.AiSessionId, w.PlanningSessionId, w.Status,
            w.PlanRevision, w.PlanApprovedByUserId, w.TriggerType, Feedback = w.PlanFeedback != "",
            TaskCompleted = w.Task!.Status == Entities.TaskStatus.Completed,
            Receipt = w.DeliveryReceipt != null && w.DeliveryReceipt.ProjectId == w.ProjectId
                && w.DeliveryReceipt.TaskId == w.TaskId ? (Acceptance?)w.DeliveryReceipt.AcceptanceStatus : null
        }).ToListAsync(ct);
        if (rows.Count == 0) return result;

        var sessionIds = rows.SelectMany(w => new[] { w.AiSessionId, w.PlanningSessionId }).OfType<int>().Distinct().ToList();
        var data = await db.AiSessions.AsNoTracking().Where(s => sessionIds.Contains(s.Id)
            && s.ProjectId.HasValue && projectIds.Contains(s.ProjectId.Value)
            && !s.SessionKey.StartsWith(AgentSessionExecutionPolicy.AssistanceKeyPrefix)
            && !db.AgentTestRuns.Any(t => t.AiSessionId == s.Id))
            .Select(s => new { s.Id, s.TaskId, s.ProjectId, s.EstimatedCost, s.MetadataJson }).ToListAsync(ct);
        var sessions = data.Where(s => !AgentSessionExecutionPolicy.IsTaskAssistanceMetadata(s.MetadataJson))
            .ToDictionary(s => s.Id);
        var approvals = (await db.AgentToolCalls.AsNoTracking()
            .Where(c => sessionIds.Contains(c.AiSessionId) && c.ApprovalRequest != null
                && c.ApprovalRequest.ReviewedById.HasValue && c.ApprovalRequest.ProjectId == c.Session!.ProjectId)
            .Select(c => new { c.AiSessionId, Id = c.ApprovalRequestId!.Value }).ToListAsync(ct))
            .ToLookup(c => c.AiSessionId, c => c.Id);

        foreach (var task in rows.GroupBy(w => w.TaskId))
        {
            result.Tasks++;
            var last = task.Last();
            var ids = task.SelectMany(w => new[] { w.AiSessionId, w.PlanningSessionId }).OfType<int>().Distinct().ToList();
            var valid = ids.Where(id => sessions.TryGetValue(id, out var s)
                && s.ProjectId == last.ProjectId && s.TaskId == task.Key).ToList();
            var human = task.Count(w => w.TriggerType == AgentWorkTriggerType.ManualRetry)
                + task.Count(w => w.PlanApprovedByUserId.HasValue) + task.Count(w => w.Feedback)
                + task.Count(w => w.Receipt is Acceptance.Accepted or Acceptance.Rejected)
                + valid.SelectMany(id => approvals[id]).Distinct().Count();
            result.Interventions += human;
            if (human > 0) result.HumanHandled++;
            var firstDecision = task.FirstOrDefault(w => w.Receipt is Acceptance.Accepted or Acceptance.AutomaticallyAccepted or Acceptance.Rejected);
            if (firstDecision != null)
            {
                result.Reviewed++;
                if (firstDecision.Receipt != Acceptance.Rejected) result.FirstPass++;
            }

            if (!last.TaskCompleted || last.Status != AgentWorkItemStatus.Completed
                || last.Receipt is not (Acceptance.Accepted or Acceptance.AutomaticallyAccepted)) continue;
            result.Successful++;
            if (last.Receipt == Acceptance.AutomaticallyAccepted && human == 0) result.Automatic++;
            // 旧版本只保留最后一次规划会话，缺项时不把漏掉的费用当作零。
            if (valid.Count == 0 || ids.Count != valid.Count || task.Any(w => w.PlanRevision > 1
                    || (w.PlanRevision > 0 && w.PlanningSessionId == null) || w.AiSessionId == null)
                || valid.Any(id => sessions[id].EstimatedCost == null
                    || AgentUsageDetails.Stages(sessions[id].MetadataJson).Any(s => s.Calls != s.Priced))) continue;
            result.Priced++;
            result._cost += valid.Sum(id => sessions[id].EstimatedCost!.Value);
        }
        return result;
    }
}
