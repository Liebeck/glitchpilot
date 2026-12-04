using System.Text.Json;
using GlitchPilot.Core.Models;
using GlitchPilot.Core.Pipelines;
using GlitchPilot.Core.Rendering;
using GlitchPilot.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GlitchPilot.Core.Tests;

[Collection("env")]
public class UsageTrackingTests : IDisposable
{
    private static readonly string[] s_vars =
        ["PROJECTS", "MERGE_DUPLICATES_ENABLED", "DUPLICATE_SCAN_ENABLED", "REPORT_MAX_DELAY_MINUTES",
         "GITHUB_TOKEN", "GITHUB_BILLING_USER"];

    private readonly Dictionary<string, string?> _saved = s_vars.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    public UsageTrackingTests()
    {
        Environment.SetEnvironmentVariable("PROJECTS",
            """[{"slug":"app","targetEnvironment":"Production","gitHubOwner":"org","gitHubRepo":"repo"}]""");
        Environment.SetEnvironmentVariable("MERGE_DUPLICATES_ENABLED", "false");
        Environment.SetEnvironmentVariable("DUPLICATE_SCAN_ENABLED", null);
        Environment.SetEnvironmentVariable("REPORT_MAX_DELAY_MINUTES", null);
    }

    public void Dispose()
    {
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
    }

    private sealed record Setup(TriagePipeline Triage, ReportPipeline Report, FakeRunStore Store,
        FakeCopilot Copilot, FakeMailer Mailer, FakeFiler Filer);

    private static Setup Build(bool storageEnabled, Func<DateTimeOffset>? now = null, params (string Id, string Title)[] errors)
    {
        var candidates = errors.Select(e => new TriageCandidate
        {
            ErrorId = e.Id, ErrorTitle = e.Title, Occurrences = 1,
            GlitchTipLink = $"https://glitchtip.example/issues/{e.Id}",
        }).ToList();

        var store = new FakeRunStore { IsEnabled = storageEnabled };
        var copilot = new FakeCopilot();
        var mailer = new FakeMailer();
        var filer = new FakeFiler();
        var report = new ReportPipeline(store, copilot, mailer, NullLogger<ReportPipeline>.Instance,
            now ?? (() => DateTimeOffset.UtcNow));
        var triage = new TriagePipeline(new FakeGlitchTip(candidates), new FakeClassifier(), filer,
            new DuplicateDetector(new FakeChat(), NullLogger<DuplicateDetector>.Instance),
            store, report, NullLogger<TriagePipeline>.Instance);
        return new Setup(triage, report, store, copilot, mailer, filer);
    }

    // ── Triage without storage: immediate email ────────────

    [Fact]
    public async Task WithoutStorage_EmailIsSentImmediately_WithoutUsageSection()
    {
        var s = Build(storageEnabled: false, now: null, ("1", "NRE"), ("2", "noise"));

        await s.Triage.RunAsync();

        var (_, body) = Assert.Single(s.Mailer.Sent);
        Assert.DoesNotContain(TriageReportRenderer.UsagePlaceholder, body);
        Assert.DoesNotContain("Usage &amp; cost", body);
    }

    // ── Triage with storage: email waits for Copilot ───────

    [Fact]
    public async Task WithStorage_EmailWaitsForCopilot_ThenReportsUsage()
    {
        var s = Build(storageEnabled: true, now: null, ("1", "NRE"), ("2", "Timeout"), ("3", "noise"));

        await s.Triage.RunAsync();

        Assert.Empty(s.Mailer.Sent);
        var run = Assert.Single(s.Store.Pending.Values);
        var project = Assert.Single(run.Projects);
        Assert.Equal([100, 101], project.Issues.Select(i => i.Number));
        Assert.Single(run.Emails!);

        // One session still running → still waiting
        s.Copilot.Issues[100] = FakeCopilot.Completed(200, 30);
        s.Copilot.Issues[101] = new CopilotIssueUsage { Status = "running" };
        await s.Report.RunAsync();
        Assert.Empty(s.Mailer.Sent);

        // All done → email with usage, final record stored
        s.Copilot.Issues[101] = FakeCopilot.Completed(201, 5, 5);
        s.Copilot.Billing = new CopilotBillingDay
        {
            Source = "ai_credit",
            Items =
            [
                new BillingUsageItem { Product = "copilot", Sku = "cloud agent AI credits", UnitType = "credits", GrossQuantity = 400, GrossAmount = 4m, NetAmount = 1m },
                new BillingUsageItem { Product = "copilot", Sku = "chat AI credits", Model = "gpt-5", GrossQuantity = 100, GrossAmount = 1m },
            ],
        };
        await s.Report.RunAsync();

        var (subject, body) = Assert.Single(s.Mailer.Sent);
        Assert.Contains("2 issues need attention", subject);
        Assert.Contains("Usage &amp; cost", body);
        Assert.Contains("PR #200", body);
        Assert.Contains("cloud agent $4.00", body);
        Assert.DoesNotContain(TriageReportRenderer.UsagePlaceholder, body);

        Assert.Empty(s.Store.Pending);
        var done = Assert.Single(s.Store.Completed);
        Assert.NotNull(done.ReportedAt);
        var issues = done.Projects[0].Issues;
        // 30 of 40 minutes → 75 % of the day's agent cost
        Assert.Equal(3m, issues[0].Copilot!.EstimatedGrossUsd);
        Assert.Equal(300m, issues[0].Copilot!.EstimatedAiCredits);
        Assert.Equal(1m, issues[1].Copilot!.EstimatedGrossUsd);
        var day = DateOnly.FromDateTime(done.FiledAt.UtcDateTime);
        Assert.Equal([day, day, day.AddDays(-1)], s.Copilot.BillingDays);
        // Nothing was used before the run → the whole day counts as "during this run"
        Assert.Equal("run", done.CostBasis);
        Assert.Contains("during this run", body);
    }

    [Fact]
    public async Task WithStorage_CostIsBasedOnUsageDuringTheRun()
    {
        var s = Build(storageEnabled: true, now: null, ("1", "NRE"));
        // Earlier that day: 100 agent credits ($1) and some chat
        s.Copilot.Billing = Day(Agent(100, 1m), Chat(50, 0.5m));

        await s.Triage.RunAsync();
        var pending = Assert.Single(s.Store.Pending.Values);
        Assert.Equal(1m, pending.BillingAtStart!.AgentGrossUsd);

        // After the session: 400 agent credits ($4) for the day → 300 credits ($3) during the run
        s.Copilot.Issues[100] = FakeCopilot.Completed(200, 20);
        s.Copilot.Billing = Day(Agent(400, 4m), Chat(50, 0.5m));
        await s.Report.RunAsync();

        var done = Assert.Single(s.Store.Completed);
        Assert.Equal("run", done.CostBasis);
        var during = done.BillingDuringRun!;
        Assert.Equal(3m, during.AgentGrossUsd);
        Assert.Equal(0m, during.CopilotGrossUsd - during.AgentGrossUsd); // chat unchanged → not part of the run
        Assert.Equal(3m, done.Projects[0].Issues[0].Copilot!.EstimatedGrossUsd);
        Assert.Equal(300m, done.Projects[0].Issues[0].Copilot!.EstimatedAiCredits);

        var (_, body) = Assert.Single(s.Mailer.Sent);
        Assert.Contains("GitHub Copilot during this run", body);
        Assert.Contains("cloud agent $3.00", body);
        Assert.Contains("cloud agent $4.00", body); // the day total is still shown
    }

    // ── Cost tracking fails soft ───────────────────────────

    [Fact]
    public async Task CostTrackingFailing_StillSendsEmail_WithNotAvailable()
    {
        var s = Build(storageEnabled: true, now: null, ("1", "NRE"));
        s.Copilot.Throw = true;

        await s.Triage.RunAsync();                 // billing snapshot at the start throws
        var pending = Assert.Single(s.Store.Pending.Values);
        Assert.Null(pending.BillingAtStart);
        Assert.Empty(s.Mailer.Sent);               // an API error is not a finished session → waits

        await s.Report.RunAsync(force: true);      // sessions and billing throw as well

        var (_, body) = Assert.Single(s.Mailer.Sent);
        Assert.Contains("Usage &amp; cost", body);
        Assert.Contains("n/a", body);
        Assert.Contains("GitHub exploded", body);
        var done = Assert.Single(s.Store.Completed);
        Assert.Equal("error", done.Projects[0].Issues[0].Copilot!.Status);
        Assert.Null(done.Projects[0].Issues[0].Copilot!.EstimatedGrossUsd);
        Assert.Null(done.CostBasis);
    }

    [Fact]
    public async Task ApiErrorOnSession_WaitsUntilDeadline_ThenSends()
    {
        var now = DateTimeOffset.UtcNow;
        var s = Build(storageEnabled: true, () => now, ("1", "NRE"));
        await s.Triage.RunAsync();
        s.Copilot.Issues[100] = new CopilotIssueUsage { Status = "error", Error = "403 Forbidden" };

        await s.Report.RunAsync();
        Assert.Empty(s.Mailer.Sent);

        now = now.AddMinutes(121);
        await s.Report.RunAsync();
        var (_, body) = Assert.Single(s.Mailer.Sent);
        Assert.Contains("n/a", body);
    }

    [Fact]
    public async Task StoringFinalRecordFails_EmailIsNotSentTwice()
    {
        var s = Build(storageEnabled: true, now: null, ("1", "NRE"));
        await s.Triage.RunAsync();
        s.Copilot.Issues[100] = FakeCopilot.Completed(200, 10);
        s.Store.FailComplete = true;

        await s.Report.RunAsync();
        await s.Report.RunAsync();

        Assert.Single(s.Mailer.Sent);
        Assert.True(Assert.Single(s.Store.Pending.Values).Emails!.All(e => e.Sent));

        s.Store.FailComplete = false;
        await s.Report.RunAsync();
        Assert.Single(s.Mailer.Sent);
        Assert.Single(s.Store.Completed);
    }

    [Fact]
    public void Unavailable_RendersNotAvailableWithReason()
    {
        var html = UsageReportRenderer.Render(new RunRecord { UsageError = "storage <down>" }, null);

        Assert.Contains("n/a", html);
        Assert.Contains("storage &lt;down&gt;", html);
    }

    [Fact]
    public async Task WithoutStorage_NoBillingIsRead()
    {
        var s = Build(storageEnabled: false, now: null, ("1", "NRE"));

        await s.Triage.RunAsync();

        Assert.Empty(s.Copilot.BillingDays);
    }

    [Fact]
    public void BillingDelta_SubtractsPerSkuAndModel()
    {
        var day = new DateOnly(2026, 11, 23);
        var before = Day(Agent(100, 1m), Chat(50, 0.5m, "gpt-5"));
        var after = Day(Agent(250, 2.5m), Chat(50, 0.5m, "gpt-5"), Chat(10, 0.2m, "claude"));
        before.Day = after.Day = day;

        var delta = CopilotBillingDay.Delta(before, after)!;

        Assert.Equal(day, delta.Day);
        Assert.Equal(2, delta.Items.Count); // unchanged gpt-5 chat is dropped
        Assert.Equal(150m, delta.AgentGrossQuantity);
        Assert.Equal(1.5m, delta.AgentGrossUsd);
        Assert.Equal(0.2m, Assert.Single(delta.Items, i => i.Model == "claude").GrossAmount);
    }

    [Fact]
    public void BillingDelta_NeverNegative()
    {
        // A correction by GitHub between the snapshots must not produce negative cost
        var delta = CopilotBillingDay.Delta(Day(Agent(100, 1m)), Day(Agent(80, 0.8m)))!;

        Assert.Empty(delta.Items);
        Assert.Equal(0m, delta.AgentGrossUsd);
    }

    [Fact]
    public void BillingDelta_NotComparable_ReturnsNull()
    {
        var before = Day(Agent(100, 1m));
        var otherDay = Day(Agent(200, 2m));
        otherDay.Day = before.Day.AddDays(1);
        var failed = new CopilotBillingDay { Day = before.Day, Error = "403" };
        var otherSource = Day(Agent(200, 2m));
        otherSource.Source = "premium_request";

        Assert.Null(CopilotBillingDay.Delta(before, otherDay));   // run crossed midnight UTC
        Assert.Null(CopilotBillingDay.Delta(failed, Day(Agent(200, 2m))));
        Assert.Null(CopilotBillingDay.Delta(before, failed));
        Assert.Null(CopilotBillingDay.Delta(before, otherSource));
        Assert.Null(CopilotBillingDay.Delta(null, before));
        // An empty start snapshot (nothing used yet that day) is fine whatever its report type
        Assert.NotNull(CopilotBillingDay.Delta(new CopilotBillingDay { Day = before.Day }, before));
    }

    [Fact]
    public void EstimateIssueCosts_FallsBackToDayTotal_WithoutUsableStartSnapshot()
    {
        var run = new RunRecord
        {
            Billing = Day(Agent(400, 4m)),
            Projects = [new ProjectRunUsage { Issues = [new FiledIssueUsage { Number = 1, Copilot = FakeCopilot.Completed(2, 10) }] }],
        };

        ReportPipeline.EstimateIssueCosts(run);

        Assert.Equal("day", run.CostBasis);
        Assert.Equal(4m, run.Projects[0].Issues[0].Copilot!.EstimatedGrossUsd);
    }

    private static CopilotBillingDay Day(params BillingUsageItem[] items) =>
        new() { Day = new DateOnly(2026, 11, 23), Source = "ai_credit", Items = items.ToList() };

    private static BillingUsageItem Agent(decimal credits, decimal usd) => new()
    {
        Product = "copilot", Sku = "cloud agent AI credits", UnitType = "credits",
        GrossQuantity = credits, GrossAmount = usd, NetQuantity = credits, NetAmount = usd,
    };

    private static BillingUsageItem Chat(decimal credits, decimal usd, string model = "gpt-5") => new()
    {
        Product = "copilot", Sku = "chat AI credits", Model = model, UnitType = "credits",
        GrossQuantity = credits, GrossAmount = usd, NetQuantity = credits, NetAmount = usd,
    };

    [Fact]
    public async Task WithStorage_SendsAfterMaxDelay_EvenIfCopilotNeverStarted()
    {
        Environment.SetEnvironmentVariable("REPORT_MAX_DELAY_MINUTES", "120");
        var now = DateTimeOffset.UtcNow;
        var s = Build(storageEnabled: true, () => now, ("1", "NRE"));

        await s.Triage.RunAsync();
        Assert.Empty(s.Mailer.Sent);

        now = now.AddMinutes(119);
        await s.Report.RunAsync();
        Assert.Empty(s.Mailer.Sent);

        now = now.AddMinutes(2);
        await s.Report.RunAsync();
        var (_, body) = Assert.Single(s.Mailer.Sent);
        Assert.Contains("pending", body);
        Assert.Single(s.Store.Completed);
    }

    [Fact]
    public async Task WithStorage_NoIssuesFiled_SendsRightAway()
    {
        var s = Build(storageEnabled: true, now: null, ("1", "noise"));

        await s.Triage.RunAsync();

        Assert.Single(s.Mailer.Sent);
        Assert.Single(s.Store.Completed);
    }

    [Fact]
    public async Task ReportForce_SendsWithoutWaiting()
    {
        var s = Build(storageEnabled: true, now: null, ("1", "NRE"));
        await s.Triage.RunAsync();

        await s.Report.RunAsync(force: true);

        Assert.Single(s.Mailer.Sent);
    }

    [Fact]
    public void EstimateIssueCosts_WithoutAgentSku_LeavesEstimateEmpty()
    {
        var run = new RunRecord
        {
            Billing = new CopilotBillingDay { Items = [new BillingUsageItem { Product = "copilot", Sku = "chat", GrossAmount = 2m }] },
            Projects = [new ProjectRunUsage { Issues = [new FiledIssueUsage { Number = 1, Copilot = FakeCopilot.Completed(2, 10) }] }],
        };

        ReportPipeline.EstimateIssueCosts(run);

        Assert.Null(run.Projects[0].Issues[0].Copilot!.EstimatedGrossUsd);
    }

    // ── GitHub API parsing ─────────────────────────────────

    [Fact]
    public void LinkedPullRequests_PrefersCopilotPrs_OfTheSameRepo()
    {
        using var doc = JsonDocument.Parse("""
            [
              {"event":"labeled"},
              {"event":"cross-referenced","source":{"issue":{"number":7,"pull_request":{},"user":{"login":"alice"},"repository":{"full_name":"org/repo"}}}},
              {"event":"cross-referenced","source":{"issue":{"number":8,"pull_request":{},"user":{"login":"Copilot"},"repository":{"full_name":"org/repo"}}}},
              {"event":"cross-referenced","source":{"issue":{"number":9,"pull_request":{},"user":{"login":"Copilot"},"repository":{"full_name":"other/repo"}}}},
              {"event":"cross-referenced","source":{"issue":{"number":10,"user":{"login":"Copilot"},"repository":{"full_name":"org/repo"}}}}
            ]
            """);

        Assert.Equal([8], CopilotUsageClient.LinkedPullRequests(doc.RootElement, "org/repo"));
    }

    [Fact]
    public void AgentSessions_IgnoresRepositoryCi_AndMeasuresMinutes()
    {
        using var doc = JsonDocument.Parse("""
            {"workflow_runs":[
              {"id":1,"name":"Copilot coding agent","path":"dynamic/copilot-swe-agent/copilot","status":"completed","conclusion":"success",
               "run_started_at":"2026-11-23T05:01:00Z","updated_at":"2026-11-23T05:19:30Z","html_url":"https://x/1"},
              {"id":2,"name":"CI","path":".github/workflows/ci.yml","status":"completed","run_started_at":"2026-11-23T05:20:00Z","updated_at":"2026-11-23T05:25:00Z"},
              {"id":3,"name":"Copilot coding agent","path":"dynamic/copilot-swe-agent/copilot","status":"in_progress","run_started_at":"2026-11-23T06:00:00Z","updated_at":"2026-11-23T06:05:00Z"}
            ]}
            """);

        var sessions = CopilotUsageClient.AgentSessions(doc.RootElement);

        Assert.Equal([1L, 3L], sessions.Select(s => s.WorkflowRunId));
        Assert.Equal(18.5, sessions[0].DurationMinutes);
        Assert.Null(sessions[1].DurationMinutes);
        Assert.Equal("running", CopilotUsageClient.SessionStatus(new CopilotIssueUsage { Sessions = sessions }));
    }

    [Fact]
    public void ParseBillingItems_ReadsAiCreditReport()
    {
        using var doc = JsonDocument.Parse("""
            {"timePeriod":{"year":2026,"month":11,"day":23},"user":"me","usageItems":[
              {"product":"Copilot","sku":"Copilot cloud agent AI credits","model":"claude-sonnet","unitType":"credits",
               "pricePerUnit":0.01,"grossQuantity":250,"grossAmount":2.5,"discountQuantity":250,"discountAmount":2.5,"netQuantity":0,"netAmount":0}
            ]}
            """);

        var item = Assert.Single(CopilotUsageClient.ParseBillingItems(doc.RootElement));
        Assert.True(item.IsCopilot);
        Assert.True(item.IsAgent);
        Assert.Equal(2.5m, item.GrossAmount);
        Assert.Equal(0m, item.NetAmount);
        Assert.Equal("claude-sonnet", item.Model);
    }

    // ── Billing API responses (shapes as returned by GitHub on 2026-11-26) ──

    private static CopilotUsageClient BillingClient(Dictionary<string, (int Status, string Body)> responses)
    {
        Environment.SetEnvironmentVariable("GITHUB_TOKEN", "test-token");
        Environment.SetEnvironmentVariable("GITHUB_BILLING_USER", "me");
        return new CopilotUsageClient(NullLogger<CopilotUsageClient>.Instance, new StubHandler(responses));
    }

    private const string NotFoundBody = """{"message":"Not Found","status":"404"}""";

    [Fact]
    public async Task Billing_AllSources404_IsReportedAsMissingAccess()
    {
        var client = BillingClient(new()
        {
            ["ai_credit"] = (404, NotFoundBody),
            ["premium_request"] = (404, NotFoundBody),
        });

        var day = await client.GetBillingDayAsync(new DateOnly(2026, 11, 26));

        Assert.NotNull(day.Error);
        Assert.Contains("Plan: Read", day.Error);
        Assert.Empty(day.Items);
        Assert.Contains("Plan: Read", UsageReportRenderer.Render(new RunRecord { Billing = day }, null));
    }

    [Fact]
    public async Task Billing_EmptyAiCredits_IsNoUsage_NotAnError()
    {
        var client = BillingClient(new()
        {
            ["ai_credit"] = (200, """{"timePeriod":{"year":2026},"user":"me","usageItems":[]}"""),
            ["premium_request"] = (404, NotFoundBody),
        });

        var day = await client.GetBillingDayAsync(new DateOnly(2026, 11, 26));

        Assert.Null(day.Error);
        Assert.Equal("ai_credit", day.Source);
        Assert.Empty(day.Items);
    }

    [Fact]
    public async Task Billing_ReadsCloudAgentSku()
    {
        var client = BillingClient(new()
        {
            ["ai_credit"] = (200, """
                {"timePeriod":{"year":2026,"month":11,"day":26},"user":"me","usageItems":[
                  {"product":"Copilot","sku":"Copilot AI Credits","model":"MAI Code 2 Flash","unitType":"ai-credits",
                   "pricePerUnit":0.01,"grossQuantity":33.85,"grossAmount":0.3385,"discountQuantity":33.85,"discountAmount":0.3385,"netQuantity":0,"netAmount":0},
                  {"product":"Copilot","sku":"Copilot Cloud Agent","model":"Auto: GPT-6 Luna","unitType":"ai-credits",
                   "pricePerUnit":0.01,"grossQuantity":0.61,"grossAmount":0.0061,"discountQuantity":0.61,"discountAmount":0.0061,"netQuantity":0,"netAmount":0}
                ]}
                """),
        });

        var day = await client.GetBillingDayAsync(new DateOnly(2026, 11, 26));

        Assert.Null(day.Error);
        Assert.Equal(2, day.Items.Count);
        Assert.Equal(0.0061m, day.AgentGrossUsd);
        Assert.Equal(0.61m, day.AgentGrossQuantity);
        Assert.Equal(0.3446m, day.CopilotGrossUsd);
    }

    // ── Agent Tasks API (measured AI credits per session) ──

    // Shapes as returned by GitHub on 2026-11-30 (usage.amount in nano AI credits)
    private const string AgentTasksList = """
        {"tasks":[
          {"id":"t-other","name":"Unrelated","state":"completed","created_at":"2026-11-17T03:00:00Z",
           "artifacts":[{"provider":"github","type":"pull","data":{"id":111}}]},
          {"id":"t-1","name":"Resolving antiforgery token decryption issue","state":"completed",
           "html_url":"https://github.com/org/repo/tasks/t-1","created_at":"2026-11-17T04:00:00Z","updated_at":"2026-11-17T04:09:00Z",
           "artifacts":[{"provider":"github","type":"pull","data":{"id":5350356082,"global_id":""}},
                        {"provider":"github","type":"branch","data":{"head_ref":"copilot/gt-1873-fix","base_ref":"dev"}}]}
        ]}
        """;

    private const string AgentTaskDetail = """
        {"id":"t-1","name":"Resolving antiforgery token decryption issue","state":"completed",
         "html_url":"https://github.com/org/repo/tasks/t-1","created_at":"2026-11-17T04:00:00Z","updated_at":"2026-11-17T04:09:00Z",
         "artifacts":[{"provider":"github","type":"pull","data":{"id":5350356082,"global_id":""}}],
         "sessions":[{"id":"s-1","task_id":"t-1","model":"sweagent-capi:gpt-6.1-terra","state":"completed","head_ref":"copilot/gt-1873-fix",
                      "created_at":"2026-11-17T04:00:30Z","completed_at":"2026-11-17T04:08:42Z",
                      "usage":{"type":"ai_credits","amount":51682902000}}]}
        """;

    private static CopilotUsageClient IssueClient(int agentTasksStatus = 200, int runsStatus = 200)
    {
        Environment.SetEnvironmentVariable("GITHUB_TOKEN", "test-token");
        return new CopilotUsageClient(NullLogger<CopilotUsageClient>.Instance, new RouteHandler(path => path switch
        {
            _ when path.EndsWith("/issues/42/timeline") => (200, """
                [{"event":"cross-referenced","source":{"issue":{"number":196,"pull_request":{},"user":{"login":"Copilot"},"repository":{"full_name":"org/repo"}}}}]
                """),
            _ when path.EndsWith("/pulls/196") => (200, """
                {"id":5350356082,"number":196,"html_url":"https://github.com/org/repo/pull/196","state":"open","draft":false,"merged":false,
                 "head":{"ref":"copilot/gt-1873-fix"},"user":{"login":"Copilot"}}
                """),
            _ when path.EndsWith("/actions/runs") && runsStatus != 200 => (runsStatus,
                """{"message":"Resource not accessible by personal access token","status":"403"}"""),
            _ when path.EndsWith("/actions/runs") => (200, """
                {"workflow_runs":[{"id":9,"name":"Copilot coding agent","path":"dynamic/copilot-swe-agent/copilot","status":"completed",
                  "conclusion":"success","run_started_at":"2026-11-17T04:00:20Z","updated_at":"2026-11-17T04:08:50Z","html_url":"https://x/9"}]}
                """),
            _ when path.EndsWith("/agents/repos/org/repo/tasks") => agentTasksStatus == 200
                ? (200, AgentTasksList)
                : (agentTasksStatus, """{"error_code":"forbidden","message":"forbidden: user does not have read access to the repository"}"""),
            _ when path.EndsWith("/agents/repos/org/repo/tasks/t-1") => (200, AgentTaskDetail),
            _ => (404, NotFoundBody),
        }));
    }

    [Fact]
    public async Task IssueUsage_ReadsMeasuredCreditsFromAgentTasks()
    {
        var usage = await IssueClient().GetIssueUsageAsync("org", "repo", 42);

        Assert.Equal("completed", usage.Status);
        Assert.Null(usage.AgentTasksError);
        Assert.Equal(5350356082, Assert.Single(usage.PullRequests).Id);
        var task = Assert.Single(usage.AgentTasks);              // the unrelated task is not matched
        Assert.Equal("t-1", task.Id);
        var session = Assert.Single(task.Sessions);
        Assert.Equal("sweagent-capi:gpt-6.1-terra", session.Model);
        Assert.Equal(8.2, session.DurationMinutes);
        Assert.Equal(51.6829m, session.AiCredits);               // 51 682 902 000 nano credits
        Assert.True(usage.HasMeasuredCost);
        Assert.Equal(0.5168m, usage.MeasuredGrossUsd);
    }

    [Fact]
    public async Task IssueUsage_AgentTasksForbidden_FallsBackToEstimate_WithoutBlockingTheReport()
    {
        var usage = await IssueClient(agentTasksStatus: 403).GetIssueUsageAsync("org", "repo", 42);

        Assert.Equal("completed", usage.Status);                 // the session is still recognised as finished
        Assert.Null(usage.Error);
        Assert.Contains("Agent tasks: Read", usage.AgentTasksError);
        Assert.Empty(usage.AgentTasks);
        Assert.False(usage.HasMeasuredCost);
    }

    [Fact]
    public async Task IssueUsage_ActionsForbidden_StillReadsMeasuredCreditsFromAgentTasks()
    {
        var usage = await IssueClient(runsStatus: 403).GetIssueUsageAsync("org", "repo", 42);

        Assert.Equal("completed", usage.Status);                 // the finished agent task decides
        Assert.Null(usage.Error);
        Assert.Contains("Actions: Read", usage.WorkflowRunsError);
        Assert.Empty(usage.Sessions);
        Assert.True(usage.HasMeasuredCost);
        Assert.Equal(51.6829m, usage.MeasuredAiCredits);
        Assert.Equal(8.2, usage.TotalSessionMinutes);            // minutes from the agent session
    }

    [Fact]
    public void SessionStatus_ActiveAgentTask_IsRunning()
    {
        var usage = FakeCopilot.Completed(1, 5);
        usage.AgentTasks.Add(new CopilotAgentTask { Id = "t", State = "in_progress" });

        Assert.Equal("running", CopilotUsageClient.SessionStatus(usage));
    }

    [Fact]
    public async Task Report_UsesMeasuredCost_AndEstimatesOnlyTheRest()
    {
        var s = Build(storageEnabled: true, now: null, ("1", "NRE"), ("2", "Timeout"));
        await s.Triage.RunAsync();

        // #100: measured 72.9 credits; #101: no agent task data → shares the rest of the run's agent cost
        s.Copilot.Issues[100] = FakeCopilot.Completed(200, 8);
        s.Copilot.Issues[100].AgentTasks.Add(FakeCopilot.AgentTask("sweagent-capi:gpt-6.1-sol", 72_919_931_000));
        s.Copilot.Issues[101] = FakeCopilot.Completed(201, 6);
        s.Copilot.Issues[101].AgentTasksError = "Agent Tasks API: 403";
        s.Copilot.Billing = Day(Agent(200, 2m));
        await s.Report.RunAsync();

        var done = Assert.Single(s.Store.Completed);
        var measured = done.Projects[0].Issues[0].Copilot!;
        var estimated = done.Projects[0].Issues[1].Copilot!;
        Assert.Equal("measured", measured.CostSource);
        Assert.Equal(72.9199m, measured.MeasuredAiCredits);
        Assert.Equal(0.7292m, measured.MeasuredGrossUsd);
        Assert.Null(measured.EstimatedGrossUsd);
        Assert.Equal("estimated", estimated.CostSource);
        Assert.Equal(1.2708m, estimated.EstimatedGrossUsd);      // $2.00 during the run minus the measured $0.73

        var (_, body) = Assert.Single(s.Mailer.Sent);
        Assert.Contains("$0.73 (72.9 credits)", body);
        Assert.Contains("≈ $1.27", body);
        Assert.Contains("gpt-6.1-sol", body);
        Assert.Contains("Cost without ≈ is measured", body);
        Assert.Contains("Agent Tasks API: 403", body);
    }

    [Fact]
    public async Task Report_AllMeasured_NeedsNoBilling()
    {
        var s = Build(storageEnabled: true, now: null, ("1", "NRE"));
        await s.Triage.RunAsync();
        s.Copilot.Issues[100] = FakeCopilot.Completed(200, 8);
        s.Copilot.Issues[100].AgentTasks.Add(FakeCopilot.AgentTask("sweagent-capi:gpt-6.1-terra", 51_682_902_000));
        s.Copilot.Billing = new CopilotBillingDay { Error = "billing down" };
        await s.Report.RunAsync();

        var done = Assert.Single(s.Store.Completed);
        Assert.Equal("measured", done.CostBasis);
        Assert.Equal(0.5168m, done.Projects[0].Issues[0].Copilot!.MeasuredGrossUsd);
        var (_, body) = Assert.Single(s.Mailer.Sent);
        Assert.Contains("$0.52 (51.7 credits)", body);
    }

    private sealed class RouteHandler(Func<string, (int Status, string Body)> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (status, body) = route(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status)
            {
                RequestMessage = request,
                Content = new StringContent(body),
            });
        }
    }

    private sealed class StubHandler(Dictionary<string, (int Status, string Body)> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var (status, body) = responses.FirstOrDefault(r => path.Contains($"/billing/{r.Key}/")).Value;
            return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)(status == 0 ? 404 : status))
            {
                RequestMessage = request,
                Content = new StringContent(body ?? NotFoundBody),
            });
        }
    }

    [Fact]
    public void RunRecord_RoundTripsAsJson()
    {
        var run = new RunRecord
        {
            RunId = "r1",
            StartedAt = DateTimeOffset.Parse("2026-11-23T05:00:00Z"),
            Billing = new CopilotBillingDay { Day = new DateOnly(2026, 11, 23), Items = [new BillingUsageItem { Product = "copilot", Sku = "agent", GrossAmount = 1.25m }] },
            Projects = [new ProjectRunUsage { Slug = "app", Issues = [new FiledIssueUsage { Number = 5, Copilot = FakeCopilot.Completed(6, 12) }] }],
            Emails = [new PendingEmail { ProjectSlug = "app", Subject = "s", HtmlBody = "<p>" }],
        };

        var json = JsonSerializer.Serialize(run, BlobRunStore.Json);
        var back = JsonSerializer.Deserialize<RunRecord>(json, BlobRunStore.Json)!;

        Assert.Contains("\"agentGrossUsd\": 1.25", json);
        Assert.Contains("\"totalSessionMinutes\": 12", json);
        Assert.Equal(new DateOnly(2026, 11, 23), back.Billing!.Day);
        Assert.Equal(12, back.Projects[0].Issues[0].Copilot!.TotalSessionMinutes);
        Assert.Equal("<p>", back.Emails![0].HtmlBody);
    }

    [Fact]
    public void RunRecord_StoresMeasuredAgentSessions()
    {
        var copilot = FakeCopilot.Completed(6, 8);
        copilot.AgentTasks.Add(FakeCopilot.AgentTask("sweagent-capi:gpt-6.1-sol", 72_919_931_000));
        copilot.CostSource = "measured";
        var run = new RunRecord { RunId = "r1", Projects = [new ProjectRunUsage { Slug = "app", Issues = [new FiledIssueUsage { Number = 5, Copilot = copilot }] }] };

        var json = JsonSerializer.Serialize(run, BlobRunStore.Json);
        var back = JsonSerializer.Deserialize<RunRecord>(json, BlobRunStore.Json)!.Projects[0].Issues[0].Copilot!;

        Assert.Contains("\"agentTasks\"", json);
        Assert.Contains("\"usageAmount\": 72919931000", json);
        Assert.Contains("\"measuredAiCredits\": 72.9199", json);
        Assert.Contains("\"measuredGrossUsd\": 0.7292", json);
        Assert.Contains("\"costSource\": \"measured\"", json);
        Assert.Equal("sweagent-capi:gpt-6.1-sol", back.AgentTasks[0].Sessions[0].Model);
        Assert.Equal(0.7292m, back.MeasuredGrossUsd);
    }
}
