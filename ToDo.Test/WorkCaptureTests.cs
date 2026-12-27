using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Entities;
using ToDo.Razor;
using static ToDo.Test.WorkflowPageTests;
using Status = ToDo.Entities.TaskStatus;

namespace ToDo.Test;

public sealed class WorkCaptureTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Push_RequiresSignatureRepositoryAndBranch_DeduplicatesAndMapsOnlyExplicitMembers(bool gitea)
    {
        await using var f = await ProjectDocumentWorkflowTests.Fixture.CreateAsync();
        var db = f.Context;
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        const string prefix = "GitIntake:Projects:10:";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [prefix+"Repository"] = "group/demo", [prefix+"Branch"] = "main", [prefix+"Secret"] = secret,
            [prefix+"Authors:0:Login"] = "developer", [prefix+"Authors:0:User"] = "admin",
            [prefix+"Authors:1:Login"] = "external", [prefix+"Authors:1:User"] = "other"
        }).Build();
        async Task<int?> Push(string branch = "main", string repo = "group/demo", bool invalid = false, int count = 2)
        {
            var request = new DefaultHttpContext().Request;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                repository = new { full_name = repo }, @ref = "refs/heads/" + branch, size = count,
                commits = new[] { "developer", "external" }.Select((username, i) => new
                {
                    id = new string(i == 0 ? 'a' : 'b', 40), author = new { username },
                    timestamp = AppTime.Today.ToString("yyyy-MM-dd") + "T10:30:00+08:00",
                    message = i == 0 ? "fix: 修复 #1\n正文不能保存" : "隐藏邮箱 a@example.com"
                })
            });
            request.ContentType = "application/json";
            request.Body = new MemoryStream(bytes);
            var signature = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), bytes));
            if (invalid) signature = new string('1', 64);
            request.Headers[gitea ? "X-Gitea-Signature" : "X-Hub-Signature-256"] = gitea ? signature : "sha256=" + signature;
            request.Headers[gitea ? "X-Gitea-Event" : "X-GitHub-Event"] = "push";
            return ((IStatusCodeHttpResult)await GitPushEndpoint.ReceiveAsync(10, request, config, db, default)).StatusCode;
        }
        Assert.Equal(401, await Push(invalid: true));
        Assert.Equal(400, await Push(repo: "other/repo"));
        Assert.Equal(204, await Push("other"));
        Assert.Equal(400, await Push(count: 3));
        Assert.Empty(db.ProjectGitCommits);
        Assert.Equal(200, await Push());
        Assert.Equal(200, await Push());
        var commits = await db.ProjectGitCommits.OrderBy(c => c.Sha).ToListAsync();
        Assert.Equal(2, commits.Count);
        Assert.Equal("fix: 修复 #1", commits[0].Subject);
        Assert.Equal(1, commits[0].MappedUserId);
        Assert.Equal(AppTime.Today.AddHours(10.5), commits[0].CommittedAt);
        Assert.Null(commits[1].MappedUserId);
        Assert.DoesNotContain("@", commits[1].Subject);
        db.PersonalWorkNotes.AddRange(
            new() { Id = "own", UserId = 1, ProjectId = 10, Content = "自己速记" },
            new() { Id = "past", UserId = 1, ProjectId = 10, Content = "昨天", CreatedAt = AppTime.Today.AddDays(-1) },
            new() { Id = "other", UserId = 2, ProjectId = 10, Content = "他人速记" });
        await db.SaveChangesAsync();
        var draft = (await DailyProjectDraft.LoadAsync(db, 1, AppTime.Today, default)).Single(d => d.ProjectId == 10);
        Assert.Contains("自己速记", draft.InitialText);
        Assert.Contains("Git aaaaaaaa", draft.InitialText);
        Assert.DoesNotContain("他人速记", draft.InitialText);
        Assert.DoesNotContain("昨天", draft.InitialText);
        Assert.DoesNotContain("bbbbbbbb", draft.InitialText);
        Assert.Empty(db.DailyReportSupplements);
        Assert.Empty(db.ToDoTasks);
        var workbench = new TeamWorkbenchService(db);
        var actor = await db.Users.SingleAsync(u => u.Id == 1);
        Assert.True(await workbench.HasDraftInputsAsync(actor, AppTime.Today));
        db.DailyReportSupplements.Add(new DailyReportSupplement { UserId = 1, ProjectId = 10,
            ReportDate = AppTime.Today, Content = "我的人工版", Revision = 1, CreatedAt = AppTime.Now.AddMinutes(1) });
        await db.SaveChangesAsync();
        Assert.False(await workbench.HasDraftInputsAsync(actor, AppTime.Today));
        var saved = Assert.Single(await DailyProjectDraft.LoadAsync(db, 1, AppTime.Today, default));
        Assert.Equal("我的人工版", saved.InitialText);
        Assert.Contains("自己速记", saved.Records);
        (await db.Project.SingleAsync(p => p.Id == 10)).Status = ProjectStatus.Archived;
        await db.SaveChangesAsync();
        Assert.Equal(404, await Push());
        Assert.Empty(await DailyProjectDraft.LoadAsync(db, 1, AppTime.Today, default));
    }

    [Fact]
    public void WorkPlan_ConfirmedVisibleCurrentAndUniqueOnly()
    {
        MeetingActionItem Item(int id, int projectId = 10, bool confirmed = true, Status status = Status.InProgress) =>
            new() { ProjectId = projectId, IsConfirmed = confirmed, MatchedTaskId = id,
                MatchedTask = new() { Id = id, CreatorId = 1, ProjectId = projectId, Title = $"当前标题 {id}", AssigneeId = 1, Status = status } };
        var cross = Item(3);
        cross.MatchedTask!.ProjectId = 20;
        var missing = Item(4);
        missing.MatchedTask!.AssigneeId = null;
        var rows = MeetingAssignment.Build([Item(1), Item(1), Item(2,20), cross, missing, Item(5,confirmed:false),
            Item(6,status:Status.Cancelled), Item(7,status:Status.Completed)],10,[10],1);
        Assert.Equal(new[] {1,7,4}, rows.Select(r => r.TaskId));
        Assert.True(rows[0].Mine);
        Assert.True(rows[1].Finished);
        Assert.False(rows[1].Missing);
        Assert.True(rows[2].Unassigned);
    }

    [Fact]
    public async Task Capture_RealFormsPrivateUnlessExplicit_MismatchedProjectAndReplayCannotWrite()
    {
        await using var app = await StartAsync();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var task = await db.ToDoTasks.SingleAsync(t => t.Id == 1);
        task.AssigneeId = 1;
        await db.SaveChangesAsync();
        var key = $"1:{task.ConcurrencyVersion}";
        db.ChangeTracker.Clear();
        const string page = "/DailySummary/Capture";
        const string csrf = "__RequestVerificationToken";
        var html = await client.GetStringAsync(page + "?projectId=10");
        Assert.Contains("Deliver-A", html);
        async Task<HttpStatusCode> Post(string project, string choice = "")
        {
            var response = await client.PostAsync(page, new FormUrlEncodedContent(new Dictionary<string,string>
            {
                [csrf] = Input(html, csrf), ["Submission"] = Input(html, "Submission"),
                ["ProjectId"] = project, ["TaskChoice"] = choice, ["Note"] = choice == "" ? "private" : "public"
            }));
            return response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.Redirect, await Post("10"));
        Assert.NotEqual(HttpStatusCode.Redirect, await Post("10"));
        Assert.Single(db.PersonalWorkNotes);
        Assert.Empty(db.TaskComments);
        Assert.Empty(db.DailyReportSupplements);
        html = await client.GetStringAsync(page);
        Assert.NotEqual(HttpStatusCode.Redirect, await Post("20", key));
        Assert.Empty(db.TaskComments);
        Assert.Equal(HttpStatusCode.Redirect, await Post("10", key));
        Assert.Contains("public", db.TaskComments.Single().Content);
        Assert.Equal(Status.InProgress, db.ToDoTasks.Single(t => t.Id == 1).Status);
        Assert.Single(db.PersonalWorkNotes);
        Assert.Empty(db.UserNotifications);
    }

    [Fact]
    public async Task Gaps_ScopedToManagedProjectAndPreselected_WithoutSideEffects()
    {
        await using var app = await StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var attention = await new TeamWorkbenchService(db).ManagedAttentionAsync(1, AppTime.Now);
        Assert.Equal(1, attention.Single(a => a.ProjectId == 10).Unplanned);
        var html = await client.GetStringAsync("/Projects/Intake?projectId=10&gaps=true");
        Assert.Matches("<input[^>]*value=\"t:1\"[^>]*checked", html);
        Assert.DoesNotContain("Deliver-B", html);
        Assert.Empty(db.ChangeLogs);
    }

    [Fact]
    public void TaskMentions_DoNotConfusePrefixesAndAmbiguousCommits()
    {
        Assert.Equal(new[] { 12, 125 }, IntakeParser.TaskMentions("修复：#12和 #125，忽略 #12abc"));
        Assert.Null(IntakeParser.Git("开发记录", "abc1234", "调整 #1 和 #2").TaskId);
    }
}
