using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CodexClient.AppServer.Internal;

/// <summary>
/// 收集單一回合的通知、回答與診斷；不啟動請求、不取消或釋放連線。
/// </summary>
internal sealed class AppServerTurnCollector
{
    private readonly string _threadId;
    private readonly ILogger _logger;
    private readonly Func<string> _getStandardError;
    private readonly Action<AppServerTurnDiagnostics> _publishDiagnostics;
    private readonly object _sync = new();
    private readonly List<JsonElement> _items = [];
    private readonly List<JsonElement> _errors = [];
    private readonly StringBuilder _response = new();
    private readonly TaskCompletionSource<JsonElement> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _finalResponse;

    /// <summary>
    /// 已由 turn/start 回應確認的回合識別碼。
    /// </summary>
    internal string? TurnId { get; private set; }

    /// <summary>
    /// 收到 turn/completed 通知後完成的工作。
    /// </summary>
    internal Task<JsonElement> Completion => _completion.Task;

    /// <summary>
    /// 優先採用完整 agentMessage，未收到時使用累積的增量文字；於回合完成後讀取。
    /// </summary>
    internal string Response => _finalResponse ?? _response.ToString();

    /// <summary>
    /// 建立本次回合專用的收集器，沿用用戶端的記錄器及診斷發布方式。
    /// </summary>
    internal AppServerTurnCollector(string threadId, ILogger logger, Func<string> getStandardError,
        Action<AppServerTurnDiagnostics> publishDiagnostics)
    {
        _threadId = threadId;
        _logger = logger;
        _getStandardError = getStandardError;
        _publishDiagnostics = publishDiagnostics;
    }

    /// <summary>
    /// 記錄啟動回應中的回合識別碼，並發布目前的診斷快照。
    /// </summary>
    internal void SetTurnId(string turnId)
    {
        lock (_sync)
        {
            TurnId = turnId;
            _publishDiagnostics(Snapshot());
        }
    }

    /// <summary>
    /// 在同步鎖內取得已完成項目、錯誤與標準錯誤的唯讀快照。
    /// </summary>
    internal AppServerTurnDiagnostics Snapshot()
    {
        lock (_sync)
        {
            return new(_threadId, TurnId, Array.AsReadOnly(_items.ToArray()),
                Array.AsReadOnly(_errors.ToArray()), _getStandardError());
        }
    }

    /// <summary>
    /// 處理目前 thread 的通知，累積回覆、診斷與回合完成結果。
    /// </summary>
    internal void HandleNotification(AppServerEvent notification)
    {
        JsonElement parameters = notification.Params;
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("threadId", out var threadValue) ||
            threadValue.GetString() != _threadId)
        {
            return;
        }

        if (notification.Method == "item/completed" && parameters.TryGetProperty("item", out var completedItem))
        {
            lock (_sync)
            {
                _items.Add(completedItem.Clone());
                _publishDiagnostics(Snapshot());
            }
        }
        if (notification.Method == "error")
        {
            _logger.LogWarning("Codex reported an error event. Details: {Details}", parameters);
            lock (_sync)
            {
                _errors.Add(parameters.Clone());
                _publishDiagnostics(Snapshot());
            }
        }

        if (notification.Method is "item/started" or "item/completed" &&
            parameters.TryGetProperty("item", out var commandItem) &&
            commandItem.TryGetProperty("type", out var commandType) &&
            commandType.GetString() == "commandExecution")
        {
            string? itemId = commandItem.TryGetProperty("id", out var id) ? id.GetString() : null;
            if (notification.Method == "item/started")
            {
                _logger.LogInformation("Command started: {ItemId}, {Command}", itemId,
                    commandItem.TryGetProperty("command", out var command) ? command.GetString() : null);
            }
            else
            {
                _logger.LogInformation("Command completed: {ItemId}, ExitCode: {ExitCode}", itemId,
                    commandItem.TryGetProperty("exitCode", out var exitCode) ? exitCode.ToString() : null);
            }
        }

        if (notification.Method == "item/agentMessage/delta" && parameters.TryGetProperty("delta", out var delta))
        {
            _response.Append(delta.GetString());
        }

        if (notification.Method == "item/completed" &&
            parameters.TryGetProperty("item", out var item) &&
            item.TryGetProperty("type", out var itemType) &&
            itemType.GetString() == "agentMessage" &&
            item.TryGetProperty("text", out var text))
        {
            _finalResponse = text.GetString();
        }

        if (notification.Method == "turn/completed")
        {
            _completion.TrySetResult(parameters.GetProperty("turn").Clone());
        }
    }
}
