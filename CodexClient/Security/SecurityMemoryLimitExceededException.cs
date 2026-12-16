
namespace CodexClient.Security;

/// <summary>
/// Codex Security Process Tree 超過設定的記憶體門檻。
/// </summary>
public sealed class SecurityMemoryLimitExceededException : Exception
{
    public long CurrentMemoryBytes { get; }

    public long MaxMemoryBytes { get; }

    public SecurityMemoryLimitExceededException(
        long currentMemoryBytes,
        long maxMemoryBytes)
        : base(
            $"Codex Security memory limit exceeded. " +
            $"Current: {currentMemoryBytes / 1024d / 1024d:F2} MB, " +
            $"Limit: {maxMemoryBytes / 1024d / 1024d:F2} MB.")
    {
        CurrentMemoryBytes = currentMemoryBytes;
        MaxMemoryBytes = maxMemoryBytes;
    }
}
