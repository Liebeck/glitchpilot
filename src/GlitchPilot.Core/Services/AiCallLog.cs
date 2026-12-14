using GlitchPilot.Core.Models;

namespace GlitchPilot.Core.Services;

/// <summary>
/// Collects the Azure OpenAI calls of one triage run. The collector and the purpose of the current call
/// flow with the async context, so the services need no extra parameters and calls outside a run
/// (e.g. the "Create GitHub issue" button) are simply not collected.
/// </summary>
public static class AiCallLog
{
    public const int MaxResponseChars = 8000;

    private static readonly AsyncLocal<List<AiCall>?> s_calls = new();
    private static readonly AsyncLocal<string?> s_purpose = new();

    /// <summary>Starts collecting into <paramref name="calls"/> until the returned scope is disposed.</summary>
    public static IDisposable Collect(List<AiCall> calls)
    {
        var previous = s_calls.Value;
        s_calls.Value = calls;
        return new Scope(() => s_calls.Value = previous);
    }

    /// <summary>Labels the calls made until the returned scope is disposed.</summary>
    public static IDisposable Purpose(string purpose)
    {
        var previous = s_purpose.Value;
        s_purpose.Value = purpose;
        return new Scope(() => s_purpose.Value = previous);
    }

    public static string CurrentPurpose => s_purpose.Value ?? "unlabelled";

    public static void Record(AiCall call)
    {
        if (call.Response is { Length: > MaxResponseChars } r)
            call.Response = r[..MaxResponseChars] + " …(truncated)";
        var calls = s_calls.Value;
        if (calls is null) return;
        lock (calls) calls.Add(call);
    }

    private sealed class Scope(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
