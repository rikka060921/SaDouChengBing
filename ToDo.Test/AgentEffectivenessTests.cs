using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ToDo.Context;
using ToDo.Domain;
using ToDo.Domain.AI;
using ToDo.Domain.Options;
using ToDo.Entities;
using ToDo.Razor.Pages.Effectiveness;

namespace ToDo.Test;

public sealed class AgentEffectivenessTests
{
    [Fact]
    public async Task AllFiveRazorPages_RenderWithNoUsageAndNoProvider()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [], ApplicationName = typeof(AgentTokenModel).Assembly.FullName,
            EnvironmentName = "Development", ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(database));
        builder.Services.AddIdentity<ApplicationUser, IdentityRole<int>>().AddEntityFrameworkStores<ApplicationDbContext>();
        builder.Services.AddRazorPages().AddApplicationPart(typeof(AgentTokenModel).Assembly);
        await using var app = builder.Build();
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
            db.Project.Add(new Project { Id = 10, Name = "Project", LeaderUserId = 1, CreatedByUserId = 1 });
            await db.SaveChangesAsync();
        }
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (var name in new[] { "AgentPerformance", "AgentToken", "AgentOutput", "AgentStatus", "AgentPerformanceMetrics" })
        {
            var html = await client.GetStringAsync($"/Effectiveness/{name}?projectId=10&memberId=1&range=0");
            Assert.Contains("Token 与费用", html);
            Assert.DoesNotContain("字段缺失", html);
            Assert.Equal(System.Text.RegularExpressions.Regex.Matches(html, @"<div\b").Count,
                System.Text.RegularExpressions.Regex.Matches(html, "</div>").Count);
        }
    }

    [Fact]
    public async Task Usage_PreservesPolicyAndCountsOnlyReportedCacheSamples()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AI:ApiKey"] = "fixture", ["AI:ApiUrl"] = "https://fixture.invalid/chat/completions",
            ["AI:ModelName"] = "fixture", ["AI:InputPricePerMillion"] = "2", ["AI:OutputPricePerMillion"] = "4"
        }).Build();
        using var client = new HttpClient(new UsageHandler());
        var result = await new AIService(config, client).GetChatCompletionWithUsageAsync("test", new AIChatOptions());
        Assert.Equal(.0004m, result.EstimatedCost);
        config["AI:OutputPricePerMillion"] = null;
        using var unpricedClient = new HttpClient(new UsageHandler());
        var unpriced = await new AIService(config, unpricedClient).GetChatCompletionWithUsageAsync("test", new AIChatOptions());
        Assert.Null(unpriced.EstimatedCost);
        Assert.Equal(100, unpriced.InputTokens);
        var session = new AiSession { MetadataJson = """{"source":"task-assistance","purpose":"read"}""" };
        AgentUsageDetails.Record(session, result);
        AgentUsageDetails.Record(session, new AICompletionResult { InputTokens = 20, CachedInputTokens = 0 });
        AgentUsageDetails.Record(session, new AICompletionResult { InputTokens = 50 });
        Assert.True(AgentSessionExecutionPolicy.IsTaskAssistance(session));
        Assert.Equal(new AgentUsageDetails(120, 40, 2, 230, 1), AgentUsageDetails.Read(session.MetadataJson));
        session.MetadataJson = "{";
        AgentUsageDetails.Record(session, result);
        Assert.Equal("{", session.MetadataJson);
    }

    private sealed class UsageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"choices":[{"message":{"content":"ok"}}],"usage":{"prompt_tokens":100,"completion_tokens":50,
                    "prompt_tokens_details":{"cached_tokens":40},"first_token_ms":230}}
                    """, Encoding.UTF8, "application/json")
            });
    }

    [Fact]
    public async Task Pages_CountSessionOnce_IncludeFormalAndManualRuns_ExcludeForeignPrivateAndUnassigned()
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(db));
        services.AddIdentity<ApplicationUser, IdentityRole<int>>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        var context = provider.GetRequiredService<ApplicationDbContext>();
        var users = provider.GetRequiredService<UserManager<ApplicationUser>>();
        await context.Database.EnsureCreatedAsync();
        context.Users.AddRange(new ApplicationUser { Id = 1, UserName = "a", Role = UserRole.teamMember, Status = UserStatus.Active },
            new ApplicationUser { Id = 2, UserName = "b", Role = UserRole.teamMember, Status = UserStatus.Active });
        await context.SaveChangesAsync();
        context.Project.AddRange(new Project { Id = 10, Name = "可见", LeaderUserId = 1, CreatedByUserId = 1 },
            new Project { Id = 20, Name = "不可见", LeaderUserId = 2, CreatedByUserId = 2 });
        var agent = new AgentDefinition { AgentKey = "review", Name = "复核员", IsEnabled = true };
        context.AgentDefinitions.Add(agent);
        await context.SaveChangesAsync();
        var task = new ToDoTask { CreatorId = 1, Title = "核对", ProjectId = 10 };
        context.ToDoTasks.Add(task);
        var day = AppTime.Today.AddDays(-10);
        var measured = new AiSession { ProjectId = 10, UserId = 1, AgentKey = agent.AgentKey, StartedAt = day,
            InputTokens = 50, OutputTokens = 20, EstimatedCost = .123456m, DurationMilliseconds = 2000 };
        AgentUsageDetails.Record(measured, new AICompletionResult { FirstTokenMilliseconds = 320, InputTokens = 50, CachedInputTokens = 15 });
        context.AiSessions.AddRange(measured,
            new AiSession { ProjectId = 10, UserId = 1, AgentKey = agent.AgentKey, StartedAt = day },
            new AiSession { ProjectId = 20, UserId = 2, AgentKey = agent.AgentKey, StartedAt = day, InputTokens = 999 },
            new AiSession { UserId = 1, AgentKey = agent.AgentKey, StartedAt = day, InputTokens = 999 },
            new AiSession { ProjectId = 10, UserId = 1, AgentKey = agent.AgentKey, StartedAt = day, SessionKey = "assist:abc", InputTokens = 999 },
            new AiSession { ProjectId = 10, UserId = 1, AgentKey = agent.AgentKey, StartedAt = day, MetadataJson = """{"source":"task-assistance"}""", InputTokens = 999 },
            new AiSession { ProjectId = 10, UserId = 1, AgentKey = agent.AgentKey, StartedAt = day.AddDays(1), InputTokens = 999 });
        await context.SaveChangesAsync();
        foreach (var state in new[] { AgentRunJobStatus.Retrying, AgentRunJobStatus.Completed })
            context.AgentRunJobs.Add(new AgentRunJob { AiSessionId = measured.Id, AgentDefinitionId = agent.Id, ProjectId = 10,
                RequestedByUserId = 1, AttemptCount = 1, CreatedAt = day, StartedAt = day, Status = state });
        foreach (var state in new[] { AgentDeliveryAcceptanceStatus.Accepted, AgentDeliveryAcceptanceStatus.Superseded,
            AgentDeliveryAcceptanceStatus.PendingReview })
        {
            var work = new AgentWorkItem { ProjectId = 10, TaskId = task.Id, AgentDefinitionId = agent.Id, AiSessionId = measured.Id,
                RequestedByUserId = 1, IdempotencyKey = state.ToString(), Status = AgentWorkItemStatus.Completed, CreatedAt = day,
                StartedAt = day, CompletedAt = day.AddSeconds(10), AttemptCount = state == AgentDeliveryAcceptanceStatus.Accepted ? 2 : 1 };
            context.AgentDeliveryReceipts.Add(new AgentDeliveryReceipt { ProjectId = 10, TaskId = task.Id, AgentDefinitionId = agent.Id,
                AgentWorkItem = work, AiSessionId = measured.Id, CreatedAt = day, AcceptanceStatus = state, OutcomeSummary = "交付结果" });
        }
        await context.SaveChangesAsync();

        T Page<T>(T page) where T : AgentEffectivenessPageModel
        {
            page.PageContext = new PageContext { HttpContext = new DefaultHttpContext
                { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "test")) } };
            page.StartDate = page.EndDate = day;
            return page;
        }
        var tokens = Page(new AgentTokenModel(context, users));
        Assert.IsType<PageResult>(await tokens.OnGetAsync());
        Assert.Equal(70L, tokens.TotalTokens);
        Assert.Equal(.123456m, tokens.EstimatedCost);
        Assert.Equal(2, tokens.SessionCount);
        Assert.Equal(1, tokens.CostSamples);
        Assert.Equal(15L, tokens.Cached);
        Assert.Single(tokens.TrendDays);
        var status = Page(new AgentStatusModel(context, users) { ProjectId = 10, MemberId = 1 });
        Assert.IsType<PageResult>(await status.OnGetAsync());
        Assert.Equal(5, status.TotalExecutions);
        Assert.Equal(1, status.Recovered);
        Assert.Contains(status.RecentRuns, r => AgentStatusModel.StatusLabel(r) == "等待重试");
        var perf = Page(new AgentPerformanceMetricsModel(context, users));
        Assert.IsType<PageResult>(await perf.OnGetAsync());
        Assert.Equal(10d, perf.OutputRate);
        Assert.Equal(320d, perf.FirstTokenMs);
        Assert.Equal(20d, perf.RetryRate);
        var output = Page(new AgentOutputModel(context, users) { MemberId = 1 });
        Assert.IsType<PageResult>(await output.OnGetAsync());
        Assert.Equal(100d, output.AverageAcceptanceRate);
        Assert.Equal(12, output.Characters);
        Assert.Equal(1, output.OverdueCount);
        var overview = Page(new AgentPerformanceModel(context, users, Options.Create(new AgentAutomationOptions { MaxConcurrency = 30 })));
        Assert.IsType<PageResult>(await overview.OnGetAsync());
        Assert.Equal(16, overview.ConcurrencyLimit);
        Assert.Equal(5, overview.ExecutionCount);
        var empty = Page(new AgentTokenModel(context, users));
        empty.StartDate = empty.EndDate = day.AddDays(-1);
        await empty.OnGetAsync();
        Assert.Null(empty.EstimatedCost);
        Assert.Null(empty.TotalTokens);
    }

    [Fact]
    public async Task Conversation_ChargesIndependentHistoryAnalysisOnceWithoutIncreasingTurns()
    {
        await using var f = await Fixture.CreateAsync();
        var db = f.Context;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AI:ApiKey"] = "fixture", ["AI:ApiUrl"] = "https://fixture.invalid/chat/completions",
            ["AI:ModelName"] = "test", ["AI:InputPricePerMillion"] = "2", ["AI:OutputPricePerMillion"] = "4"
        }).Build();
        using var client = new HttpClient(new UsageHandler());
        var ai = new AIService(config, client);
        var catalog = new AgentToolCatalog();
        var service = new AgentExecutionService(new AgentRegistry(db, catalog), ai, new AiSessionService(db),
            new EventBusService(db), db, new AgentContextService(db, null!), catalog, null!);
        var first = await service.RunAsync("test", new string('a', 1300), 1, 10, allowBusinessTools: false);
        await service.ContinueAsync(first.Session.Id, "next", await db.Users.FirstAsync(), allowBusinessTools: false);
        db.ChangeTracker.Clear();
        var tokens = f.Page(new AgentTokenModel(db, f.Users));
        await tokens.OnGetAsync();
        Assert.Equal(450L, tokens.TotalTokens);
        Assert.Equal(.0012m, tokens.EstimatedCost);
        var usage = Assert.Single(tokens.CostDetails);
        Assert.Equal(1, Assert.Single(usage.Stages, x => x.Name == "上下文分析").Calls);
        Assert.Equal(2, Assert.Single(usage.Stages, x => x.Name == "执行").Calls);
        Assert.Equal(2, (await db.AiSessions.SingleAsync()).TurnCount);
    }

    [Fact]
    public async Task TaskStatus_ExclusiveBucketsAndDifferentDateCohorts()
    {
        await using var f = await Fixture.CreateAsync();
        var db = f.Context;
        var day = AppTime.Today;
        db.ToDoTasks.AddRange(
            new ToDoTask { ProjectId = 10, CreatorId = 1, Title = "跨期完工", CreatedAt = day.AddDays(-20),
                UpdatedAt = day.AddDays(-1), EndTime = day.AddDays(-2), Status = Entities.TaskStatus.Completed },
            new ToDoTask { ProjectId = 10, CreatorId = 1, Title = "逾期在手", CreatedAt = day.AddDays(-3),
                EndTime = day.AddDays(-1), Status = Entities.TaskStatus.InProgress },
            new ToDoTask { ProjectId = 10, CreatorId = 1, Title = "跨期在手", CreatedAt = day.AddDays(-50) },
            new ToDoTask { ProjectId = 20, CreatorId = 2, Title = "其他项目" });
        await db.SaveChangesAsync();
        var states = f.Page(new StatusModel(db, f.Users));
        await states.OnGetAsync();
        Assert.Equal(1, states.TotalTaskCount);
        Assert.Equal(100, states.Rows.Sum(r => r.Percent));
        Assert.Equal(1, Assert.Single(states.Rows, r => r.Status == "进行中").Count);
        var page = f.Page(new IndexModel(db, f.Users));
        await page.OnGetAsync();
        Assert.Equal(1, page.ActualCompletions.Sum());
        Assert.Equal(2, page.PlannedCompletions.Sum());
        Assert.Equal(2, page.CurrentLoad.Count);
        Assert.Equal(1, page.OverdueTasks);
        Assert.Equal(100d, Assert.Single(page.ProjectOverdueRates));
    }

    [Fact]
    public async Task Automation_SamplesTasksNotAttempts_SeparatesPendingMissingPricesAndHumanDecisions()
    {
        await using var f = await Fixture.CreateAsync();
        var db = f.Context;
        var today = AppTime.Today;
        var day = today.AddDays(-2);
        async Task<ToDoTask> NewTask(string title, bool complete = true)
        {
            var task = new ToDoTask { CreatorId = 1, ProjectId = 10, Title = title, AssigneeType = TaskAssigneeType.DigitalEmployee,
                AgentDefinitionId = 1, Status = complete ? Entities.TaskStatus.Completed : Entities.TaskStatus.PendingConfirmation };
            db.ToDoTasks.Add(task);
            await db.SaveChangesAsync();
            return task;
        }
        async Task<AgentWorkItem> Work(ToDoTask task, AgentDeliveryAcceptanceStatus review, decimal? cost,
            AgentWorkTriggerType trigger = AgentWorkTriggerType.TaskAssigned)
        {
            var session = new AiSession { AgentKey = "test", TaskId = task.Id, UserId = 1, ProjectId = 10, StartedAt = day };
            AgentUsageDetails.RecordCall(session, new AICompletionResult { ModelName = "model", EstimatedCost = cost }, "执行", 10);
            db.AiSessions.Add(session);
            await db.SaveChangesAsync();
            var work = new AgentWorkItem { TaskId = task.Id, ProjectId = 10, AgentDefinitionId = 1, RequestedByUserId = 1,
                AiSessionId = session.Id, CreatedAt = day, Status = AgentWorkItemStatus.Completed, TriggerType = trigger,
                IdempotencyKey = Guid.NewGuid().ToString() };
            db.AgentDeliveryReceipts.Add(new AgentDeliveryReceipt { AgentWorkItem = work, ProjectId = 10, TaskId = task.Id,
                AgentDefinitionId = 1, AiSessionId = session.Id, AcceptanceStatus = review, CreatedAt = day });
            await db.SaveChangesAsync();
            return work;
        }

        var automatic = await NewTask("自动完成");
        var first = await Work(automatic, AgentDeliveryAcceptanceStatus.AutomaticallyAccepted, .2m);
        first.PlanningSessionId = first.AiSessionId; // 同一个会话不能计两次费用
        var reworked = await NewTask("打回再交");
        await Work(reworked, AgentDeliveryAcceptanceStatus.Rejected, .3m);
        await Work(reworked, AgentDeliveryAcceptanceStatus.Accepted, .5m, AgentWorkTriggerType.TaskReviewRejected);
        await Work(await NewTask("无计价"), AgentDeliveryAcceptanceStatus.AutomaticallyAccepted, null);
        await Work(await NewTask("待复核", false), AgentDeliveryAcceptanceStatus.PendingReview, .6m);
        var result = await AgentAutomationMetrics.LoadAsync(db, [10], 1, day, today, default);
        Assert.Equal(4, result.Tasks);
        Assert.Equal(3, result.Successful);
        Assert.Equal(2, result.Priced);
        Assert.Equal(.5m, result.CostPerSuccess);
        Assert.Equal(50d, result.AutomaticRate);
        Assert.Equal(25d, result.HumanRate);
        Assert.Equal(66.7d, result.FirstPassRate);
        Assert.Equal(.5d, result.AverageInterventions);
        Assert.Equal(0, (await AgentAutomationMetrics.LoadAsync(db, [20], null, null, null, default)).Tasks);
        Assert.Equal(0, (await AgentAutomationMetrics.LoadAsync(db, [10], 2, null, null, default)).Tasks);
        Assert.Equal(0, (await AgentAutomationMetrics.LoadAsync(db, [10], 1, today, null, default)).Tasks);
        var output = f.Page(new AgentOutputModel(db, f.Users));
        await output.OnGetAsync();
        Assert.True(Assert.Single(output.PendingRows).CanReview);
    }

    [Fact]
    public async Task Members_VisibleMeetingsAreDeduplicatedAndScopedToEachParticipant()
    {
        await using var f = await Fixture.CreateAsync();
        var db = f.Context;
        db.ProjectUsers.Add(new ProjectUser { ProjectId = 20, UserId = 1, ProjectRole = (int)ProjectRole.Member });
        db.Project.Add(new Project { Id = 30, Name = "保密", CreatedByUserId = 2, LeaderUserId = 2, IsEncrypted = '2' });
        await db.SaveChangesAsync();
        db.ProjectUsers.Add(new ProjectUser { ProjectId = 30, UserId = 1, ProjectRole = (int)ProjectRole.Member });
        foreach (var (project, record) in new[] { (10, "A"), (10, "A"), (20, "B"), (30, "C") })
            db.MeetingMinutes.Add(new MeetingMinutes
            {
                MeetingTitle = record, ProjectId = project, CreatorId = 1, MeetingDate = AppTime.Today,
                TencentRecordFileIds = record, TranscriptText = "参会人：member、owner\nowner：确认交付。"
            });
        db.ToDoTasks.Add(new ToDoTask { Title = "跨期任务", CreatorId = 2, AssigneeId = 2,
            AssigneeType = TaskAssigneeType.Human, ProjectId = 20, CreatedAt = AppTime.Today.AddMonths(-1),
            UpdatedAt = AppTime.Now, Status = Entities.TaskStatus.Completed });
        await db.SaveChangesAsync();
        var page = f.Page(new MembersModel(db, f.Users));
        await page.OnGetAsync();
        Assert.Equal(2, page.MeetingCount);
        var owner = Assert.Single(page.AllRows, row => row.MemberId == 2);
        Assert.Equal(1, owner.MeetingsTotal);
        Assert.Equal(1, owner.MeetingsAttended);
        Assert.Equal(1, owner.ClosedTasks);
    }

    private sealed class Fixture(SqliteConnection db, ServiceProvider services) : IAsyncDisposable
    {
        public ApplicationDbContext Context => services.GetRequiredService<ApplicationDbContext>();
        public UserManager<ApplicationUser> Users => services.GetRequiredService<UserManager<ApplicationUser>>();
        public static async Task<Fixture> CreateAsync()
        {
            var db = new SqliteConnection("Data Source=:memory:");
            await db.OpenAsync();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(db));
            services.AddIdentity<ApplicationUser, IdentityRole<int>>().AddEntityFrameworkStores<ApplicationDbContext>();
            var f = new Fixture(db, services.BuildServiceProvider());
            await f.Context.Database.EnsureCreatedAsync();
            f.Context.Users.AddRange(
                new ApplicationUser { Id = 1, UserName = "member", Role = UserRole.teamMember, Status = UserStatus.Active },
                new ApplicationUser { Id = 2, UserName = "owner", Role = UserRole.teamMember, Status = UserStatus.Active });
            await f.Context.SaveChangesAsync();
            f.Context.Project.AddRange(new Project { Id = 10, Name = "可见", CreatedByUserId = 1, LeaderUserId = 1 },
                new Project { Id = 20, Name = "不可见", CreatedByUserId = 2, LeaderUserId = 2 });
            f.Context.AgentDefinitions.Add(new AgentDefinition { Id = 1, Name = "测试员工", AgentKey = "test", IsEnabled = true,
                Version = 1, MaxTurns = 8, SystemPrompt = "Respond to test", ContextSourcesJson = "[]", ModelName = "test" });
            await f.Context.SaveChangesAsync();
            return f;
        }

        public T Page<T>(T page) where T : EffectivenessPageModel
        {
            page.PageContext = new PageContext { HttpContext = new DefaultHttpContext
                { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "test")) } };
            page.Range = 7;
            return page;
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            await db.DisposeAsync();
        }
    }
}
