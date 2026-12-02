namespace CodexClient.AppServer.Workflows;

/// <summary>
/// 驗收補查達上限後的處理方式。
/// </summary>
public enum InconclusiveLimitAction
{
    /// <summary>
    /// 依既有規則停止流程。
    /// </summary>
    Stop,
    /// <summary>
    /// 等待使用者決定補查、返回、豁免或停止。
    /// </summary>
    AskUser
}

/// <summary>
/// 使用者對無法判定驗收結果的處理選擇。
/// </summary>
public enum AcceptanceInterventionAction
{
    /// <summary>
    /// 補充說明後再驗收一次。
    /// </summary>
    RetryAcceptance = 1,
    /// <summary>
    /// 提供指示並返回指定的先前步驟。
    /// </summary>
    ReturnToStep = 2,
    /// <summary>
    /// 明確接受不確定性，豁免本次驗收。
    /// </summary>
    Waive = 3,
    /// <summary>
    /// 停止流程。
    /// </summary>
    Stop = 4
}

/// <summary>
/// 保留使用者的處理選擇、原始說明、返回目標與確認時間；不改寫 AI 原始驗收判定。
/// </summary>
public sealed record AppServerAcceptanceIntervention(
    AcceptanceInterventionAction Action, string Reason, string? TargetStep, DateTimeOffset ConfirmedAt);
