using ToDo.Entities;
using TaskStatus = ToDo.Entities.TaskStatus;

namespace ToDo.Domain;

/// <summary>Current work grouped from confirmed actions; the meeting itself remains a historical snapshot.</summary>
public sealed record MeetingAssignment(int ProjectId, int TaskId, string Title, string Owner, bool Mine,
    bool Unassigned, DateTime? Due, TaskStatus Status, bool Human)
{
    public bool Finished => Status == TaskStatus.Completed;
    public bool Missing => !Finished && (Unassigned || Due == null);
    public string State => Status switch
    {
        TaskStatus.Completed => "已完成",
        TaskStatus.PendingConfirmation => "待验收",
        TaskStatus.InProgress => "进行中",
        _ => "未开始"
    };

    public static List<MeetingAssignment> Build(IEnumerable<MeetingActionItem> items, int mainProject,
        HashSet<int> visibleProjects, int viewer)
    {
        var result = new List<MeetingAssignment>();
        var seen = new HashSet<int>();
        foreach (var a in items)
        {
            var t = a.MatchedTask;
            if (!a.IsConfirmed || t == null || t.Id != a.MatchedTaskId || t.IsDeleted || t.Status == TaskStatus.Cancelled
                || t.ProjectId != (a.ProjectId ?? mainProject) || !visibleProjects.Contains(t.ProjectId) || !seen.Add(t.Id))
                continue;
            var human = t.AssigneeType == TaskAssigneeType.Human;
            var ownerId = human ? t.AssigneeId ?? t.ClaimerId : null;
            var user = t.AssigneeId.HasValue ? t.Assignee : t.Claimer;
            var owner = !human ? $"数字员工 · {t.AgentName ?? "待调度"}"
                : ownerId == null ? "待分配"
                : user == null ? $"成员 #{ownerId}"
                : string.IsNullOrWhiteSpace(user.RealName) ? user.UserName : $"{user.RealName} ({user.UserName})";
            result.Add(new(t.ProjectId, t.Id, t.Title, owner ?? $"成员 #{ownerId}", ownerId == viewer,
                human && !ownerId.HasValue, t.EndTime, t.Status, human));
        }
        return result.OrderByDescending(r => r.Mine).ThenByDescending(r => r.Unassigned).ThenBy(r => r.Owner)
            .ThenBy(r => r.Finished).ThenBy(r => r.Due ?? DateTime.MaxValue).ThenBy(r => r.TaskId).ToList();
    }
}
