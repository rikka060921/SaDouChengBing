using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using ToDo.Context;
using ToDo.Entities;
using TaskStatus = ToDo.Entities.TaskStatus;

namespace ToDo.Razor.Pages.Effectiveness;

public class StatusModel : EffectivenessPageModel
{
    public StatusModel(ApplicationDbContext context, UserManager<ApplicationUser> userManager) : base(context, userManager) { }

    public List<string> ProjectNames { get; set; } = new();
    public List<object> StackedSeries { get; set; } = new();
    public List<double> RetentionValues { get; set; } = new();
    public List<string> TransitionLabels { get; set; } = new() { "未开始→进行中", "进行中→待审核", "待审核→已完成" };
    public List<int> TransitionValues { get; set; } = new();
    public List<StatusRow> Rows { get; set; } = new();
    public static string[] StatusNames { get; } = { "已完成", "进行中", "待审核", "未开始", "已逾期" };

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAsync()) return Challenge();
        var colors = new Dictionary<string, string>
        {
            ["已完成"] = "#22a06b", ["进行中"] = "#2f6bff", ["待审核"] = "#f0a020", ["未开始"] = "#b9c4d0", ["已逾期"] = "#e8534d"
        };
        // 逾期相关指标按截止时间取样，其余按创建时间取样
        IReadOnlyList<EffectivenessTask> Source(string status) => status == "已逾期" ? DeadlineTasks : Tasks;

        var projects = Tasks.Concat(DeadlineTasks).GroupBy(t => new { t.ProjectId, t.ProjectName }).OrderBy(g => g.Key.ProjectName).ToList();
        ProjectNames = projects.Select(g => g.Key.ProjectName).ToList();
        foreach (var status in StatusNames)
        {
            var source = Source(status);
            StackedSeries.Add(new
            {
                name = status,
                color = colors[status],
                data = projects.Select(g => source.Count(t => t.ProjectId == g.Key.ProjectId && IsInDisplayStatus(t, status))).ToList()
            });
            RetentionValues.Add(AverageRetention(status, source));
            var count = source.Count(t => IsInDisplayStatus(t, status));
            Rows.Add(new StatusRow
            {
                Status = status,
                Count = count,
                Percent = TotalTaskCount == 0 ? 0 : Math.Round(count * 100.0 / TotalTaskCount, 1),
                Retention = status == "已完成" ? "—" : $"{AverageRetention(status, source):0.0} 天",
                Earliest = EarliestRetention(status, source),
                Health = status == "已逾期" || status == "待审核" && AverageRetention(status, source) > 7 ? "需处理" : status == "未开始" && AverageRetention(status, source) > 7 ? "关注" : "正常"
            });
        }

        var transitions = new Dictionary<string, int> { ["NotStarted>InProgress"] = 0, ["InProgress>PendingConfirmation"] = 0, ["PendingConfirmation>Completed"] = 0 };
        foreach (var log in Logs)
        {
            var operatedAt = AppTime.ToBeijingTime(log.OperatedAt);
            if (!IsAllHistory && (operatedAt < RangeStart || operatedAt >= RangeEndExclusive)) continue;
            var before = ParseStatus(log.BeforeContent);
            var after = ParseStatus(log.AfterContent);
            if (before.HasValue && after.HasValue && before != after)
            {
                var key = $"{before}>{after}";
                if (transitions.ContainsKey(key)) transitions[key]++;
            }
        }
        TransitionValues = new List<int> { transitions["NotStarted>InProgress"], transitions["InProgress>PendingConfirmation"], transitions["PendingConfirmation>Completed"] };
        return Page();
    }

    public class StatusRow
    {
        public string Status { get; set; } = string.Empty;
        public int Count { get; set; }
        public double Percent { get; set; }
        public string Retention { get; set; } = string.Empty;
        public string Earliest { get; set; } = string.Empty;
        public string Health { get; set; } = string.Empty;
    }
}
