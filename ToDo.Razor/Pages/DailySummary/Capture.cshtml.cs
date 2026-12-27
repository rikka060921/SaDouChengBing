using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Entities;

namespace ToDo.Razor.Pages.DailySummary;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CaptureModel(ApplicationDbContext db) : PageModel
{
    [BindProperty(SupportsGet = true)] public int ProjectId { get; set; }
    [BindProperty, Required, StringLength(1000)] public string Note { get; set; } = "";
    [BindProperty] public Guid Submission { get; set; }
    [BindProperty] public string? TaskChoice { get; set; }
    public Dictionary<int, string> Projects { get; private set; } = [];
    public List<PersonalWorkNote> Notes { get; private set; } = [];
    public List<ToDoTask> Work { get; private set; } = [];
    private int Actor => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == Actor && !u.IsDeleted
            && u.Status == UserStatus.Active, ct);
        if (user == null) return false;
        Projects = (await new DailyReportService(db, null!).GetAccessibleProjects(user, activeOnly: true))
            .ToDictionary(p => int.Parse(p.Value), p => p.Text);
        var ids = Projects.Keys.ToList();
        Notes = await db.PersonalWorkNotes.AsNoTracking().Where(n => n.UserId == Actor && ids.Contains(n.ProjectId)
            && n.CreatedAt >= AppTime.Today).OrderByDescending(n => n.CreatedAt).Take(20).ToListAsync(ct);
        Work = await new TaskProgressService(db).MyActiveTasks(Actor).AsNoTracking()
            .Where(t => ids.Contains(t.ProjectId)).OrderBy(t => t.Title).ToListAsync(ct);
        return true;
    }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct)) return Forbid();
        if (ProjectId > 0 && !Projects.ContainsKey(ProjectId)) return Forbid();
        if (ProjectId == 0 && Projects.Count == 1) ProjectId = Projects.Keys.Single();
        Submission = Guid.NewGuid();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct)) return Forbid();
        if (ProjectId <= 0) ModelState.AddModelError("", "请选择这条记录所属的项目。");
        else if (!Projects.ContainsKey(ProjectId)) return Forbid();
        if (Submission == Guid.Empty) return BadRequest();
        if (!ModelState.IsValid) return Page();
        var id = $"{Actor}:{Submission:N}";
        try
        {
            if (!string.IsNullOrEmpty(TaskChoice))
            {
                var task = Work.SingleOrDefault(t => t.ProjectId == ProjectId && $"{t.Id}:{t.ConcurrencyVersion}" == TaskChoice);
                if (task == null)
                {
                    ModelState.AddModelError("", "该任务已变化，或不属于当前项目，请重新选择。");
                    return Page();
                }
                // Task progress already feeds the report. Do not create a second private note.
                db.TaskSplitSubmissions.Add(new TaskSplitSubmission { Id = "progress:" + id });
                await new TaskProgressService(db).SaveAsync(task.Id, Actor, task.ConcurrencyVersion, task.Progress, Note, false, ct);
                TempData["CaptureResult"] = $"已将进展写入任务 #{task.Id}，未提交验收。";
            }
            else
            {
                db.PersonalWorkNotes.Add(new PersonalWorkNote { Id = id, UserId = Actor, ProjectId = ProjectId, Content = Note.Trim() });
                await db.SaveChangesAsync(ct);
                TempData["CaptureResult"] = "已保存到今天的个人速记。确认共享前，仅你自己可见。";
            }
            return RedirectToPage(new { projectId = ProjectId });
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            ModelState.AddModelError("", "可能已提交或项目有变化。请核对后再试，输入已保留。");
            return Page();
        }
    }
}
