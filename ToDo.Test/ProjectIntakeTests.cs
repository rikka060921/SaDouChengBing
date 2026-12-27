using System.Net;
using System.Reflection;
using DocumentFormat.OpenXml.Packaging;
using S = DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Domain.AI;
using ToDo.Entities;
using static ToDo.Test.WorkflowPageTests;
using Status = ToDo.Entities.TaskStatus;

namespace ToDo.Test;

public sealed class ProjectIntakeTests
{
    private const string Page = "/Projects/Intake?projectId=10";
    private const string Csrf = "__RequestVerificationToken";

    [Fact]
    public async Task Forms_PreviewThenReviewThenApply_BindsProjectRejectsReplayPreservesExistingText()
    {
        await using var app = await StartAsync();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var start = await client.GetStringAsync(Page);
        Assert.Contains("Deliver-A", start);
        Assert.DoesNotContain("Deliver-B", start);
        var date = AppTime.Today.AddDays(5).ToString("yyyy-MM-dd");
        var preview = await client.PostAsync(Page + "&handler=Preview", new MultipartFormDataContent
        {
            { new StringContent(Input(start, Csrf)), Csrf },
            { new StringContent("t:1"), "Selected" },
            { new StringContent($"Try new|member|{date}|高"), "Uploads", "work.txt" }
        });
        var edit = await preview.Content.ReadAsStringAsync();
        Assert.Contains("Try new", edit);
        Assert.Contains("Rows[1].Title", edit);
        Assert.DoesNotContain("checked=\"checked\"", edit);
        Assert.Equal(2, await db.ToDoTasks.CountAsync());
        var confirm = await client.PostAsync(Page + "&handler=Review", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            [Csrf] = Input(edit, Csrf), ["Token"] = Input(edit, "Token"),
            ["Rows[0].Index"] = "0", ["Rows[0].Selected"] = "true", ["Rows[0].Date"] = date,
            ["Rows[0].OwnerId"] = "1", ["Rows[0].Title"] = "no rename", ["Rows[0].Description"] = "no overwrite",
            ["Rows[1].Index"] = "1", ["Rows[1].Selected"] = "true", ["Rows[1].Title"] = "Try new",
            ["Rows[1].Priority"] = "0", ["Rows[1].OwnerId"] = "1"
        }));
        var html = await confirm.Content.ReadAsStringAsync();
        Assert.Contains("handler=Apply", html);
        Assert.Empty(db.ChangeLogs);
        FormUrlEncodedContent Submit() => new(new Dictionary<string, string>
            { [Csrf] = Input(html, Csrf), ["Token"] = Input(html, "Token"), ["Rows[0].Title"] = "tampered" });
        Assert.Contains("handler=Revise", html);
        var revise = await client.PostAsync(Page + "&handler=Revise", Submit());
        var revised = await revise.Content.ReadAsStringAsync();
        Assert.Contains("handler=Review", revised);
        Assert.Equal("Try new", Input(revised, "Rows[1].Title"));
        Assert.Equal(date, Input(revised, "Rows[0].Date"));
        Assert.NotEqual(HttpStatusCode.Redirect, (await client.PostAsync("/Projects/Intake?projectId=20&handler=Apply", Submit())).StatusCode);
        Assert.Empty(db.ChangeLogs);
        var applied = await client.PostAsync(Page + "&handler=Apply", Submit());
        Assert.True(applied.StatusCode == HttpStatusCode.Redirect, WebUtility.HtmlDecode(await applied.Content.ReadAsStringAsync()));
        var again = await client.PostAsync(Page + "&handler=Apply", Submit());
        Assert.NotEqual(HttpStatusCode.Redirect, again.StatusCode);
        var existing = await db.ToDoTasks.SingleAsync(t => t.Id == 1);
        Assert.Equal("Deliver-A", existing.Title);
        Assert.NotEqual("no overwrite", existing.Description);
        Assert.Equal(1, existing.AssigneeId);
        Assert.Equal(date + " 18:00", existing.EndTime?.ToString("yyyy-MM-dd HH:mm"));
        Assert.Equal(TaskPriority.High, (await db.ToDoTasks.SingleAsync(t => t.Title == "Try new")).Priority);
        Assert.Equal(3, await db.ToDoTasks.CountAsync());
        Assert.Equal(2, await db.ChangeLogs.CountAsync(l => l.ProjectId == 10 && l.TaskId != null));
        Assert.Empty(db.AgentWorkItems);
    }

    [Fact]
    public async Task SparseExcel_PreviewPreservesEmptyOwnerAndDate1904()
    {
        using var stream = new MemoryStream();
        using (var book = SpreadsheetDocument.Create(stream, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook))
        {
            var part = book.AddWorkbookPart();
            var sheet = part.AddNewPart<WorksheetPart>();
            sheet.Worksheet = new S.Worksheet(new S.SheetData(new S.Row(
                new S.Cell { CellReference = "A2", DataType = S.CellValues.String, CellValue = new S.CellValue("Review roadmap") },
                new S.Cell { CellReference = "C2", CellValue = new S.CellValue("50000") })));
            part.Workbook = new S.Workbook(new S.WorkbookProperties { Date1904 = true },
                new S.Sheets(new S.Sheet { Name = "Plan", SheetId = 1, Id = part.GetIdOfPart(sheet) }));
        }
        await using var app = await StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var page = await client.GetStringAsync(Page);
        var preview = await client.PostAsync(Page + "&handler=Preview", new MultipartFormDataContent
        {
            { new StringContent(Input(page, Csrf)), Csrf },
            { new ByteArrayContent(stream.ToArray()), "Uploads", "work.xlsx" }
        });
        var edit = await preview.Content.ReadAsStringAsync();
        Assert.Equal("Review roadmap", Input(edit, "Rows[0].Title"));
        Assert.Equal(DateTime.FromOADate(51462).ToString("yyyy-MM-dd"), Input(edit, "Rows[0].Date"));
    }

    [Fact]
    public async Task Sqlite_MixedChanges_MergeReferences_LogsAndVersionWithoutChangingState()
    {
        await using var f = await ProjectDocumentWorkflowTests.Fixture.CreateAsync();
        var db = f.Context;
        db.ToDoTasks.Add(new ToDoTask { Id = 7, CreatorId = 1, Title = "测试页面", ProjectId = 10, Progress = 35,
            Status = Status.InProgress, Description = "原说明" });
        await db.SaveChangesAsync();
        var service = new ProjectIntake(db);
        var scope = await service.LoadAsync(10, 1, default);
        var plan = IntakePlanner.Preview(scope, [
            new("会议", "测试页面", "admin"),
            IntakeParser.Git("Git", "abcd123", "feat: 页面 #7"),
            IntakeParser.Git("Git", "cdef456", "fix: 页面 #7"),
            new("档案", "补充文档", History: true, Reference: "历史任务 3")
        ]);
        var edits = plan.Drafts.Select(IntakeEdit.From).ToList();
        foreach (var row in edits) row.Selected = true;
        var changes = IntakePlanner.Review(scope, plan, edits);
        Assert.Equal(2, changes.Count);
        var batch = Guid.NewGuid();
        Assert.Equal(new IntakeResult(1, 1, 3), await service.ApplyAsync(10, 1, batch, changes, default));
        db.ChangeTracker.Clear();
        var task = await db.ToDoTasks.SingleAsync(t => t.Id == 7);
        Assert.Equal(Status.InProgress, task.Status);
        Assert.Equal(35, task.Progress);
        Assert.Equal(2, task.ConcurrencyVersion);
        Assert.Equal("原说明", task.Description);
        Assert.Equal(1, task.AssigneeId);
        Assert.Equal(3, db.TaskComments.Count());
        Assert.Equal(2, db.ChangeLogs.Count(l => l.TaskId != null));
        Assert.Single(db.TaskSplitSubmissions);
        await Assert.ThrowsAsync<IntakeValidationException>(() => service.ApplyAsync(10, 1, batch, changes, default));
        Assert.Empty(db.AgentWorkItems);
    }

    [Theory]
    [InlineData("archived")]
    [InlineData("revoked")]
    [InlineData("foreign-owner")]
    [InlineData("foreign-group")]
    [InlineData("stale")]
    [InlineData("duplicate")]
    [InlineData("other-project")]
    [InlineData("old-date")]
    public async Task Sqlite_RechecksAtConfirmation_AllOrNothing(string scenario)
    {
        await using var f = await ProjectDocumentWorkflowTests.Fixture.CreateAsync();
        var db = f.Context;
        db.ProjectUsers.Add(new ProjectUser { UserId = 2, ProjectId = 10, ProjectRole = (int)ProjectRole.Admin });
        db.ToDoTasks.AddRange(new ToDoTask { CreatorId = 1, ProjectId = 10, Id = 1, Title = "Old" },
            new ToDoTask { CreatorId = 1, ProjectId = 11, Id = 2, Title = "Other" });
        await db.SaveChangesAsync();
        var service = new ProjectIntake(db);
        var scope = await service.LoadAsync(10, 2, default);
        var original = scope.Tasks.Single();
        var values = IntakeValues.Of(original) with { Priority = TaskPriority.High };
        switch (scenario)
        {
            case "archived": (await db.Project.FindAsync(10))!.Status = ProjectStatus.Archived; break;
            case "revoked": (await db.ProjectUsers.SingleAsync()).ProjectRole = (int)ProjectRole.Member; break;
            case "foreign-owner": values = values with { OwnerId = 99 }; break;
            case "foreign-group": values = values with { GroupId = 99 }; break;
            case "old-date": values = values with { Due = AppTime.Today.AddDays(-1) }; break;
            case "stale": (await db.ToDoTasks.FindAsync(1))!.Description = "最新"; break;
            case "duplicate": db.ToDoTasks.Add(new ToDoTask { ProjectId = 10, CreatorId = 1, Title = "Ｎew" }); break;
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = db.ToDoTasks.Count();
        var error = await Record.ExceptionAsync(() => service.ApplyAsync(10, 2, Guid.NewGuid(), [
            new(null, 0, "New", "", values, "输入", []),
            new(scenario == "other-project" ? 2 : 1, original.Version, "Old", "", values, "输入", [])
        ], default));
        if (scenario is "archived" or "revoked") Assert.IsType<UnauthorizedAccessException>(error);
        else Assert.IsType<IntakeValidationException>(error);
        Assert.Equal(before, db.ToDoTasks.Count());
        Assert.Empty(db.ChangeLogs);
        Assert.Empty(db.TaskSplitSubmissions);
    }

    [Fact]
    public void Parser_CsvTabsOldDatesAndSimilarTitles()
    {
        var scope = new IntakeScope(10, "A", [new(1,"同名","member"), new(2,"同名","member2")], new() { [1] = "前端" },
            [new(7,"修改日报页面",1,Status.InProgress,true,1,null,TaskPriority.Medium,null,null),
             new(8,"已处理事项",1,Status.Completed,false,null,null,TaskPriority.Low,null,null)]);
        var seeds = IntakeParser.Lines(new("tasks.csv", """
            标题,负责人,截止日期,优先级,分组,说明
            "测试,首页",member,2020-01-01,高,前端,描述
            修改日报页面,member2
            修改 日报页面
            修改日报页面排版,同名
            已处理事项
            - [x] 不要处理
            """)).Concat(IntakeParser.Lines(new("表格","文档\t\t\t低"))).ToList();
        var plan = IntakePlanner.Preview(scope, seeds);
        Assert.Equal(2, plan.Skipped.Count);
        Assert.Equal("测试,首页", plan.Drafts[0].Seed.Title);
        Assert.Null(plan.Drafts[0].Values.Due);
        Assert.Equal(1, plan.Drafts[0].Values.GroupId);
        Assert.Equal(1, plan.Drafts[1].Values.OwnerId);
        Assert.True(plan.Drafts[2].Similar);
        Assert.Null(plan.Drafts[2].Values.OwnerId);
        Assert.Equal(TaskPriority.Low, plan.Drafts[3].Values.Priority);
    }

    public class FakeAi : DispatchProxy
    {
        public string Output = "";
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Assert.Equal(nameof(IAIService.GetChatCompletionWithUsageAsync), method!.Name);
            Assert.Empty(((AIChatOptions)args![1]!).Tools);
            return Task.FromResult(new AICompletionResult { Content = Output });
        }
    }

    [Fact]
    public async Task Ai_RequiresSourceAndDropsUnsupportedOwnerDate()
    {
        var ai = DispatchProxy.Create<IAIService, FakeAi>();
        var fake = (FakeAi)ai;
        fake.Output = """[{"source":1,"title":"测试","quote":"测试页面","owner":"无关人员","date":"2030-12-01"}]""";
        var seeds = await IntakeParser.ExtractAsync([new("来源1","今天测试页面")], ai, default);
        Assert.Equal("", seeds.Single().Owner);
        Assert.Equal("", seeds.Single().Date);
        await Assert.ThrowsAsync<IntakeValidationException>(() => IntakeParser.ExtractAsync([new("来源1","没有对应依据")], ai, default));
    }
}
