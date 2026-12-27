using ToDo.Entities;

namespace ToDo.Domain;

public sealed record IntakeDraft(IntakeSeed Seed, IntakeTask? Existing, IntakeValues Values, string Hint, bool Similar = false);
public sealed record IntakePlan(List<IntakeDraft> Drafts, List<string> Skipped, Dictionary<int, int> LinkTargets);
public sealed class IntakeEdit
{
    public int Index { get; set; }
    public bool Selected { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public int? OwnerId { get; set; }
    public string? Date { get; set; }
    public TaskPriority? Priority { get; set; }
    public int? GroupId { get; set; }
    public int? LinkTaskId { get; set; }

    public static IntakeEdit From(IntakeDraft d, int index) => new()
    {
        Index = index, Title = d.Seed.Title, Description = d.Seed.Description,
        OwnerId = d.Values.OwnerId, Date = d.Values.Due?.ToString("yyyy-MM-dd"),
        Priority = d.Values.Priority, GroupId = d.Values.GroupId, LinkTaskId = d.Existing?.Id
    };
}

public static class IntakePlanner
{
    public static IntakePlan Preview(IntakeScope scope, IReadOnlyList<IntakeSeed> seeds)
    {
        if (seeds.Count is < 1 or > ProjectIntake.Limit)
            throw new IntakeValidationException($"请提供 1–{ProjectIntake.Limit} 项有效内容，数量较多时请分批。");
        var drafts = new List<IntakeDraft>();
        var skipped = new List<string>();
        var titles = scope.Tasks.ToLookup(t => ProjectIntake.Key(t.Title));
        var seen = new HashSet<string>();
        var targets = new HashSet<int>();
        foreach (var seed in seeds)
        {
            var key = ProjectIntake.Key(seed.Title);
            var exact = titles[key].ToList();
            var match = seed.TaskId.HasValue ? scope.Tasks.Find(t => t.Id == seed.TaskId) : exact.FirstOrDefault();
            var prefix = $"{seed.Source} · {seed.Title}：";
            if (!seed.LinkOnly && (key.Length == 0 || seed.TaskId == null && !seen.Add(key)))
            {
                skipped.Add(prefix + "本批重名，保留首条，请核对有无不同分工。");
                continue;
            }
            if (!seed.LinkOnly && (seed.TaskId.HasValue && match == null || !seed.TaskId.HasValue && exact.Count > 1))
            {
                skipped.Add(prefix + "目标不存在或同名任务不唯一，请在任务列表核对。");
                continue;
            }
            if (seed.LinkOnly && seed.TaskId == null && exact.Count > 1) match = null;
            if (match != null && !match.Editable)
            {
                skipped.Add(prefix + $"#{match.Id} 已结束或为数字员工任务，不改动。");
                continue;
            }
            if (match != null && !seed.LinkOnly && !targets.Add(match.Id))
            {
                skipped.Add(prefix + "同一任务已列出。");
                continue;
            }
            var hints = new List<string>();
            var similar = false;
            if (match == null && !seed.LinkOnly)
            {
                var other = scope.Tasks.FirstOrDefault(t => Similar(key, ProjectIntake.Key(t.Title)));
                var peer = drafts.FirstOrDefault(d => !d.Seed.LinkOnly && Similar(key, ProjectIntake.Key(d.Seed.Title)));
                if (other != null) hints.Add($"疑似已有 #{other.Id}「{other.Title}」，请核对");
                else if (peer != null) hints.Add($"与本批「{peer.Seed.Title}」相似");
                similar = other != null || peer != null;
            }
            var values = match == null ? new IntakeValues(null, null, TaskPriority.Medium, null) : IntakeValues.Of(match);
            if (seed.LinkOnly) hints.Add("只关联提交编号，不改状态和负责人");
            if (seed.History) hints.Add("来自只读档案，勾选表示现在需要跟进");
            if (!string.IsNullOrWhiteSpace(seed.Owner))
            {
                var owner = scope.MatchOwner(seed.Owner);
                if (owner == null) hints.Add($"请核对负责人「{seed.Owner}」");
                else if (values.OwnerId == null && match?.CanAssign != false) values = values with { OwnerId = owner };
                else if (values.OwnerId != owner) hints.Add($"原记录写的是 {seed.Owner}，保留现有负责人");
            }
            if (!string.IsNullOrWhiteSpace(seed.Date))
            {
                if (!IntakeParser.TryDate(seed.Date, out var date) || date < AppTime.Today)
                    hints.Add($"请核对日期「{seed.Date}」");
                else if (values.Due == null) values = values with { Due = date.AddHours(18) };
                else if (values.Due.Value.Date != date) hints.Add($"原记录写的是 {seed.Date}，保留现有截止日");
            }
            if (seed.Priority.Length > 0)
            {
                var priority = IntakeParser.Priority(seed.Priority);
                if (match == null && priority.HasValue) values = values with { Priority = priority.Value };
                if (values.Priority != priority) hints.Add($"请核对优先级「{seed.Priority}」");
            }
            if (seed.Group.Length > 0)
            {
                var ids = scope.Groups.Where(g => g.Value == seed.Group).Select(g => g.Key).ToList();
                if (ids.Count == 1 && values.GroupId == null) values = values with { GroupId = ids[0] };
                else if (ids.Count != 1 || values.GroupId != ids[0]) hints.Add($"请核对分组「{seed.Group}」");
            }
            if (match?.CanAssign == false) hints.Add("待审核，不能改派");
            if (seed.Source.EndsWith(" · AI 建议", StringComparison.Ordinal)) hints.Add("AI 建议，请对照来源说明核实");
            drafts.Add(new(seed, match, values, string.Join("；", hints), similar));
        }
        return new(drafts, skipped, drafts.Any(d => d.Seed.LinkOnly)
            ? scope.Tasks.Where(t => t.Editable).ToDictionary(t => t.Id, t => t.Version) : []);
    }

    private static bool Similar(string a, string b)
    {
        if (Math.Min(a.Length, b.Length) < 4) return false;
        if (a.Contains(b) || b.Contains(a)) return true;
        if (Math.Min(a.Length, b.Length) * 2 < Math.Max(a.Length, b.Length)) return false;
        var bigrams = Enumerable.Range(0, a.Length - 1).Select(i => a.Substring(i, 2)).ToHashSet();
        var overlap = 0;
        for (int i = 0; i + 1 < b.Length; i++) if (bigrams.Remove(b.Substring(i, 2))) overlap++;
        return 2d * overlap / (a.Length + b.Length - 2) >= .65;
    }

    public static List<IntakeChange> Review(IntakeScope scope, IntakePlan plan, List<IntakeEdit> edits)
    {
        if (edits.Count != plan.Drafts.Count || edits.Where((e, i) => e.Index != i).Any())
            throw new IntakeValidationException("预览行已变化，请重新整理。");
        var changes = new List<IntakeChange>();
        foreach (var edit in edits.Where(e => e.Selected))
        {
            var d = plan.Drafts[edit.Index];
            if (d.Seed.LinkOnly) continue;
            var current = d.Existing;
            var title = current?.Title ?? edit.Title?.Trim() ?? "";
            var date = current?.Due;
            if (edit.Date != date?.ToString("yyyy-MM-dd") && !string.IsNullOrEmpty(edit.Date))
            {
                if (!IntakeParser.TryDate(edit.Date, out var day)) throw new IntakeValidationException("请检查截止日期。");
                date = day.Add(date?.TimeOfDay ?? TimeSpan.FromHours(18));
            }
            var values = new IntakeValues(current?.CanAssign == false ? current.OwnerId : edit.OwnerId ?? current?.OwnerId,
                date, edit.Priority ?? current?.Priority ?? TaskPriority.Medium,
                edit.GroupId == -1 ? null : edit.GroupId ?? current?.GroupId);
            var refs = d.Seed.Reference == null ? Array.Empty<string>() : [d.Seed.Reference];
            if (current != null && values == IntakeValues.Of(current) && refs.Length == 0) continue;
            changes.Add(new(current?.Id, current?.Version ?? 0, title, current == null ? edit.Description?.Trim() ?? "" : "",
                values, d.Seed.Source, refs));
        }
        foreach (var edit in edits.Where(e => e.Selected && plan.Drafts[e.Index].Seed.LinkOnly))
        {
            var seed = plan.Drafts[edit.Index].Seed;
            var task = scope.Tasks.Find(t => t.Id == edit.LinkTaskId);
            if (task == null || !plan.LinkTargets.TryGetValue(task.Id, out var version) || task.Version != version)
                throw new IntakeValidationException("请选择未变化的本项目人工任务来关联 Git 提交。");
            var index = changes.FindIndex(c => c.TaskId == task.Id);
            if (index < 0) changes.Add(new(task.Id, version, task.Title, "", IntakeValues.Of(task), seed.Source, [seed.Reference!]));
            else changes[index] = changes[index] with { References = changes[index].References.Append(seed.Reference!).Distinct().ToArray() };
        }
        ProjectIntake.Validate(scope, changes);
        return changes;
    }
}
