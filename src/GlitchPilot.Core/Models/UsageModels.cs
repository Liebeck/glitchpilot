using System.Text.Json.Serialization;

namespace GlitchPilot.Core.Models;

/// <summary>
/// One triage run, stored in Blob Storage. While the Copilot sessions are still running it is "pending"
/// (and carries the rendered emails); once reported it is completed with Copilot / billing data.
/// </summary>
public sealed class RunRecord
{
    /// <summary>4: adds AppVersion, per-error decisions, AI calls, warnings and email deliveries.</summary>
    public int SchemaVersion { get; set; } = 4;
    public string RunId { get; set; } = "";
    /// <summary>Version of GlitchPilot that ran (assembly informational version, includes the commit if known).</summary>
    public string? AppVersion { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>When all issues of the run were filed (the Copilot sessions start around this time).</summary>
    public DateTimeOffset FiledAt { get; set; }
    public DateTimeOffset? ReportedAt { get; set; }
    public int LookbackHours { get; set; }

    public List<ProjectRunUsage> Projects { get; set; } = [];

    /// <summary>Copilot / AI-credit billing of the UTC day the issues were filed (snapshot at report time — can lag).</summary>
    public CopilotBillingDay? Billing { get; set; }
    /// <summary>Billing of the same UTC day, taken when the run started — before any Copilot session was triggered.</summary>
    public CopilotBillingDay? BillingAtStart { get; set; }
    /// <summary>
    /// <see cref="Billing"/> minus <see cref="BillingAtStart"/>: what was used while this run's Copilot sessions ran.
    /// Null when the two snapshots are not comparable (run crossed midnight UTC, or a billing call failed).
    /// </summary>
    public CopilotBillingDay? BillingDuringRun { get; set; }
    /// <summary>What the per-issue cost estimate is based on: "run" (<see cref="BillingDuringRun"/>) or "day" (<see cref="Billing"/>).</summary>
    public string? CostBasis { get; set; }
    /// <summary>Why the cost could not be determined, if a step of the usage tracking failed.</summary>
    public string? UsageError { get; set; }
    /// <summary>Billing of the previous UTC day (final by now) — to evaluate the previous run with complete numbers.</summary>
    public CopilotBillingDay? BillingPreviousDay { get; set; }

    /// <summary>Every Azure OpenAI call of the run: purpose, tokens, duration and the answer.</summary>
    public List<AiCall> AiCalls { get; set; } = [];
    /// <summary>Problems that did not stop the run but make its result incomplete (e.g. GlitchTip not readable).</summary>
    public List<string> Warnings { get; set; } = [];
    /// <summary>Delivery state of the emails, written when the run is completed (the bodies are not kept).</summary>
    public List<EmailDelivery>? EmailDeliveries { get; set; }

    /// <summary>Rendered triage emails waiting to be sent. Removed from the completed record.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PendingEmail>? Emails { get; set; }
}

public sealed class PendingEmail
{
    public string ProjectSlug { get; set; } = "";
    public string Subject { get; set; } = "";
    public string HtmlBody { get; set; } = "";
    public bool Sent { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public string? LastError { get; set; }
}

public sealed class ProjectRunUsage
{
    public string Slug { get; set; } = "";
    public string GitHubOwner { get; set; } = "";
    public string GitHubRepo { get; set; } = "";
    public int Scanned { get; set; }
    public int Actionable { get; set; }
    public int AlreadyKnown { get; set; }
    public int Merged { get; set; }
    public int Dismissed { get; set; }
    /// <summary>Why the errors could not be read from GlitchTip, if that failed (the run then saw nothing).</summary>
    public string? FetchError { get; set; }
    /// <summary>GitHub issues filed in this run (each one starts a Copilot session).</summary>
    public List<FiledIssueUsage> Issues { get; set; } = [];
    /// <summary>The decision for every error of the run, also the dismissed ones.</summary>
    public List<ErrorDecision> Errors { get; set; } = [];
}

public sealed class FiledIssueUsage
{
    public int Number { get; set; }
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string> ErrorIds { get; set; } = [];
    public string Priority { get; set; } = "";
    public string ErrorType { get; set; } = "";
    public CopilotIssueUsage? Copilot { get; set; }
}

/// <summary>What the Copilot cloud agent did for one issue (measured via GitHub API).</summary>
public sealed class CopilotIssueUsage
{
    /// <summary>pending (no PR yet), running, completed, or error.</summary>
    public string Status { get; set; } = "pending";
    public string? Error { get; set; }
    public List<CopilotPullRequest> PullRequests { get; set; } = [];
    public List<CopilotSession> Sessions { get; set; } = [];
    /// <summary>Why the agent's workflow runs could not be read (e.g. the token lacks "Actions: Read").</summary>
    public string? WorkflowRunsError { get; set; }
    /// <summary>Minutes of the agent's workflow runs; falls back to the agent task sessions if there are none.</summary>
    public double TotalSessionMinutes => Math.Round(Sessions.Count > 0
        ? Sessions.Sum(s => s.DurationMinutes ?? 0)
        : AgentSessions.Sum(s => s.DurationMinutes ?? 0), 2);

    /// <summary>Copilot agent tasks of the issue's PR(s) with their sessions and measured AI credits (Agent Tasks API).</summary>
    public List<CopilotAgentTask> AgentTasks { get; set; } = [];
    /// <summary>Why the agent tasks could not be read (e.g. the token lacks "Agent tasks: Read"); the cost is then estimated.</summary>
    public string? AgentTasksError { get; set; }

    [JsonIgnore] private IEnumerable<CopilotAgentSession> AgentSessions => AgentTasks.SelectMany(t => t.Sessions);

    /// <summary>True if every agent session reported its AI credits — the cost is then measured, not estimated.</summary>
    public bool HasMeasuredCost => AgentSessions.Any() && AgentSessions.All(s => s.AiCredits is not null);
    /// <summary>AI credits of all agent sessions, as reported by GitHub per session (null unless <see cref="HasMeasuredCost"/>).</summary>
    public decimal? MeasuredAiCredits => HasMeasuredCost ? AgentSessions.Sum(s => s.AiCredits!.Value) : null;
    public decimal? MeasuredGrossUsd => MeasuredAiCredits is { } credits ? Math.Round(credits * CopilotAgentSession.UsdPerAiCredit, 4) : null;

    /// <summary>
    /// Share of the cloud-agent AI-credit cost used during the run (or, if not available, the whole day),
    /// split by session minutes over the GlitchPilot sessions of the run. Only for issues without
    /// <see cref="HasMeasuredCost"/>; an upper bound if other agent sessions ran at the same time.
    /// </summary>
    public decimal? EstimatedGrossUsd { get; set; }
    public decimal? EstimatedAiCredits { get; set; }
    /// <summary>"measured" (agent sessions), "estimated" (billing split by minutes), or null (unknown).</summary>
    public string? CostSource { get; set; }

    /// <summary>The cost shown in the email: measured if available, otherwise the estimate.</summary>
    [JsonIgnore] public decimal? CostUsd => HasMeasuredCost ? MeasuredGrossUsd : EstimatedGrossUsd;
    [JsonIgnore] public decimal? CostAiCredits => HasMeasuredCost ? MeasuredAiCredits : EstimatedAiCredits;

    [JsonIgnore] public bool IsFinished => Status is "completed" or "error";
}

/// <summary>A Copilot cloud agent task (Agent Tasks API) — one per PR, with one session per run of the agent.</summary>
public sealed class CopilotAgentTask
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>queued, in_progress, completed, failed, idle, waiting_for_user, timed_out or cancelled.</summary>
    public string State { get; set; } = "";
    public string? Url { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    /// <summary>Database id of the task's pull request (not the PR number).</summary>
    public long? PullRequestId { get; set; }
    public string? HeadBranch { get; set; }
    public List<CopilotAgentSession> Sessions { get; set; } = [];

    [JsonIgnore] public bool IsActive => State is "queued" or "in_progress";
}

public sealed class CopilotAgentSession
{
    /// <summary>Price of one AI credit (the billing API reports pricePerUnit 0.01 for Copilot AI credits).</summary>
    public const decimal UsdPerAiCredit = 0.01m;
    /// <summary>The Agent Tasks API reports usage.amount in nano AI credits (verified against the billing API, 2026-11).</summary>
    public const decimal NanoPerAiCredit = 1_000_000_000m;

    public string Id { get; set; } = "";
    public string? Model { get; set; }
    public string State { get; set; } = "";
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public double? DurationMinutes { get; set; }
    /// <summary>ai_credits or premium_requests; null if GitHub reported no usage for the session.</summary>
    public string? UsageType { get; set; }
    /// <summary>usage.amount as reported by GitHub (nano AI credits for ai_credits).</summary>
    public double? UsageAmount { get; set; }
    public decimal? AiCredits { get; set; }
    public string? Error { get; set; }
}

public sealed class CopilotPullRequest
{
    /// <summary>Database id (matches <see cref="CopilotAgentTask.PullRequestId"/>).</summary>
    public long Id { get; set; }
    public int Number { get; set; }
    public string Url { get; set; } = "";
    public string State { get; set; } = "";
    public bool Draft { get; set; }
    public bool Merged { get; set; }
    public string HeadBranch { get; set; } = "";
    public string? Author { get; set; }
}

/// <summary>One Copilot agent workflow run (a session; follow-up comments start further sessions).</summary>
public sealed class CopilotSession
{
    public long WorkflowRunId { get; set; }
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Conclusion { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public double? DurationMinutes { get; set; }
    public string Url { get; set; } = "";
}

/// <summary>AI-credit / premium-request usage of one UTC day from the GitHub billing API.</summary>
public sealed class CopilotBillingDay
{
    public DateOnly Day { get; set; }
    /// <summary>ai_credit or premium_request — whichever report the account has.</summary>
    public string? Source { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
    public string? Error { get; set; }
    public List<BillingUsageItem> Items { get; set; } = [];

    public decimal CopilotGrossUsd => Items.Where(i => i.IsCopilot).Sum(i => i.GrossAmount);
    public decimal CopilotNetUsd => Items.Where(i => i.IsCopilot).Sum(i => i.NetAmount);
    public decimal AgentGrossUsd => Items.Where(i => i.IsAgent).Sum(i => i.GrossAmount);
    public decimal AgentNetUsd => Items.Where(i => i.IsAgent).Sum(i => i.NetAmount);
    public decimal AgentGrossQuantity => Items.Where(i => i.IsAgent).Sum(i => i.GrossQuantity);

    /// <summary>
    /// Usage added between two snapshots of the same day (per product / SKU / model / unit; never negative),
    /// or null if they are not comparable: different day or report type, or one of them failed.
    /// </summary>
    public static CopilotBillingDay? Delta(CopilotBillingDay? before, CopilotBillingDay? after)
    {
        if (before is null || after is null || before.Error is not null || after.Error is not null
            || before.Day != after.Day)
            return null;
        // An empty "before" (nothing used yet that day) is comparable whatever report type it came from
        if (before.Items.Count > 0 && before.Source != after.Source) return null;

        static (string, string, string, string) Key(BillingUsageItem i) =>
            (i.Product.ToLowerInvariant(), i.Sku.ToLowerInvariant(), i.Model?.ToLowerInvariant() ?? "", i.UnitType.ToLowerInvariant());

        var earlier = before.Items.GroupBy(Key).ToDictionary(g => g.Key, g => g.ToList());
        var items = new List<BillingUsageItem>();
        foreach (var group in after.Items.GroupBy(Key))
        {
            var now = group.ToList();
            var was = earlier.GetValueOrDefault(group.Key) ?? [];
            decimal Diff(Func<BillingUsageItem, decimal> f) => Math.Max(0, now.Sum(f) - was.Sum(f));

            var item = new BillingUsageItem
            {
                Product = now[0].Product,
                Sku = now[0].Sku,
                Model = now[0].Model,
                UnitType = now[0].UnitType,
                PricePerUnit = now[0].PricePerUnit,
                GrossQuantity = Diff(i => i.GrossQuantity),
                GrossAmount = Diff(i => i.GrossAmount),
                DiscountQuantity = Diff(i => i.DiscountQuantity),
                DiscountAmount = Diff(i => i.DiscountAmount),
                NetQuantity = Diff(i => i.NetQuantity),
                NetAmount = Diff(i => i.NetAmount),
            };
            if (item.GrossQuantity > 0 || item.GrossAmount > 0 || item.NetAmount > 0)
                items.Add(item);
        }

        return new CopilotBillingDay
        {
            Day = after.Day,
            Source = after.Source,
            FetchedAt = after.FetchedAt,
            Items = items,
        };
    }
}

public sealed class BillingUsageItem
{
    public string Product { get; set; } = "";
    public string Sku { get; set; } = "";
    public string? Model { get; set; }
    public string UnitType { get; set; } = "";
    public decimal PricePerUnit { get; set; }
    public decimal GrossQuantity { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal DiscountQuantity { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal NetQuantity { get; set; }
    public decimal NetAmount { get; set; }

    [JsonIgnore] public bool IsCopilot => Product.Contains("copilot", StringComparison.OrdinalIgnoreCase);
    /// <summary>Cloud / coding agent SKUs (e.g. "cloud agent AI credits").</summary>
    [JsonIgnore] public bool IsAgent => Sku.Contains("agent", StringComparison.OrdinalIgnoreCase);
}
