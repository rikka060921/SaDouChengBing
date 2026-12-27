using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Entities;
using ToDo.Razor.Pages.DailySummary;

namespace ToDo.Test;

// 本地随机端口、临时库和真实 Razor 表单（包括防伪令牌），不启动模型或后台队列。
public sealed class WorkflowPageTests
{
    internal static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [], ApplicationName = typeof(OrganizeModel).Assembly.FullName,
            EnvironmentName = "Development", ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(database));
        builder.Services.AddIdentity<ApplicationUser, IdentityRole<int>>().AddEntityFrameworkStores<ApplicationDbContext>();
        builder.Services.AddRazorPages().AddApplicationPart(typeof(OrganizeModel).Assembly);
        builder.Services.AddScoped<ProjectDocumentService>();
        builder.Services.AddScoped(sp => new WorkReportService(sp.GetRequiredService<ApplicationDbContext>(), null));
        builder.Services.AddScoped(sp =>
        {
            var db = sp.GetRequiredService<ApplicationDbContext>();
            return new AgentWorkQueueService(db, null!, null!, null!, new EventBusService(db),
                new AgentOutcomeService(db), NullLogger<AgentWorkQueueService>.Instance);
        });
        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.Use((ctx, next) =>
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "test"));
            return next(ctx);
        });
        app.UseAuthorization();
        app.MapRazorPages();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Users.Add(new ApplicationUser { Id = 1, UserName = "member", Status = UserStatus.Active, Role = UserRole.teamMember });
            db.Project.AddRange(new Project { Id = 10, Name = "Project-A", LeaderUserId = 1, CreatedByUserId = 1 },
                new Project { Id = 20, Name = "Project-B", LeaderUserId = 1, CreatedByUserId = 1 });
            db.ToDoTasks.AddRange(new ToDoTask { Id = 1, ProjectId = 10, CreatorId = 1, Title = "Deliver-A" },
                new ToDoTask { Id = 2, ProjectId = 20, CreatorId = 1, Title = "Deliver-B" });
            await db.SaveChangesAsync();
        }
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        return app;
    }

    internal static string Input(string html, string name)
    {
        var input = Regex.Match(html, $"<input[^>]*name=\"{Regex.Escape(name)}\"[^>]*>");
        Assert.True(input.Success, name);
        return WebUtility.HtmlDecode(Regex.Match(input.Value, "value=\"([^\"]*)\"").Groups[1].Value);
    }

    [Fact]
    public async Task Organize_RequiresConfirmationAndRejectsSwappedRecipients()
    {
        await using var app = await StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string page = "/DailySummary/Organize";
        var html = await client.GetStringAsync(page);
        Assert.Contains("Deliver-A", html);
        Assert.Contains("Deliver-B", html);
        Assert.DoesNotContain("checked=\"checked\"", html);
        Dictionary<string, string> form = new() { ["__RequestVerificationToken"] = Input(html, "__RequestVerificationToken"),
            ["ReportDate"] = AppTime.Today.ToString("yyyy-MM-dd") };
        for (var i = 0; i < 2; i++)
        {
            foreach (var field in new[] { "ProjectId", "Revision", "Stamp" })
            {
                var key = $"Rows[{i}].{field}";
                form[key] = Input(html, key);
            }
            form[$"Rows[{i}].Content"] = $"Confirmed-{i}";
        }
        var preview = await client.PostAsync(page, new FormUrlEncodedContent(form));
        Assert.Contains("Confirmed-0", await preview.Content.ReadAsStringAsync());
        form["Rows[0].Selected"] = "true";
        form["Rows[0].ProjectId"] = "20";
        var tampered = await client.PostAsync(page, new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);
        form["Rows[0].ProjectId"] = "10";
        var saved = await client.PostAsync(page, new FormUrlEncodedContent(form));
        Assert.Equal("/DailySummary/Details", saved.RequestMessage!.RequestUri!.AbsolutePath);
        using var scope = app.Services.CreateScope();
        var note = Assert.Single(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().DailyReportSupplements);
        Assert.Equal(10, note.ProjectId);
        Assert.Equal("Confirmed-0", note.Content);
    }

    [Fact]
    public async Task FailureDrilldown_FiltersEscapesAndOnlyAdminCanRetryLatestOnce()
    {
        await using var app = await StartAsync();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var task = await db.ToDoTasks.FirstAsync(t => t.Id == 1);
        var agent = new AgentDefinition { Id = 3, Name = "Writer", AgentKey = "writer", IsEnabled = true };
        db.AgentDefinitions.Add(agent);
        task.AssigneeType = TaskAssigneeType.DigitalEmployee;
        task.AgentDefinitionId = agent.Id;
        task.AgentExecutionStatus = AgentTaskExecutionStatus.Failed;
        var work = new AgentWorkItem { ProjectId = 10, TaskId = task.Id, AgentDefinitionId = 3, RequestedByUserId = 1,
            Status = AgentWorkItemStatus.Failed, IdempotencyKey = "failed", ErrorMessage = "timeout private-detail", Prompt = "private-prompt" };
        db.AgentWorkItems.Add(work);
        db.AgentWorkItems.Add(new AgentWorkItem { ProjectId = 20, TaskId = 2, AgentDefinitionId = 3, RequestedByUserId = 1,
            Status = AgentWorkItemStatus.Completed, IdempotencyKey = "other" });
        await db.SaveChangesAsync();
        const string status = "/Effectiveness/AgentStatus?ProjectId=10&MemberId=1&Range=7&Filter=failed";
        const string retry = status + "&handler=Retry";
        var html = await client.GetStringAsync(status);
        Assert.Contains("Deliver-A", html);
        Assert.Contains("/Tasks/Details/1", html);
        Assert.Contains("/Tasks/Edit/10/1", html);
        Assert.DoesNotContain("private-", html);
        Assert.DoesNotContain("Deliver-B", html);
        Assert.DoesNotContain("name=\"workItemId\"", html);
        string token = Input(await client.GetStringAsync("/DailySummary/Organize"), "__RequestVerificationToken");
        FormUrlEncodedContent RetryPost() => new(new Dictionary<string, string>
            { ["__RequestVerificationToken"] = token, ["workItemId"] = work.Id.ToString() });
        var denied = await client.PostAsync(retry, RetryPost());
        Assert.True(denied.StatusCode == HttpStatusCode.Forbidden ||
            (denied.StatusCode == HttpStatusCode.Redirect && denied.Headers.Location!.ToString().Contains("AccessDenied")));
        Assert.Equal(2, db.AgentWorkItems.Count());

        (await db.Users.SingleAsync()).Role = UserRole.systemAdmin;
        await db.SaveChangesAsync();
        var admin = await client.GetStringAsync(status);
        Assert.Contains("name=\"workItemId\"", admin);
        token = Input(admin, "__RequestVerificationToken");
        var result = await client.PostAsync(retry, RetryPost());
        Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(retry, RetryPost())).StatusCode);
        Assert.Single(db.AgentWorkItems.Where(w => w.TriggerType == AgentWorkTriggerType.ManualRetry));
    }

    [Fact]
    public async Task Dashboard_DrilldownsKeepScopeAndRenderPopulatedPages()
    {
        await using var app = await StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var task = await db.ToDoTasks.FindAsync(1);
        task!.AssigneeType = TaskAssigneeType.Human;
        task.AssigneeId = 1;
        task.EndTime = AppTime.Today.AddDays(-1);
        db.AgentDefinitions.Add(new AgentDefinition { Id = 3, Name = "Writer", AgentKey = "writer", IsEnabled = true });
        var approval = new ApprovalRequest { Id = 4, ProjectId = 10, RequestedById = 1, Status = ApprovalRequestStatus.Pending,
            ReviewMode = AgentToolReviewMode.HumanApproval, SourceType = "AgentToolCall" };
        db.ApprovalRequests.Add(approval);
        db.AgentWorkItems.Add(new AgentWorkItem { ProjectId = 10, TaskId = task.Id, AgentDefinitionId = 3,
            RequestedByUserId = 1, Status = AgentWorkItemStatus.WaitingApproval, WaitingApprovalRequestId = approval.Id, IdempotencyKey = "waiting" });
        for (var i = 0; i < 21; i++)
        {
            var session = new AiSession { AgentKey = "writer", ProjectId = 10, UserId = 1, TaskId = 1 };
            AgentUsageDetails.RecordCall(session, new ToDo.Domain.AI.AICompletionResult
                { ModelName = "model-" + i, InputTokens = 3, OutputTokens = 4, EstimatedCost = i + 1 }, "执行", 30);
            db.AiSessions.Add(session);
        }
        await db.SaveChangesAsync();
        const string query = "?ProjectId=10&MemberId=1&Range=7";
        var overview = WebUtility.HtmlDecode(await client.GetStringAsync("/Effectiveness/Index" + query));
        var overdueUrl = Regex.Match(overview, "href=\"([^\"]*#overdue)\"").Groups[1].Value;
        Assert.Contains("showOverdue=true", overdueUrl);
        var overdue = await client.GetStringAsync(overdueUrl);
        Assert.Contains("id=\"overdue\" open", overdue);
        Assert.Contains("Deliver-A", overdue);
        Assert.DoesNotContain("Deliver-B", overdue);
        var status = await client.GetStringAsync("/Effectiveness/AgentStatus" + query + "&filter=waiting");
        Assert.Contains("/Approvals", status);
        Assert.Contains("#approval-4", status);
        var first = WebUtility.HtmlDecode(await client.GetStringAsync("/Effectiveness/AgentToken" + query));
        Assert.Contains("model-20", first);
        var url = Regex.Match(first, "href=\"([^\"]*detailPage=2[^\"]*#details)\"", RegexOptions.IgnoreCase).Groups[1].Value;
        Assert.Contains("ProjectId=10", url, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MemberId=1", url, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Range=7", url, StringComparison.OrdinalIgnoreCase);
        var next = await client.GetStringAsync(url);
        Assert.Contains("model-0", next);
        Assert.Contains("/Tasks/Details/1", next);
        var daily = await client.GetStringAsync("/DailySummary/Index");
        Assert.Contains("/DailySummary/Generate", daily);
        Assert.Contains("/DailySummary/Write", daily);
        Assert.Contains("/DailySummary/Organize", daily);
    }
}
