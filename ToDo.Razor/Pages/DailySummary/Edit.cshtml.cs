using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Entities.DailySummary;

namespace ToDo.Razor.Pages.DailySummary;

[Authorize]
public sealed class EditModel(ApplicationDbContext context) : PageModel
{
    [BindProperty(SupportsGet = true)] public int SummaryId { get; set; }
    [BindProperty, Required] public string ExpectedVersion { get; set; } = string.Empty;
    [BindProperty, Required(ErrorMessage = "请输入日报正文"), StringLength(DailyWorkSummary.MaximumEditableLength)]
    public string ReportBody { get; set; } = string.Empty;
    public DailyWorkSummary Summary { get; private set; } = null!;

    private int ActorId => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    public async Task<IActionResult> OnGetAsync()
    {
        if (ActorId == 0) return Challenge();
        if (!await LoadAsync()) return NotFound();
        ExpectedVersion = PersonalDailyEditService.VersionOf(Summary);
        ReportBody = Summary.EditedSummary ?? Summary.TotalSummary;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (ActorId == 0) return Challenge();
        if (!await LoadAsync()) return NotFound();
        if (!ModelState.IsValid) return Page();
        try
        {
            await new PersonalDailyEditService(context).SaveAsync(ActorId, SummaryId, ReportBody, ExpectedVersion, HttpContext.RequestAborted);
            TempData["Message"] = "日报已保存为人工修订版，AI 原稿已保留。";
            return RedirectToPage("./Details", new { selectDate = Summary.SummaryDate.ToString("yyyy-MM-dd") });
        }
        catch (UnauthorizedAccessException) { return NotFound(); }
        catch (InvalidOperationException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HttpContext.RequestServices.GetService<ILogger<EditModel>>()?.LogError(ex, "Saving personal daily revision failed");
            ModelState.AddModelError(string.Empty, "日报暂时无法保存，输入已保留，请复制备份后重试。");
        }
        return Page();
    }

    private async Task<bool> LoadAsync()
    {
        Response.Headers.CacheControl = "private, no-store";
        var summary = await new PersonalDailyEditService(context).FindAsync(ActorId, SummaryId, HttpContext.RequestAborted);
        if (summary == null) return false;
        Summary = summary;
        return true;
    }
}
