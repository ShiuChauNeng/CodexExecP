namespace CodexClient.AppServer.Workflows;

/// <summary>
/// 表示 Workflow 步驟需要使用者回答的輸入要求。
/// </summary>
/// <param name="StepName">提出要求的步驟名稱。</param>
/// <param name="ThreadId">提出要求的 thread 識別碼。</param>
/// <param name="TurnId">提出要求的 turn 識別碼。</param>
/// <param name="Message">模型提供的問題說明。</param>
/// <param name="Questions">需要使用者回答的問題。</param>
public sealed record AppServerWorkflowInputRequest(
    string StepName,
    string ThreadId,
    string TurnId,
    string Message,
    IReadOnlyList<string> Questions)
{
    internal IReadOnlyCollection<string> RequiredCriteria { get; init; } = [];

    /// <summary>
    /// 補查達上限的驗收結果；非 null 時回傳三個字串：選項 1 補查／2 返回／3 豁免／4 停止、說明、返回步驟。
    /// 除停止外均須填寫說明，僅返回需要目標名稱；不使用的欄位回傳空字串。
    /// </summary>
    public AppServerWorkflowStepResult? InconclusiveResult { get; init; }

    /// <summary>
    /// 人工處理時可返回的先前步驟名稱；一般問答為空。
    /// </summary>
    public IReadOnlyList<string> ReturnStepNames { get; init; } = [];

    /// <summary>
    /// 是否為互動步驟的下一個問題；為 true 時顯示 Message 中的回答，並接受一個空白字串結束討論。
    /// </summary>
    public bool IsDiscussion { get; init; }

    /// <summary>
    /// 是否為需求決策確認；為 true 時只有一個問題，回答 "1" 明確確認記錄、"2" 不記錄。
    /// </summary>
    public bool IsDecisionConfirmation { get; init; }

    /// <summary>
    /// 確認時要記錄的決策群組；一般問答為 null。
    /// </summary>
    public string? DecisionGroup { get; init; }
}
