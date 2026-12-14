using GlitchPilot.Core.Models;
using GlitchPilot.Core.Pipelines;
using GlitchPilot.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GlitchPilot.Core.Tests;

/// <summary>Email retry, per-error decisions, AI call log and GlitchTip failures in the run JSON.</summary>
[Collection("env")]
public class RunLoggingTests : IDisposable
{
    private static readonly string[] s_vars =
        ["PROJECTS", "MERGE_DUPLICATES_ENABLED", "DUPLICATE_SCAN_ENABLED", "FILE_ISSUE_URL", "LINK_SIGNING_KEY",
         "MAIL_RETRY_HOURS", "REPORT_MAX_DELAY_MINUTES"];

    private readonly Dictionary<string, string?> _saved = s_vars.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    public RunLoggingTests()
    {
        foreach (var v in s_vars) Environment.SetEnvironmentVariable(v, null);
        Environment.SetEnvironmentVariable("PROJECTS",
            """[{"slug":"app","targetEnvironment":"Production","gitHubOwner":"org","gitHubRepo":"repo"}]""");
        Environment.SetEnvironmentVariable("MERGE_DUPLICATES_ENABLED", "false");
        Environment.SetEnvironmentVariable("DUPLICATE_SCAN_ENABLED", "false");
    }

    public void Dispose()
    {
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
    }

    private sealed class FlakyMailer(int failures) : ISmtpMailer
    {
        private int _failures = failures;
        public List<string> Sent { get; } = [];

        public Task DeliverAsync(string subject, string htmlBody, CancellationToken ct = default)
        {
            if (_failures-- > 0) throw new InvalidOperationException("5.7.1 relay denied");
            Sent.Add(subject);
            return Task.CompletedTask;
        }
    }

    private sealed class BrokenGlitchTip : IGlitchTipClient
    {
        public Task<List<ProjectSummary>> ListProjectsAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<ProjectSummary> { new() { Id = "1", Slug = "app", Name = "app" } });

        public Task<List<TriageCandidate>> CollectCandidatesAsync(string projectSlug, string targetEnvironment,
            DateTimeOffset? since = null, CancellationToken ct = default) =>
            throw new HttpRequestException("Response status code does not indicate success: 502 (Bad Gateway).");

        public Task<TriageCandidate?> GetIssueAsync(string issueId, CancellationToken ct = default) =>
            Task.FromResult<TriageCandidate?>(null);
    }

    private static RunRecord QuietRun(DateTimeOffset at) => new()
    {
        RunId = "r1",
        StartedAt = at,
        FiledAt = at,
        Emails = [new PendingEmail { ProjectSlug = "app", Subject = "GlitchPilot: All clear [app]", HtmlBody = "<p>ok</p>" }],
    };

    [Fact]
    public async Task RejectedEmail_StaysPending_AndIsSentByTheNextReportRun()
    {
        var store = new FakeRunStore();
        var mailer = new FlakyMailer(failures: 1);
        var now = new DateTimeOffset(2026, 10, 9, 3, 1, 0, TimeSpan.Zero);
        var report = new ReportPipeline(store, new FakeCopilot(), mailer, NullLogger<ReportPipeline>.Instance, () => now);

        var run = QuietRun(now);
        await report.TryReportAsync(run);

        Assert.Empty(mailer.Sent);
        Assert.Empty(store.Completed);
        var pending = Assert.Single(store.Pending.Values);
        Assert.Equal(1, pending.Emails![0].Attempts);
        Assert.Contains("relay denied", pending.Emails[0].LastError);

        now = now.AddMinutes(15);
        await report.RunAsync();

        Assert.Equal(["GlitchPilot: All clear [app]"], mailer.Sent);
        var done = Assert.Single(store.Completed);
        var delivery = Assert.Single(done.EmailDeliveries!);
        Assert.True(delivery.Sent);
        Assert.Equal(2, delivery.Attempts);
        Assert.Equal(now, delivery.SentAt);
        Assert.Null(delivery.LastError);
        Assert.Empty(store.Pending);
    }

    [Fact]
    public async Task RejectedEmail_IsGivenUpAfterMailRetryHours()
    {
        Environment.SetEnvironmentVariable("MAIL_RETRY_HOURS", "1");
        var store = new FakeRunStore();
        var mailer = new FlakyMailer(failures: int.MaxValue);
        var now = new DateTimeOffset(2026, 10, 9, 3, 1, 0, TimeSpan.Zero);
        var report = new ReportPipeline(store, new FakeCopilot(), mailer, NullLogger<ReportPipeline>.Instance, () => now);

        await report.TryReportAsync(QuietRun(now));
        now = now.AddMinutes(30);
        await report.RunAsync();
        Assert.Empty(store.Completed);

        now = now.AddMinutes(45);
        await report.RunAsync();

        var done = Assert.Single(store.Completed);
        var delivery = Assert.Single(done.EmailDeliveries!);
        Assert.False(delivery.Sent);
        Assert.Equal(3, delivery.Attempts);
        Assert.Empty(store.Pending);
    }

    [Fact]
    public async Task Triage_StoresTheDecisionForEveryError_AndTheAppVersion()
    {
        var store = new FakeRunStore();
        var candidates = new List<TriageCandidate>
        {
            new() { ErrorId = "1", ErrorTitle = "NullReferenceException", Occurrences = 3, AppRelease = "2026.12.1" },
            new() { ErrorId = "2", ErrorTitle = "noise: socket closed", Occurrences = 1 },
        };
        var pipeline = new TriagePipeline(new FakeGlitchTip(candidates), new FakeClassifier(), new FakeFiler(),
            new DuplicateDetector(new FakeChat(), NullLogger<DuplicateDetector>.Instance), store,
            new ReportPipeline(store, new FakeCopilot(), new FakeMailer(), NullLogger<ReportPipeline>.Instance),
            NullLogger<TriagePipeline>.Instance);

        await pipeline.RunAsync();

        var run = Assert.Single(store.Pending.Values);
        Assert.False(string.IsNullOrWhiteSpace(run.AppVersion));
        Assert.Equal(4, run.SchemaVersion);
        var errors = Assert.Single(run.Projects).Errors;
        var filed = errors.Single(e => e.ErrorId == "1");
        Assert.Equal("filed", filed.Outcome);
        Assert.Equal(100, filed.IssueNumber);
        Assert.Equal("2026.12.1", filed.Release);
        Assert.Equal(3, filed.Occurrences);
        var dismissed = errors.Single(e => e.ErrorId == "2");
        Assert.Equal("dismissed", dismissed.Outcome);
        Assert.False(dismissed.RequiresAction);
        Assert.Null(dismissed.IssueNumber);
    }

    [Fact]
    public async Task GlitchTipFailure_IsReported_NotAllClear()
    {
        var store = new FakeRunStore { IsEnabled = false };
        var mailer = new FakeMailer();
        var pipeline = new TriagePipeline(new BrokenGlitchTip(), new FakeClassifier(), new FakeFiler(),
            new DuplicateDetector(new FakeChat(), NullLogger<DuplicateDetector>.Instance), store,
            new ReportPipeline(store, new FakeCopilot(), mailer, NullLogger<ReportPipeline>.Instance),
            NullLogger<TriagePipeline>.Instance);

        await pipeline.RunAsync();

        var (subject, body) = Assert.Single(mailer.Sent);
        Assert.Equal("GlitchPilot: GlitchTip could not be read [app]", subject);
        Assert.Contains("not</b> an all clear", body);
        Assert.Contains("502", body);
    }

    [Fact]
    public async Task ClassificationFailure_IsMarkedOnTheFallbackVerdict()
    {
        var classifier = new ErrorClassifier(new FakeChat(), NullLogger<ErrorClassifier>.Instance);

        var verdict = await classifier.EvaluateAsync(new TriageCandidate { ErrorId = "7", ErrorTitle = "Boom" });

        Assert.False(verdict.RequiresAction);
        Assert.Contains("no response configured", verdict.ClassificationError);
    }

    [Fact]
    public void AiCallLog_CollectsLabelledCallsOnlyInsideARun()
    {
        AiCallLog.Record(new AiCall { Purpose = "outside" });

        var calls = new List<AiCall>();
        using (AiCallLog.Collect(calls))
        using (AiCallLog.Purpose("classify #1"))
        {
            AiCallLog.Record(new AiCall { Purpose = AiCallLog.CurrentPurpose, Response = new string('x', AiCallLog.MaxResponseChars + 10) });
        }
        AiCallLog.Record(new AiCall { Purpose = "after" });

        var call = Assert.Single(calls);
        Assert.Equal("classify #1", call.Purpose);
        Assert.EndsWith("…(truncated)", call.Response);
        Assert.Equal("unlabelled", AiCallLog.CurrentPurpose);
    }
}
