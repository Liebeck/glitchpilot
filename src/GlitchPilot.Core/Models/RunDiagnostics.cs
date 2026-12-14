namespace GlitchPilot.Core.Models;

/// <summary>
/// What GlitchPilot decided for one GlitchTip error, stored in the run JSON so the triage can be
/// evaluated later (e.g. which errors were dismissed, and why).
/// </summary>
public sealed class ErrorDecision
{
    public string ErrorId { get; set; } = "";
    /// <summary>Title as reported by GlitchTip (not the AI-written issue title).</summary>
    public string ErrorTitle { get; set; } = "";
    public string? Source { get; set; }
    public string? Endpoint { get; set; }
    public int Occurrences { get; set; }
    public string? FirstSeen { get; set; }
    public string? LastSeen { get; set; }
    public string? Environment { get; set; }
    public string? Release { get; set; }

    public bool RequiresAction { get; set; }
    public string Priority { get; set; } = "";
    public string ErrorType { get; set; } = "";
    public string Explanation { get; set; } = "";
    public string RecommendedAction { get; set; } = "";
    public string IssueTitle { get; set; } = "";
    /// <summary>Set when the AI could not classify the error; the error was then dismissed by default.</summary>
    public string? ClassificationError { get; set; }

    /// <summary>filed, dismissed, merged, known, or failed.</summary>
    public string Outcome { get; set; } = "";
    public int? IssueNumber { get; set; }
    /// <summary>Error ID of the primary error this one was merged into.</summary>
    public string? MergedInto { get; set; }
    public string? MergeReason { get; set; }
    public int? DuplicateOfNumber { get; set; }
    public string? DuplicateReason { get; set; }
    public string? GitHubError { get; set; }
}

/// <summary>One call to Azure OpenAI: what it was for, what it cost in tokens, and what came back.</summary>
public sealed class AiCall
{
    public DateTimeOffset At { get; set; }
    /// <summary>e.g. "classify #1993", "group duplicates", "match open work".</summary>
    public string Purpose { get; set; } = "";
    public string? Model { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public int? ReasoningTokens { get; set; }
    public long DurationMs { get; set; }
    public string? FinishReason { get; set; }
    /// <summary>The model's answer, cut off after <see cref="AiCallLog.MaxResponseChars"/> characters.</summary>
    public string? Response { get; set; }
    public string? Error { get; set; }
}

/// <summary>Delivery state of one triage email, kept in the completed run JSON (without the body).</summary>
public sealed class EmailDelivery
{
    public string ProjectSlug { get; set; } = "";
    public string Subject { get; set; } = "";
    public bool Sent { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public string? LastError { get; set; }
}
