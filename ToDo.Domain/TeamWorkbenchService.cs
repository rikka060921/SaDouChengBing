using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Entities;
using TaskStatus = ToDo.Entities.TaskStatus;

namespace ToDo.Domain;

public sealed record TeamProjectAttention(int ProjectId, string ProjectName, int Overdue, int WaitingReview, int Blocked, int Unplanned);
public sealed record ProjectGettingStarted(int ProjectId, bool HasMembers, bool HasDocuments, bool HasTask, bool HasAuthorizedAgent);

/// <summary>Read-only views of existing work, not another task or notification lifecycle.</summary>
public sealed class TeamWorkbenchService(ApplicationDbContext context)
{
    public async Task<List<ToDoTask>> MyWorkAsync(int userId, CancellationToken ct = default)
        => await new TaskProgressService(context).MyActiveTasks(userId).AsNoTracking().Include(t => t.Project)
            .OrderBy(t => t.EndTime == null).ThenBy(t => t.EndTime).ThenBy(t => t.Priority).ThenBy(t => t.Id)
            .Take(6).ToListAsync(ct);

    public async Task<List<TeamProjectAttention>> ManagedAttentionAsync(int userId, DateTime now, CancellationToken ct = default)
    {
        var user = await context.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId && !u.IsDeleted && u.Status == UserStatus.Active, ct);
        if (user == null) return [];
        var projects = context.Project.AsNoTracking().Where(p => !p.IsDeleted && p.Status == ProjectStatus.Active
            && (user.Role == UserRole.systemAdmin || p.LeaderUserId == userId || context.ProjectUsers.Any(m => m.ProjectId == p.Id && m.UserId == userId && m.ProjectRole == (int)ProjectRole.Admin)));
        var counts = await projects.Select(p => new TeamProjectAttention(p.Id, p.Name,
            context.ToDoTasks.Count(t => t.ProjectId == p.Id && !t.IsDeleted && !t.IsCompleted && t.Status != TaskStatus.Completed && t.Status != TaskStatus.Cancelled && t.EndTime < now),
            context.ToDoTasks.Count(t => t.ProjectId == p.Id && !t.IsDeleted && t.Status == TaskStatus.PendingConfirmation),
            context.ToDoTasks.Count(t => t.ProjectId == p.Id && !t.IsDeleted && !t.IsCompleted && t.Status != TaskStatus.Completed && t.Status != TaskStatus.Cancelled
                && (t.AgentExecutionStatus == AgentTaskExecutionStatus.Failed || t.AgentExecutionStatus == AgentTaskExecutionStatus.Paused || t.ReworkCount >= 2)),
            context.ToDoTasks.Count(t => t.ProjectId == p.Id && !t.IsDeleted && !t.IsCompleted
                && (t.Status == TaskStatus.NotStarted || t.Status == TaskStatus.InProgress)
                && t.AssigneeType == TaskAssigneeType.Human && t.AgentDefinitionId == null
                && t.AgentExecutionStatus == AgentTaskExecutionStatus.None
                && (t.EndTime == null || (t.AssigneeId == null && t.ClaimerId == null)))))
            .ToListAsync(ct);
        return counts.Where(p => p.Overdue + p.WaitingReview + p.Blocked + p.Unplanned > 0)
            .OrderByDescending(p => p.Blocked).ThenByDescending(p => p.Overdue).ThenByDescending(p => p.WaitingReview)
            .ThenByDescending(p => p.Unplanned).ThenBy(p => p.ProjectId).Take(5).ToList();
    }

    public async Task<bool> HasDraftInputsAsync(ApplicationUser user, DateTime date, CancellationToken ct = default)
    {
        if (user.IsDeleted || user.Status != UserStatus.Active) return false;
        var projects = await new DailyReportService(context, null!).GetAccessibleProjects(user, activeOnly: true);
        var ids = projects.Select(p => int.Parse(p.Value)).ToArray();
        if (ids.Length == 0) return false;
        var day = date.Date;
        var until = day.AddDays(1);
        var shared = context.DailyReportSupplements.Where(s => s.UserId == user.Id && s.ReportDate == day);
        return await context.PersonalWorkNotes.AnyAsync(n => ids.Contains(n.ProjectId) && n.UserId == user.Id
                && n.CreatedAt >= day && n.CreatedAt < until
                && !shared.Any(s => s.ProjectId == n.ProjectId && s.CreatedAt >= n.CreatedAt), ct)
            || await context.ProjectGitCommits.AnyAsync(c => ids.Contains(c.ProjectId) && c.MappedUserId == user.Id
                && c.CommittedAt >= day && c.CommittedAt < until
                && !shared.Any(s => s.ProjectId == c.ProjectId && s.CreatedAt >= c.ReceivedAt), ct);
    }

    public async Task<ProjectGettingStarted?> GettingStartedAsync(int projectId, int userId, CancellationToken ct = default)
    {
        var user = await context.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId && !u.IsDeleted && u.Status == UserStatus.Active, ct);
        if (user == null) return null;
        var project = await context.Project.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted && p.Status == ProjectStatus.Active
            && (user.Role == UserRole.systemAdmin || p.LeaderUserId == userId || context.ProjectUsers.Any(m => m.ProjectId == p.Id && m.UserId == userId && m.ProjectRole == (int)ProjectRole.Admin)), ct);
        if (project == null) return null;
        return new(projectId,
            await context.ProjectUsers.AnyAsync(m => m.ProjectId == projectId && m.UserId != project.LeaderUserId && m.User != null && !m.User.IsDeleted && m.User.Status == UserStatus.Active, ct),
            await context.ProjectDocuments.AnyAsync(d => d.ProjectId == projectId && d.IsCurrent, ct),
            await context.ToDoTasks.AnyAsync(t => t.ProjectId == projectId && !t.IsDeleted, ct),
            await context.AgentDocumentPermissions.AnyAsync(p => p.ProjectId == projectId && p.CanRead && context.AgentDefinitions.Any(a => a.AgentKey == p.AgentKey && a.IsEnabled), ct));
    }
}
