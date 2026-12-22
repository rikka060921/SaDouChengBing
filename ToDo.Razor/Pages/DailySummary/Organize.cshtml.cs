using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Entities;

namespace ToDo.Razor.Pages.DailySummary;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class OrganizeModel(ApplicationDbContext context, WorkReportService reports, IDataProtectionProvider protection) : PageModel
{
    private readonly IDataProtector _protector = protection.CreateProtector("DailySummary.Organize.v1");
    private int ActorId => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;
    [BindProperty(SupportsGet = true)] public DateTime ReportDate { get; set; } = AppTime.Today;
    [BindProperty] public List<Row> Rows { get; set; } = [];
    public Dictionary<int, DailyProjectDraft> Drafts { get; private set; } = [];

    public sealed class Row
    {
        public bool Selected { get; set; }
        public int ProjectId { get; set; }
        public int Revision { get; set; }
        public string? Stamp { get; set; }
        public string? Content { get; set; }
    }

    private string Key(Row row, int index) => $"{ActorId}:{ReportDate:yyyyMMdd}:{index}:{row.ProjectId}:{row.Revision}";

    private async Task LoadAsync() => Drafts = (await DailyProjectDraft.LoadAsync(context, ActorId, ReportDate,
        HttpContext.RequestAborted)).ToDictionary(d => d.ProjectId);

    public async Task<IActionResult> OnGetAsync()
    {
        if (ActorId == 0) return Challenge();
        if (!ModelState.IsValid) return BadRequest();
        try { await LoadAsync(); }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (InvalidOperationException ex) { ModelState.AddModelError("", ex.Message); return Page(); }
        foreach (var draft in Drafts.Values)
        {
            var row = new Row { ProjectId = draft.ProjectId, Revision = draft.Revision, Content = draft.InitialText };
            row.Stamp = _protector.Protect(Key(row, Rows.Count));
            Rows.Add(row);
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (ActorId == 0) return Challenge();
        if (!ModelState.IsValid || ReportDate.Date < new DateTime(2000, 1, 1) || ReportDate.Date > AppTime.Today) return BadRequest();
        try
        {
            // 绑定收件项目、日期、账号、表单行序及预期版本，避免把 A 项目的正文错发到 B。
            for (var i = 0; i < Rows.Count; i++)
                if (string.IsNullOrEmpty(Rows[i].Stamp) || _protector.Unprotect(Rows[i].Stamp!) != Key(Rows[i], i))
                    return BadRequest();
            var selected = Rows.Where(r => r.Selected).Select(r => new WorkReportService.ProjectNote(
                r.ProjectId, r.Content ?? "", r.Revision)).ToList();
            await reports.ConfirmProjectNotesAsync(ActorId, ReportDate, selected, HttpContext.RequestAborted);
            TempData["Message"] = $"已确认 {selected.Count} 个项目的日报。未勾选的项目和个人全文没有变动。";
            return RedirectToPage("./Details", new { selectDate = ReportDate.ToString("yyyy-MM-dd") });
        }
        catch (CryptographicException) { return BadRequest(); }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (InvalidOperationException ex)
        {
            ModelState.AddModelError("", ex.Message);
            try { await LoadAsync(); }
            catch (UnauthorizedAccessException) { return Forbid(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HttpContext.RequestServices.GetService<ILogger<OrganizeModel>>()?.LogError(ex, "Confirming project daily notes failed");
            ModelState.AddModelError("", "保存失败，输入已保留。请先复制内容备份，再刷新核对。");
        }
        return Page();
    }
}
