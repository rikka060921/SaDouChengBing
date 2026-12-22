using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using ToDo.Context;
using ToDo.Entities;
using TaskStatus = ToDo.Entities.TaskStatus;

namespace ToDo.Razor.Pages.Effectiveness;

public abstract class EffectivenessPageModel : PageModel
{
    protected readonly ApplicationDbContext Context;
    private readonly UserManager<ApplicationUser> _userManager;

    protected EffectivenessPageModel(ApplicationDbContext context, UserManager<ApplicationUser> userManager)
    {
        Context = context;
        _userManager = userManager;
    }

    [BindProperty(SupportsGet = true)] public int? ProjectId { get; set; }
    [BindProperty(SupportsGet = true)] public int? MemberId { get; set; }
    [BindProperty(SupportsGet = true)] public int Range { get; set; } = 30;
    [BindProperty(SupportsGet = true)] public DateTime? StartDate { get; set; }
    [BindProperty(SupportsGet = true)] public DateTime? EndDate { get; set; }
    public bool IsCustomRange { get; private set; }
    protected bool IsAllHistory => !IsCustomRange && Range == 0;

    public SelectList ProjectOptions { get; set; } = default!;
    public SelectList MemberOptions { get; set; } = default!;
    public string RangeLabel { get; set; } = string.Empty;
    public string ScopeLabel { get; set; } = string.Empty;
    public List<EffectivenessTask> Tasks { get; private set; } = new();
    /// <summary>按截止时间落在所选范围取样，供逾期相关指标使用。</summary>
    public List<EffectivenessTask> DeadlineTasks { get; private set; } = new();
    /// <summary>任务总数，按创建时间取样。</summary>
    public int TotalTaskCount => Tasks.Count;
    public List<EffectivenessTask> CompletedInRange { get; private set; } = [];
    public List<EffectivenessTask> CurrentLoad { get; private set; } = [];
    public List<EffectivenessLog> Logs { get; private set; } = new();
    public Dictionary<int, DateTime> CompletionTimes { get; private set; } = new();
    public Dictionary<int, DateTime> LastStatusTimes { get; private set; } = new();
    protected List<int> AccessibleProjectIds { get; private set; } = new();
    protected DateTime RangeStart { get; private set; }
    protected DateTime RangeEnd { get; private set; }
    protected DateTime RangeEndExclusive { get; private set; }
    protected DateTime Now { get; private set; }
    protected int CurrentUserId { get; private set; }
    protected bool CurrentUserIsSystemAdmin { get; private set; }
    protected virtual bool ApplySelectedMemberToTasks => true;

    protected async Task<bool> LoadAsync(bool includeTasks = true)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user == null || user.IsDeleted || user.Status != UserStatus.Active) return false;
        CurrentUserId = user.Id;
        CurrentUserIsSystemAdmin = user.Role == UserRole.systemAdmin;
        Now = AppTime.Now;
        IsCustomRange = StartDate.HasValue && EndDate.HasValue && StartDate.Value.Date <= EndDate.Value.Date && EndDate.Value.Date < DateTime.MaxValue.Date;
        if (IsCustomRange)
        {
            RangeStart = StartDate!.Value.Date;
            RangeEnd = EndDate!.Value.Date;
            RangeEndExclusive = RangeEnd.AddDays(1);
        }
        else
        {
            if (Range is not (0 or 7 or 30 or 90)) Range = 30;
            RangeStart = Range == 0 ? DateTime.MinValue : Now.Date.AddDays(-(Range - 1));
            RangeEnd = Now;
            RangeEndExclusive = Now.Date.AddDays(1);
        }

        var projectQuery = Context.Project.AsNoTracking().Where(p => !p.IsDeleted);
        if (user.Role != UserRole.systemAdmin)
        {
            projectQuery = projectQuery.Where(p => p.LeaderUserId == user.Id
                || Context.ProjectUsers.Any(member => member.ProjectId == p.Id && member.UserId == user.Id
                    && (p.IsEncrypted != '2' || member.ProjectRole == (int)ProjectRole.Admin)));
        }
        var projects = await projectQuery.OrderBy(p => p.Name).ToListAsync();
        AccessibleProjectIds = projects.Select(p => p.Id).ToList();
        if (ProjectId.HasValue && !AccessibleProjectIds.Contains(ProjectId.Value)) ProjectId = null;
        ProjectOptions = new SelectList(projects, nameof(Project.Id), nameof(Project.Name), ProjectId);

        var memberProjectIds = ProjectId.HasValue ? new List<int> { ProjectId.Value } : AccessibleProjectIds;
        var members = await Context.Users.AsNoTracking()
            .Where(u => !u.IsDeleted && (Context.ProjectUsers.Any(pu => memberProjectIds.Contains(pu.ProjectId) && pu.UserId == u.Id)
                || Context.Project.Any(p => memberProjectIds.Contains(p.Id) && p.LeaderUserId == u.Id)))
            .OrderBy(u => u.RealName ?? u.UserName)
            .Select(u => new { u.Id, Name = u.RealName ?? u.UserName ?? u.Id.ToString() })
            .ToListAsync();
        if (MemberId.HasValue && members.All(m => m.Id != MemberId.Value)) MemberId = null;
        MemberOptions = new SelectList(members, "Id", "Name", MemberId);

        RangeLabel = IsCustomRange
            ? $"{RangeStart:yyyy-MM-dd} 至 {RangeEnd:yyyy-MM-dd}"
            : Range == 0 ? "全部历史" : $"{RangeStart:yyyy-MM-dd} 至 {Now:yyyy-MM-dd}";
        ScopeLabel = $"{(ProjectId.HasValue ? projects.First(p => p.Id == ProjectId.Value).Name : "全部可见项目")} · {(MemberId.HasValue ? members.First(m => m.Id == MemberId.Value).Name : "全部成员")}";

        if (!includeTasks) return true;

        var taskQuery = Context.ToDoTasks.AsNoTracking()
            .Where(t => AccessibleProjectIds.Contains(t.ProjectId) && !t.IsDeleted && t.Status != TaskStatus.Cancelled);
        if (ProjectId.HasValue) taskQuery = taskQuery.Where(t => t.ProjectId == ProjectId.Value);
        if (MemberId.HasValue && ApplySelectedMemberToTasks) taskQuery = taskQuery.Where(t => t.AssigneeType == TaskAssigneeType.Human && t.AssigneeId == MemberId.Value);

        // 同一批授权数据按不同业务时间分类，避免“本周完成”漏掉上周创建的任务。
        if (!IsAllHistory)
        {
            var utcStart = AppTime.ToUtc(RangeStart);
            var utcEnd = AppTime.ToUtc(RangeEndExclusive);
            taskQuery = taskQuery.Where(t => t.Status != TaskStatus.Completed || t.CreatedAt >= RangeStart
                || t.UpdatedAt >= RangeStart || t.EndTime >= RangeStart
                || Context.ChangeLogs.Any(l => l.TaskId == t.Id && l.OperationTarget == OperationTarget.任务
                    && l.OperatedAt >= utcStart && l.OperatedAt < utcEnd));
        }
        var candidates = await ProjectTasks(taskQuery).ToListAsync();
        Tasks = candidates.Where(t => InSelectedRange(t.CreatedAt)).ToList();
        DeadlineTasks = candidates.Where(t => InSelectedRange(t.EndTime)).ToList();
        CurrentLoad = candidates.Where(t => t.Status != TaskStatus.Completed && t.ActiveProject).ToList();

        var taskIds = candidates.Select(t => t.Id).ToList();
        if (taskIds.Count > 0)
        {
            Logs = await Context.ChangeLogs.AsNoTracking()
                .Where(l => l.TaskId.HasValue && taskIds.Contains(l.TaskId.Value) && l.OperationTarget == OperationTarget.任务)
                .OrderBy(l => l.OperatedAt).ThenBy(l => l.Id)
                .Select(l => new EffectivenessLog
                {
                    TaskId = l.TaskId!.Value,
                    OperatedAt = l.OperatedAt,
                    BeforeContent = l.BeforeContent,
                    AfterContent = l.AfterContent
                }).ToListAsync();
        }

        foreach (var group in Logs.GroupBy(l => l.TaskId))
        {
            var completion = group.LastOrDefault(l => ParseStatus(l.AfterContent) == TaskStatus.Completed
                && ParseStatus(l.BeforeContent) != TaskStatus.Completed);
            if (completion != null) CompletionTimes[group.Key] = AppTime.ToBeijingTime(completion.OperatedAt);
            var lastStatus = group.LastOrDefault(l => ParseStatus(l.AfterContent).HasValue);
            if (lastStatus != null) LastStatusTimes[group.Key] = AppTime.ToBeijingTime(lastStatus.OperatedAt);
        }
        foreach (var task in candidates.Where(t => t.Status == TaskStatus.Completed && !CompletionTimes.ContainsKey(t.Id)))
            CompletionTimes[task.Id] = task.UpdatedAt;
        CompletedInRange = candidates.Where(t => t.Status == TaskStatus.Completed && InSelectedRange(CompletionAt(t))).ToList();
        return true;
    }

    /// <summary>任务投影，Tasks 与 DeadlineTasks 共用。</summary>
    private static IQueryable<EffectivenessTask> ProjectTasks(IQueryable<ToDo.Entities.ToDoTask> query) =>
        query.Select(t => new EffectivenessTask
        {
            Id = t.Id,
            Title = t.Title,
            ProjectId = t.ProjectId,
            ProjectName = t.Project!.Name,
            ActiveProject = t.Project.Status == ProjectStatus.Active,
            AssigneeId = t.AssigneeId,
            AssigneeType = t.AssigneeType,
            AssigneeName = t.AssigneeType == TaskAssigneeType.DigitalEmployee
                ? (t.AgentDefinition != null ? t.AgentDefinition.Name : t.AgentName)
                : (t.Assignee != null ? (t.Assignee.RealName ?? t.Assignee.UserName) : null),
            Status = t.Status,
            CreatedAt = t.CreatedAt,
            UpdatedAt = t.UpdatedAt,
            EndTime = t.EndTime
        });

    public bool IsOverdue(EffectivenessTask task) =>
        task.Status != TaskStatus.Completed && task.EndTime.HasValue && task.EndTime.Value < Now;

    public string DisplayStatus(EffectivenessTask task)
    {
        if (task.Status == TaskStatus.PendingConfirmation) return "待审核";
        return task.Status switch
        {
            TaskStatus.Completed => "已完成",
            TaskStatus.InProgress => "进行中",
            _ => "未开始"
        };
    }

    public bool IsInDisplayStatus(EffectivenessTask task, string status) =>
        status == "已逾期" ? IsOverdue(task) : DisplayStatus(task) == status;

    public DateTime? CompletionAt(EffectivenessTask task) => CompletionTimes.TryGetValue(task.Id, out var time) ? time : null;

    protected bool InSelectedRange(DateTime? value) =>
        value.HasValue && (IsAllHistory || (value.Value >= RangeStart && value.Value < RangeEndExclusive));

    public List<DateTime> BuildWeekStarts()
    {
        var earliest = !IsAllHistory ? RangeStart : Tasks.Select(t => (DateTime?)t.CreatedAt).Min() ?? Now.Date.AddDays(-83);
        var lastDay = IsCustomRange ? RangeEnd : Now;
        var mondayOffset = ((int)earliest.DayOfWeek + 6) % 7;
        var start = earliest.Date.AddDays(-mondayOffset);
        var weeks = new List<DateTime>();
        // 长区间展示最近 52 周，避免全部历史只看到最早一年。
        var skip = Math.Max(0, (lastDay.Date - start).Days / 7 - 51);
        for (var day = start.AddDays(skip * 7); day <= lastDay; day = day.AddDays(7))
        {
            weeks.Add(day);
            if ((lastDay - day).TotalDays < 7) break;
        }
        return weeks;
    }

    public static string WeekLabel(DateTime week) => $"{week:MM-dd}周";

    public static TaskStatus? ParseStatus(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var match = Regex.Match(content, @"状态\s*[:：]\s*(NotStarted|InProgress|Completed|Cancelled|PendingConfirmation|未开始|进行中|已完成|已取消|待审核)", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        return match.Groups[1].Value.ToLowerInvariant() switch
        {
            "notstarted" or "未开始" => TaskStatus.NotStarted,
            "inprogress" or "进行中" => TaskStatus.InProgress,
            "completed" or "已完成" => TaskStatus.Completed,
            "cancelled" or "已取消" => TaskStatus.Cancelled,
            "pendingconfirmation" or "待审核" => TaskStatus.PendingConfirmation,
            _ => null
        };
    }

    public double AverageRetention(string status, IEnumerable<EffectivenessTask>? source = null)
    {
        var values = (source ?? Tasks).Where(t => IsInDisplayStatus(t, status) && status != "已完成").Select(t =>
        {
            var start = status == "已逾期" && t.EndTime.HasValue ? t.EndTime.Value : LastStatusTimes.GetValueOrDefault(t.Id, t.UpdatedAt);
            return Math.Max(0, (Now - start).TotalDays);
        }).ToList();
        return values.Count == 0 ? 0 : Math.Round(values.Average(), 1);
    }

    public string EarliestRetention(string status, IEnumerable<EffectivenessTask>? source = null)
    {
        var dates = (source ?? Tasks).Where(t => IsInDisplayStatus(t, status) && status != "已完成").Select(t =>
            status == "已逾期" && t.EndTime.HasValue ? t.EndTime.Value : LastStatusTimes.GetValueOrDefault(t.Id, t.UpdatedAt)).ToList();
        return dates.Count == 0 ? "—" : $"{dates.Min():MM-dd} 起";
    }

    public class EffectivenessTask
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public int ProjectId { get; set; }
        public bool ActiveProject { get; set; }
        public string ProjectName { get; set; } = string.Empty;
        public int? AssigneeId { get; set; }
        public TaskAssigneeType AssigneeType { get; set; }
        public string? AssigneeName { get; set; }
        public TaskStatus Status { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? EndTime { get; set; }
    }

    public class EffectivenessLog
    {
        public int TaskId { get; set; }
        public DateTime OperatedAt { get; set; }
        public string? BeforeContent { get; set; }
        public string? AfterContent { get; set; }
    }
}
