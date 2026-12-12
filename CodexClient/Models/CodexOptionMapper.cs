namespace CodexClient.Models;

internal static class CodexOptionMapper
{
    internal static string ToValue(CodexReasoningEffort effort) => effort switch
    {
        CodexReasoningEffort.Minimal => "minimal",
        CodexReasoningEffort.Low => "low",
        CodexReasoningEffort.Medium => "medium",
        CodexReasoningEffort.High => "high",
        CodexReasoningEffort.XHigh => "xhigh",
        _ => throw new ArgumentOutOfRangeException("ReasoningEffort")
    };

    internal static string ToValue(CodexServiceTier tier) => tier switch
    {
        CodexServiceTier.Standard => "default",
        CodexServiceTier.Fast => "fast",
        _ => throw new ArgumentOutOfRangeException("ServiceTier")
    };
}
