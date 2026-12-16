
namespace CodexClient.Security;

/// <summary>
/// 表示 CLI 的結束代碼、輸出檔案、執行時間與記憶體使用量。
/// 結束代碼不代表安全檢查結論。
/// </summary>
public sealed record SecurityExecutionResult(
    int ExitCode,
    string StandardOutputPath,
    string StandardErrorPath,
    TimeSpan Duration,
    string OutputDirectory,
    long PeakMemoryBytes)
{
    /// <summary>
    /// 僅表示程序以代碼 0 結束，不能據此判定安全檢查通過。
    /// </summary>
    public bool ProcessSucceeded => ExitCode == 0;

    public bool IsSuccess => ProcessSucceeded;

    /// <summary>
    /// 定期採樣取得的 Process Tree 記憶體峰值。
    /// </summary>
    public double PeakMemoryMB =>
        PeakMemoryBytes / 1024d / 1024d;

    public double PeakMemoryGB =>
        PeakMemoryBytes / 1024d / 1024d / 1024d;
}
