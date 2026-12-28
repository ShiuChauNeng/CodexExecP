
namespace CodexClient.Security;

/// <summary>
/// Codex Security 程序樹的私有提交記憶體超過設定門檻。
/// </summary>
public sealed class SecurityMemoryLimitExceededException : Exception
{
    public long CurrentMemoryBytes { get; }

    public long MaxMemoryBytes { get; }

    public SecurityMemoryLimitExceededException(
        long currentMemoryBytes,
        long maxMemoryBytes)
        : base(
            $"Codex Security private memory limit exceeded. " +
            $"Current: {currentMemoryBytes / 1024d / 1024d:F2} MiB, " +
            $"Limit: {maxMemoryBytes / 1024d / 1024d:F2} MiB.")
    {
        CurrentMemoryBytes = currentMemoryBytes;
        MaxMemoryBytes = maxMemoryBytes;
    }
}
