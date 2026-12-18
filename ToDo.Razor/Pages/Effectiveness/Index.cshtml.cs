using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using ToDo.Context;
using ToDo.Entities;
using TaskStatus = ToDo.Entities.TaskStatus;

namespace ToDo.Razor.Pages.Effectiveness;

public class IndexModel : EffectivenessPageModel
{
    public IndexModel(ApplicationDbContext context, UserManager<ApplicationUser> userManager) : base(context, userManager) { }

    public int TotalTasks { get; set; }
    public double CompletionRate { get; set; }
    public double? OnTimeRate { get; set; }
    public double? AverageDays { get; set; }
    public int OverdueTasks { get; set; }
    public List<object> StatusData { get; set; } = new();
    public List<string> WeekLabels { get; set; } = new();
    public List<int> ActualCompletions { get; set; } = new();
    public List<int> PlannedCompletions { get; set; } = new();
    public List<double?> OverdueRates { get; set; } = new();
    public List<string> ProjectLabels { get; set; } = new();
    public List<double> ProjectOverdueRates { get; set; } = new();
    public List<string> ProjectOverdueTexts { get; set; } = new();
    public List<string> MemberNames { get; set; } = new();
    public List<int> MemberLoads { get; set; } = new();

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAsync()) return Challenge();
        TotalTasks = Tasks.Count;
        var completed = Tasks.Where(t => t.Status == TaskStatus.Completed).ToList();
        CompletionRate = TotalTasks == 0 ? 0 : Math.Round(completed.Count * 100.0 / TotalTasks, 1);
        OverdueTasks = DeadlineTasks.Count(IsOverdue);

        var completedWithDeadline = completed.Where(t => t.EndTime.HasValue).ToList();
        if (completedWithDeadline.Count > 0)
            OnTimeRate = Math.Round(completedWithDeadline.Count(t => CompletionAt(t) <= t.EndTime) * 100.0 / completedWithDeadline.Count, 1);
        var durations = completed.Select(t => (CompletionAt(t) - t.CreatedAt)?.TotalDays).Where(d => d.HasValue).Select(d => Math.Max(0, d.GetValueOrDefault())).ToList();
        if (durations.Count > 0) AverageDays = Math.Round(durations.Average(), 1);

        var colors = new Dictionary<string, string>
        {
            ["已完成"] = "#22a06b", ["进行中"] = "#2f6bff", ["待审核"] = "#f0a020", ["未开始"] = "#b9c4d0", ["已逾期"] = "#e8534d"
        };
        foreach (var status in new[] { "已完成", "进行中", "待审核", "未开始", "已逾期" })
        {
            var source = status == "已逾期" ? DeadlineTasks : Tasks;
            var count = source.Count(t => IsInDisplayStatus(t, status));
            StatusData.Add(new { name = status, value = count, pct = TotalTasks == 0 ? 0 : Math.Round(count * 100.0 / TotalTasks, 1), color = colors[status] });
        }

        var weeks = BuildWeekStarts();
        foreach (var week in weeks)
        {
            var next = week.AddDays(7);
            if (IsCustomRange && next > RangeEndExclusive) next = RangeEndExclusive;
            WeekLabels.Add(WeekLabel(week));
            ActualCompletions.Add(Tasks.Count(t => CompletionAt(t) >= week && CompletionAt(t) < next));
            PlannedCompletions.Add(Tasks.Count(t => t.EndTime >= week && t.EndTime < next));
        }

        // 逾期率按项目统计，取样口径为截止时间落在所选范围内的任务
        var projectOverdue = DeadlineTasks
            .GroupBy(t => string.IsNullOrWhiteSpace(t.ProjectName) ? "未命名项目" : t.ProjectName)
            .Select(g => new { Name = g.Key, Due = g.Count(), Overdue = g.Count(IsOverdue) })
            .Where(x => x.Due > 0)
            .OrderByDescending(x => x.Overdue * 100.0 / x.Due).ThenBy(x => x.Name)
            .Take(12).ToList();
        ProjectLabels = projectOverdue.Select(x => x.Name).ToList();
        ProjectOverdueRates = projectOverdue.Select(x => Math.Round(x.Overdue * 100.0 / x.Due, 1)).ToList();
        ProjectOverdueTexts = projectOverdue.Select(x => $"逾期 {x.Overdue} / 到期 {x.Due}").ToList();

        var loads = Tasks.Where(t => t.Status != TaskStatus.Completed)
            .GroupBy(t => string.IsNullOrWhiteSpace(t.AssigneeName) ? "未分配" : t.AssigneeName!)
            .Select(g => new { Name = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count).ThenBy(x => x.Name).Take(10).ToList();
        MemberNames = loads.Select(x => x.Name).ToList();
        MemberLoads = loads.Select(x => x.Count).ToList();
        return Page();
    }
}
