using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Entities;

namespace ToDo.Domain;

public sealed record DailyProjectDraft(int ProjectId, string ProjectName, string Source, string Records, string? Saved, int Revision)
{
    public string InitialText => Saved ?? Records;

    public static async Task<List<DailyProjectDraft>> LoadAsync(ApplicationDbContext context, int userId, DateTime date, CancellationToken ct)
    {
        date = date.Date;
        if (date < new DateTime(2000, 1, 1) || date > AppTime.Today) throw new InvalidOperationException("请选择2000年起至今天的日期");
        var user = await context.Users.AsNoTracking().SingleOrDefaultAsync(u =>
            u.Id == userId && !u.IsDeleted && u.Status == UserStatus.Active, ct) ?? throw new UnauthorizedAccessException();
        var projects = await new DailyReportService(context, null!).GetAccessibleProjects(user, activeOnly: true);
        var names = projects.ToDictionary(p => int.Parse(p.Value), p => p.Text);
        var ids = names.Keys.ToList();
        if (ids.Count == 0) return [];
        var until = date.AddDays(1);
        var notes = await context.DailyReportSupplements.AsNoTracking()
            .Where(n => n.UserId == userId && n.ReportDate == date && ids.Contains(n.ProjectId)
                && !context.DailyReportSupplements.Any(later => later.UserId == userId && later.ProjectId == n.ProjectId
                    && later.ReportDate == date && later.Revision > n.Revision))
            .ToDictionaryAsync(n => n.ProjectId, ct);

        // 只投影本人的项目分项。个人全文和人工修订可能包含其他项目，不作为任何项目的草稿。
        var details = await context.DailyProjectSummaryDetails.AsNoTracking()
            .Where(d => !d.IsDeleted && ids.Contains(d.ProjectId) && !d.DailyWorkSummary.IsDeleted
                && d.DailyWorkSummary.UserId == userId && d.DailyWorkSummary.SummaryStatus == 1
                && d.DailyWorkSummary.SummaryDate >= date && d.DailyWorkSummary.SummaryDate < until)
            .OrderByDescending(d => d.Id).Select(d => new { d.ProjectId, d.ProjectSummary }).ToListAsync(ct);
        var system = details.Where(d => !string.IsNullOrWhiteSpace(d.ProjectSummary))
            .DistinctBy(d => d.ProjectId).ToDictionary(d => d.ProjectId, d => d.ProjectSummary.Trim());
        var missing = ids.Where(id => !system.ContainsKey(id)).ToList();
        var records = new Dictionary<int, List<string>>();
        void Add(int projectId, string line)
        {
            if (!records.TryGetValue(projectId, out var lines)) records[projectId] = lines = [];
            lines.Add("- " + line.ReplaceLineEndings(" "));
        }

        // 尚无分项时按自然日批量查询，不触发模型、不推进自动日报采集检查点。
        if (missing.Count > 0)
        {
            var startUtc = AppTime.ToUtc(date);
            var endUtc = AppTime.ToUtc(until);
            var authored = context.TaskComments.AsNoTracking().Where(c => c.AuthorId == userId && !c.IsAiGenerated
                && !c.AiSessionId.HasValue && string.IsNullOrEmpty(c.AgentKey) && c.CreatedAt >= date && c.CreatedAt < until
                && c.Task != null && !c.Task.IsDeleted && missing.Contains(c.Task.ProjectId));
            var notesByTask = (await authored.Where(c => c.Content.StartsWith("进展更新：") || c.Content.StartsWith("提交验收："))
                .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).Select(c => new { c.TaskId, c.Content })
                .ToListAsync(ct)).ToLookup(c => c.TaskId, c => c.Content);
            var tasks = await context.ToDoTasks.AsNoTracking().Where(t => !t.IsDeleted && missing.Contains(t.ProjectId))
                .Select(t => new
                {
                    t.ProjectId, t.Id, t.Title,
                    Created = t.CreatorId == userId && t.CreatedAt >= date && t.CreatedAt < until,
                    Updated = context.ChangeLogs.Any(l => l.TaskId == t.Id && l.ProjectId == t.ProjectId
                        && l.OperationTarget == OperationTarget.任务 && l.OperationStatus == OperationStatus.成功
                        && l.OperatedByUserId == userId && l.OperatedAt >= startUtc && l.OperatedAt < endUtc),
                    Commented = authored.Any(c => c.TaskId == t.Id)
                }).Where(t => t.Created || t.Updated || t.Commented).OrderBy(t => t.Id).ToListAsync(ct);
            foreach (var task in tasks)
            {
                var progress = notesByTask[task.Id].Distinct().ToList();
                var action = task.Created ? "创建" : progress.Count > 0 ? "跟进" : task.Updated ? "更新" : "评论";
                Add(task.ProjectId, $"{action}任务 #{task.Id}「{task.Title}」");
                foreach (var note in progress) records[task.ProjectId].Add("  " + note.ReplaceLineEndings(" "));
            }
            var meetings = await context.MeetingMinutes.AsNoTracking().Where(m => !m.IsDeleted && m.CreatorId == userId
                && missing.Contains(m.ProjectId) && m.CreatedAt >= date && m.CreatedAt < until)
                .OrderBy(m => m.Id).Select(m => new { m.ProjectId, m.MeetingTitle }).ToListAsync(ct);
            foreach (var m in meetings) Add(m.ProjectId, $"新建会议纪要「{m.MeetingTitle}」");
            var documents = await context.ProjectDocuments.AsNoTracking().Where(d => missing.Contains(d.ProjectId)
                && d.UploadedById == userId && d.UploadedAt >= date && d.UploadedAt < until)
                .OrderBy(d => d.Id).Select(d => new { d.ProjectId, d.FileName, d.VersionNumber }).ToListAsync(ct);
            foreach (var d in documents) Add(d.ProjectId, $"上传资料「{d.FileName}」v{d.VersionNumber}");
        }

        // Private candidates are shown only in the author's confirmation form, never directly to the weekly generator.
        var captures = await context.PersonalWorkNotes.AsNoTracking().Where(n => ids.Contains(n.ProjectId)
            && n.UserId == userId && n.CreatedAt >= date && n.CreatedAt < until).OrderBy(n => n.CreatedAt).ToListAsync(ct);
        var commits = await context.ProjectGitCommits.AsNoTracking().Where(c => ids.Contains(c.ProjectId)
            && c.MappedUserId == userId && c.CommittedAt >= date && c.CommittedAt < until)
            .OrderBy(c => c.CommittedAt).ToListAsync(ct);
        foreach (var note in captures) Add(note.ProjectId, "速记：" + note.Content);
        foreach (var commit in commits) Add(commit.ProjectId, $"Git {commit.Sha[..8]}：{commit.Subject}");
        var extra = captures.Select(n => n.ProjectId).Concat(commits.Select(c => c.ProjectId)).ToHashSet();
        return ids.Where(id => notes.ContainsKey(id) || system.ContainsKey(id) || records.ContainsKey(id))
            .Select(id => new DailyProjectDraft(id, names[id], extra.Contains(id) ? "本人工作记录与速记 / Git 候选" :
                    system.ContainsKey(id) ? "系统日报 · 项目分项" : "本人当日工作记录",
                string.Join("\n", new[] { system.GetValueOrDefault(id), string.Join("\n", records.GetValueOrDefault(id) ?? []) }
                    .Where(s => !string.IsNullOrWhiteSpace(s))),
                notes.GetValueOrDefault(id)?.Content, notes.GetValueOrDefault(id)?.Revision ?? 0))
            .OrderBy(d => d.Revision > 0).ThenBy(d => d.ProjectName).ToList();
    }
}
