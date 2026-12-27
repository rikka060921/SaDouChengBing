using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Domain.AI;

namespace ToDo.Razor.Pages.Projects;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(28 * 1024 * 1024)]
public sealed class IntakeModel(ApplicationDbContext db, ProjectDocumentService files,
    IDataProtectionProvider protection, ILogger<IntakeModel> logger) : PageModel
{
    private sealed record DraftTicket(Guid Id, IntakePlan Plan, string[] Sources);
    private sealed record ReviewTicket(DraftTicket Draft, List<IntakeEdit> Edits, List<IntakeChange> Changes);
    private readonly ProjectIntake _service = new(db);
    private readonly IntakeSources _sources = new(db, files);
    private int Actor => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;
    [BindProperty(SupportsGet = true)] public int ProjectId { get; set; }
    [BindProperty(SupportsGet = true)] public int? MeetingId { get; set; }
    [BindProperty(SupportsGet = true)] public bool Gaps { get; set; }
    [BindProperty] public string? Input { get; set; }
    [BindProperty] public bool UseAi { get; set; }
    [BindProperty] public List<IFormFile> Uploads { get; set; } = [];
    [BindProperty] public List<string> Selected { get; set; } = [];
    [BindProperty] public string? Token { get; set; }
    [BindProperty] public List<IntakeEdit> Rows { get; set; } = [];
    public IntakeScope Scope { get; private set; } = null!;
    public IntakePlan? Plan { get; private set; }
    public List<IntakeChange>? Review { get; private set; }
    public List<IntakeSource> Choices => _sources.Choices;
    public List<string> Warnings => _sources.Warnings;
    public string? Error { get; private set; }
    public bool Restart { get; private set; }
    public Dictionary<int, string> Projects { get; private set; } = [];
    public int MissingDates => Scope.Tasks.Count(t => t.Editable && t.Due == null);

    private ITimeLimitedDataProtector Seal<T>() => protection.CreateProtector(
        $"ToDo.Intake.v1:{typeof(T).Name}:{Actor}:{ProjectId}").ToTimeLimitedDataProtector();
    private string Protect<T>(T data) => Seal<T>().Protect(JsonSerializer.Serialize(data), TimeSpan.FromMinutes(30));
    private T Open<T>() where T : class =>
        JsonSerializer.Deserialize<T>(Seal<T>().Unprotect(Token ?? "")) ?? throw new CryptographicException();

    public Task<IActionResult> OnGetAsync(CancellationToken ct) => RunAsync("start", ct);
    public Task<IActionResult> OnPostPreviewAsync(CancellationToken ct) => RunAsync("preview", ct);
    public Task<IActionResult> OnPostReviewAsync(CancellationToken ct) => RunAsync("review", ct);
    public Task<IActionResult> OnPostReviseAsync(CancellationToken ct) => RunAsync("revise", ct);
    public Task<IActionResult> OnPostApplyAsync(CancellationToken ct) => RunAsync("apply", ct);

    private async Task<IActionResult> RunAsync(string stage, CancellationToken ct)
    {
        if (Actor == 0) return Challenge();
        try
        {
            if (ProjectId == 0 && stage == "start")
            {
                var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == Actor && !u.IsDeleted
                    && u.Status == ToDo.Entities.UserStatus.Active, ct);
                if (user == null) return Forbid();
                Projects = await db.Project.AsNoTracking().Where(p => !p.IsDeleted && p.Status == ProjectStatus.Active
                    && (user.Role == ToDo.Entities.UserRole.systemAdmin || p.LeaderUserId == Actor
                        || db.ProjectUsers.Any(m => m.ProjectId == p.Id && m.UserId == Actor && m.ProjectRole == (int)ProjectRole.Admin)))
                    .OrderBy(p => p.Name).ToDictionaryAsync(p => p.Id, p => p.Name, ct);
                return Page();
            }
            Scope = await _service.LoadAsync(ProjectId, Actor, ct);
            if (stage is "start" or "preview") await _sources.LoadAsync(Scope, Actor, ct);
            if (stage == "start")
            {
                if (MeetingId > 0)
                {
                    var ids = Choices.Where(c => c.MeetingId == MeetingId).Select(c => c.Seed?.TaskId).ToHashSet();
                    Selected = Choices.Where(c => c.Kind == IntakeSources.Work && ids.Contains(c.Seed!.TaskId))
                        .Select(c => c.Key).Take(ProjectIntake.Limit).ToList();
                    Warnings.Add($"从会议 #{MeetingId} 预选了 {Selected.Count} 项可调整的人工任务（最多 {ProjectIntake.Limit} 项），以当前任务信息为准。");
                }
                else if (Gaps)
                {
                    Selected = Scope.Tasks.Where(t => t.CanAssign && (t.OwnerId == null || t.Due == null))
                        .Take(ProjectIntake.Limit).Select(t => $"t:{t.Id}").ToList();
                    Warnings.Add($"已预选 {Selected.Count} 项缺负责人或日期的任务（最多 {ProjectIntake.Limit} 项）。批量设置前请核对已有值。");
                }
                return Page();
            }
            if (stage == "preview")
            {
                if (!ModelState.IsValid) throw new IntakeValidationException("输入格式不正确，请检查。");
                var seeds = await CollectAsync(ct);
                // An AI response can arrive after a membership change.
                Scope = await _service.LoadAsync(ProjectId, Actor, ct);
                var plan = IntakePlanner.Preview(Scope, seeds);
                Rows = plan.Drafts.Select(IntakeEdit.From).ToList();
                Token = Protect(new DraftTicket(Guid.NewGuid(), plan, Selected.ToArray()));
                Plan = plan;
                ModelState.Clear();
                return Page();
            }
            if (stage == "review")
            {
                var ticket = Open<DraftTicket>();
                Plan = ticket.Plan;
                if (Rows.Count != Plan.Drafts.Count) return BadRequest();
                if (!ModelState.IsValid) throw new IntakeValidationException("字段格式不正确，请检查日期、成员和优先级。");
                var changes = IntakePlanner.Review(Scope, Plan, Rows);
                await RemoveKnownLinksAsync(changes, ct);
                if (changes.Count == 0) throw new IntakeValidationException("所选来源已关联，无需重复写入。");
                Token = Protect(new ReviewTicket(ticket, Rows, changes));
                ModelState.Clear();
                Review = changes;
                return Page();
            }
            var confirmed = Open<ReviewTicket>();
            if (!ModelState.IsValid) return BadRequest();
            if (stage == "revise")
            {
                Plan = confirmed.Draft.Plan;
                Rows = confirmed.Edits;
                Token = Protect(confirmed.Draft);
                ModelState.Clear();
                return Page();
            }
            if (confirmed.Draft.Sources.Any(k => !k.StartsWith("t:")))
            {
                await _sources.LoadAsync(Scope, Actor, ct);
                if (confirmed.Draft.Sources.Except(Choices.Select(c => c.Key)).Any())
                    throw new IntakeValidationException("资料或来源已变化，请重新整理。");
            }
            var result = await _service.ApplyAsync(ProjectId, Actor, confirmed.Draft.Id, confirmed.Changes, ct);
            TempData["Message"] = $"快速接入完成：新增 {result.Created} 项，更新 {result.Updated} 项，关联 {result.Linked} 条来源。未改动历史和验收结果。";
            return RedirectToPage("/Tasks/Index", new { projectId = ProjectId });
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        { Error = "预览已过期或与当前账号、项目不符，请重新整理。"; }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Intake conflict for project {ProjectId}", ProjectId);
            Error = "批次已处理或任务发生冲突，请返回任务列表核对。";
        }
        catch (IntakeValidationException ex)
        { Error = ex.Message; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Intake stage {Stage} failed for project {ProjectId}: {ErrorType}", stage, ProjectId, ex.GetType().Name);
            Error = "无法处理这批内容，请检查文件格式、编码及来源，或分批重试。";
        }
        Restart = stage is "apply" or "revise" || stage == "review" && Plan == null;
        return Scope == null ? BadRequest() : Page();
    }

    private async Task<List<IntakeSeed>> CollectAsync(CancellationToken ct)
    {
        if (Selected.Count > ProjectIntake.Limit || Uploads.Count > 5)
            throw new IntakeValidationException("每批最多选 60 条来源、上传 5 个文件。");
        var seeds = new List<IntakeSeed>();
        var inputs = new List<IntakeText>();
        var keys = Choices.ToDictionary(s => s.Key);
        if (!string.IsNullOrWhiteSpace(Input)) inputs.Add(new("粘贴内容", Input));
        foreach (var upload in Uploads) inputs.Add(await IntakeSources.FileAsync(upload, ct));
        foreach (var key in Selected.Distinct())
        {
            if (key == null || !keys.TryGetValue(key, out var item))
                throw new IntakeValidationException("选中的记录不存在或已更新，请重新选择。");
            if (item.Seed != null) seeds.Add(item.Seed);
            else if (inputs.Count >= 10) throw new IntakeValidationException("每批最多读取 10 份正文。");
            else inputs.Add(await _sources.TextAsync(item, ProjectId, ct));
        }
        if (inputs.Sum(x => x.Content.Length) > 30000)
            throw new IntakeValidationException("每批正文合计限 3 万字，请减少文件或分段粘贴。");
        if (UseAi && inputs.Count > 0)
        {
            try
            {
                var ai = HttpContext.RequestServices.GetRequiredService<IAIService>();
                seeds.AddRange(await IntakeParser.ExtractAsync(inputs, ai, ct));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Intake AI failed: {Type}", ex.GetType().Name);
                throw new IntakeValidationException("AI 未返回可核对的完整建议。请检查模型配置、缩短内容，或关闭 AI 改用每行一项。");
            }
        }
        else seeds.AddRange(inputs.SelectMany(IntakeParser.Lines).Take(ProjectIntake.Limit + 1));
        return seeds;
    }

    private async Task RemoveKnownLinksAsync(List<IntakeChange> changes, CancellationToken ct)
    {
        var ids = changes.Where(c => c.TaskId.HasValue && c.References.Length > 0).Select(c => c.TaskId!.Value).ToList();
        if (ids.Count == 0) return;
        var known = await db.TaskComments.AsNoTracking().Where(c => ids.Contains(c.TaskId) && c.Content.StartsWith("关联来源："))
            .Select(c => new { c.TaskId, c.Content }).ToListAsync(ct);
        for (int i = changes.Count - 1; i >= 0; i--)
        {
            var change = changes[i];
            if (change.TaskId == null) continue;
            var refs = change.References.Where(r => !known.Any(c => c.TaskId == change.TaskId && c.Content == "关联来源：" + r)).ToArray();
            if (refs.Length == 0 && change.Values == IntakeValues.Of(Scope.Tasks.Single(t => t.Id == change.TaskId)))
                changes.RemoveAt(i);
            else changes[i] = change with { References = refs };
        }
    }
}
