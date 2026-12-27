using System.Data;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Entities;
using TaskStatus = ToDo.Entities.TaskStatus;

namespace ToDo.Domain;

public sealed class IntakeValidationException(string message) : InvalidOperationException(message);

public sealed record IntakeMember(int Id, string Name, string Account)
{
    public string Label => Name == "" || Name == Account ? Account : $"{Name} ({Account})";
}

public sealed record IntakeTask(int Id, string Title, int Version, TaskStatus Status, bool Editable,
    int? OwnerId, DateTime? Due, TaskPriority Priority, int? GroupId, DateTime? Start)
{
    public bool CanAssign => Editable && Status != TaskStatus.PendingConfirmation;
}

public sealed record IntakeScope(int ProjectId, string ProjectName, List<IntakeMember> People,
    Dictionary<int, string> Groups, List<IntakeTask> Tasks)
{
    public string Owner(int? id) => id == null ? "待分配" : People.Find(p => p.Id == id)?.Label ?? $"原成员 #{id}";
    public string Group(int? id) => id == null ? "无分组" : Groups.GetValueOrDefault(id.Value, "原分组");
    public int? MatchOwner(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var key = name.Trim().TrimStart('@');
        var found = People.Where(p => key.Equals(p.Account, StringComparison.OrdinalIgnoreCase) || key == p.Name).ToList();
        return found.Count == 1 ? found[0].Id : null;
    }
}

public sealed record IntakeValues(int? OwnerId, DateTime? Due, TaskPriority Priority, int? GroupId)
{
    public static IntakeValues Of(IntakeTask t) => new(t.OwnerId, t.Due, t.Priority, t.GroupId);
    public string Display(IntakeScope scope) =>
        $"{scope.Owner(OwnerId)} · {Due?.ToString("yyyy-MM-dd HH:mm") ?? "无截止时间"} · " +
        $"{(Priority == TaskPriority.High ? "高" : Priority == TaskPriority.Low ? "低" : "中")}优先级 · {scope.Group(GroupId)}";
}

public sealed record IntakeChange(int? TaskId, int Version, string Title, string Description,
    IntakeValues Values, string Source, string[] References);
public sealed record IntakeResult(int Created, int Updated, int Linked);

/// <summary>Only project managers can reconcile live tasks. No change to status, approval or agent workflow.</summary>
public sealed class ProjectIntake(ApplicationDbContext db)
{
    public const int Limit = 60;
    public static string Key(string title) => string.Concat(title.Normalize(NormalizationForm.FormKC)
        .Where(c => !char.IsWhiteSpace(c))).Trim('。', '.', '!', '！', '，', ',', ';').ToUpperInvariant();

    public async Task<IntakeScope> LoadAsync(int projectId, int actorId, CancellationToken ct)
    {
        var actor = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == actorId
            && !u.IsDeleted && u.Status == UserStatus.Active, ct) ?? throw new UnauthorizedAccessException();
        var project = await db.Project.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId && !p.IsDeleted
            && p.Status == ProjectStatus.Active && (actor.Role == UserRole.systemAdmin || p.LeaderUserId == actorId
                || db.ProjectUsers.Any(m => m.ProjectId == p.Id && m.UserId == actorId && m.ProjectRole == (int)ProjectRole.Admin)), ct)
            ?? throw new UnauthorizedAccessException();
        var people = await db.Users.AsNoTracking().Where(u => !u.IsDeleted && u.Status == UserStatus.Active
            && (u.Id == project.LeaderUserId || db.ProjectUsers.Any(m => m.ProjectId == projectId && m.UserId == u.Id)))
            .OrderBy(u => u.RealName).Select(u => new IntakeMember(u.Id, u.RealName ?? "", u.UserName ?? "")).ToListAsync(ct);
        var groups = await db.TaskGroups.AsNoTracking().Where(g => g.ProjectId == projectId && !g.IsDeleted)
            .OrderBy(g => g.Name).ToDictionaryAsync(g => g.Id, g => g.Name, ct);
        var tasks = await db.ToDoTasks.AsNoTracking().Where(t => t.ProjectId == projectId && !t.IsDeleted)
            .OrderByDescending(t => t.Id).Select(t => new IntakeTask(t.Id, t.Title, t.ConcurrencyVersion, t.Status,
                !t.IsCompleted && (t.Status == TaskStatus.NotStarted || t.Status == TaskStatus.InProgress
                    || t.Status == TaskStatus.PendingConfirmation) && t.AssigneeType == TaskAssigneeType.Human
                    && t.AgentDefinitionId == null && t.AgentExecutionStatus == AgentTaskExecutionStatus.None,
                t.AssigneeId ?? t.ClaimerId, t.EndTime, t.Priority, t.GroupId, t.StartTime)).ToListAsync(ct);
        return new(projectId, project.Name, people, groups, tasks);
    }

    public static void Validate(IntakeScope scope, IReadOnlyList<IntakeChange> changes)
    {
        if (changes.Count is < 1 or > Limit) throw new IntakeValidationException($"请勾选 1–{Limit} 条有变化的记录。");
        var titles = scope.Tasks.Select(t => Key(t.Title)).ToHashSet();
        var targets = new HashSet<int>();
        foreach (var change in changes)
        {
            var current = scope.Tasks.Find(t => t.Id == change.TaskId);
            if (change.TaskId.HasValue)
            {
                if (current == null || !current.Editable || current.Version != change.Version || current.Title != change.Title)
                    throw new IntakeValidationException($"任务 #{change.TaskId} 已变化或不可编辑，请重新整理。");
                if (!targets.Add(current.Id)) throw new IntakeValidationException($"任务 #{current.Id} 选了多次，请合并后再确认。");
            }
            else if (change.Title.Length is < 1 or > 255 || Key(change.Title).Length == 0 || !titles.Add(Key(change.Title)))
                throw new IntakeValidationException($"「{change.Title}」标题无效或已有同名任务，请检查。");
            var v = change.Values;
            if (v.OwnerId != current?.OwnerId && (current?.CanAssign == false || !scope.People.Any(p => p.Id == v.OwnerId)))
                throw new IntakeValidationException($"「{change.Title}」不能改派或所选成员已不可用。");
            if (v.GroupId != current?.GroupId && v.GroupId.HasValue && !scope.Groups.ContainsKey(v.GroupId.Value))
                throw new IntakeValidationException("请选择本项目的有效分组。");
            if (!Enum.IsDefined(v.Priority)) throw new IntakeValidationException("优先级无效。");
            if (v.Due != current?.Due && (!v.Due.HasValue || v.Due.Value.Date < AppTime.Today || v.Due < current?.Start))
                throw new IntakeValidationException($"「{change.Title}」的截止时间不能早于今天或任务开始时间。");
            if (change.Description.Length > 2000 || change.References.Any(r => r.Length > 500))
                throw new IntakeValidationException("说明或来源过长，请缩短后再试。");
        }
    }

    public async Task<IntakeResult> ApplyAsync(int projectId, int actorId, Guid batch,
        IReadOnlyList<IntakeChange> changes, CancellationToken ct)
    {
        // Serialize the last title check with inserts; use the existing submission key as a replay fence.
        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
        var scope = await LoadAsync(projectId, actorId, ct);
        var key = $"intake:{projectId}:{actorId}:{batch:N}";
        if (batch == Guid.Empty || await db.TaskSplitSubmissions.AnyAsync(b => b.Id == key, ct))
            throw new IntakeValidationException("这批内容已经处理，请返回任务列表核对。");
        Validate(scope, changes);
        var actor = await db.Users.AsNoTracking().SingleAsync(u => u.Id == actorId, ct);
        var ids = changes.Where(c => c.TaskId.HasValue).Select(c => c.TaskId!.Value).ToList();
        var tasks = await db.ToDoTasks.Where(t => ids.Contains(t.Id) && t.ProjectId == projectId && !t.IsDeleted)
            .ToDictionaryAsync(t => t.Id, ct);
        var comments = await db.TaskComments.AsNoTracking().Where(c => ids.Contains(c.TaskId)
            && c.Content.StartsWith("关联来源：")).Select(c => new { c.TaskId, c.Content }).ToListAsync(ct);
        int created = 0, updated = 0, linked = 0;
        foreach (var change in changes)
        {
            var before = scope.Tasks.Find(t => t.Id == change.TaskId);
            var v = change.Values;
            ToDoTask task;
            if (before == null)
            {
                task = new ToDoTask { ProjectId = projectId, Title = change.Title, CreatorId = actorId,
                    Description = change.Description, AssigneeType = TaskAssigneeType.Human };
                db.ToDoTasks.Add(task);
                created++;
            }
            else
            {
                task = tasks[before.Id];
                if (task.ConcurrencyVersion != before.Version) throw new DbUpdateConcurrencyException();
                updated++;
            }
            var attached = new List<string>();
            foreach (var reference in change.References.Distinct())
            {
                var content = "关联来源：" + reference;
                if (comments.Any(c => c.TaskId == task.Id && c.Content == content)) continue;
                task.Comments.Add(new TaskComment { AuthorId = actorId, Content = content });
                attached.Add(reference);
                linked++;
            }
            if (before != null && v == IntakeValues.Of(before) && attached.Count == 0)
                throw new IntakeValidationException($"「{task.Title}」已是最新内容，请重新预览。");
            if (v.OwnerId != before?.OwnerId)
            {
                task.AssigneeId = v.OwnerId;
                task.ClaimerId = null;
            }
            task.Priority = v.Priority;
            task.EndTime = v.Due;
            task.GroupId = v.GroupId;
            task.UpdatedAt = AppTime.Now;
            db.ChangeLogs.Add(new ChangeLog
            {
                OperationTarget = OperationTarget.任务, OperationType = before == null ? OperationType.创建 : OperationType.更新,
                OperatedAt = AppTime.UtcNow, OperatedByUserId = actorId, OperatedByUserName = actor.UserName,
                OperatedByRealName = actor.RealName, ProjectId = projectId, ProjectName = scope.ProjectName,
                Task = task, TaskTitle = task.Title, TargetId = before?.Id,
                BeforeContent = before == null ? null : IntakeValues.Of(before).Display(scope),
                AfterContent = $"[快速接入] {change.Source} · {v.Display(scope)}\n{string.Join("\n", attached)}"
            });
        }
        db.TaskSplitSubmissions.Add(new TaskSplitSubmission { Id = key, CreatedTaskCount = created });
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        return new(created, updated, linked);
    }
}
