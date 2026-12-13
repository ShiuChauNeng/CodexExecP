using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CodexClient.AppServer.Internal;

/// <summary>
/// 收集單一回合的通知、回答與診斷；不啟動請求、不取消或釋放連線。
/// </summary>
internal sealed class AppServerTurnCollector : IDisposable
{
    internal Action<JsonElement, bool>? ItemActivity { get; init; }
    private readonly TimeSpan _missingIdTimeout;
    private Timer? _missingIdTimer;
    private long _lastActivity;
    private bool _disposed;
    private readonly string _threadId;
    private readonly ILogger _logger;
    private readonly Func<string> _getStandardError;
    private readonly Action<AppServerTurnDiagnostics> _publishDiagnostics;
    private readonly object _sync = new();
    private readonly List<(string TurnId, AppServerEvent Notification)> _earlyNotifications = [];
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
        Action<AppServerTurnDiagnostics> publishDiagnostics, TimeSpan? missingIdTimeout = null)
    {
        _missingIdTimeout = missingIdTimeout ?? TimeSpan.FromMinutes(5);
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
        ArgumentException.ThrowIfNullOrWhiteSpace(turnId);
        lock (_sync)
        {
            TurnId = turnId;
            _publishDiagnostics(Snapshot());
            foreach (var early in _earlyNotifications)
            {
                if (early.TurnId == turnId)
                {
                    Collect(early.Notification);
                }
            }
            _earlyNotifications.Clear();
            ResetIdleTimeout();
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
    /// 依 thread 與 turn 隔離通知。啟動回應抵達前先保存通知，確認回合後依序處理。
    /// </summary>
    internal void HandleNotification(AppServerEvent notification)
    {
        JsonElement parameters = notification.Params;
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("threadId", out var threadValue) ||
            threadValue.ValueKind != JsonValueKind.String || threadValue.GetString() != _threadId)
        {
            return;
        }

        JsonElement id;
        if (notification.Method == "turn/completed")
        {
            if (!parameters.TryGetProperty("turn", out var turn) || turn.ValueKind != JsonValueKind.Object ||
                !turn.TryGetProperty("id", out id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
            {
                WatchForValidCompletion();
                return;
            }
        }
        else if (!parameters.TryGetProperty("turnId", out id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
        {
            return;
        }

        string turnId = id.GetString()!;
        lock (_sync)
        {
            // 其他同回合通知（例如命令輸出）只更新活動時間，不保存內容。
            if (notification.Method is not ("item/started" or "item/completed" or "item/agentMessage/delta" or "error" or "turn/completed"))
            {
                if (turnId == TurnId)
                {
                    ResetIdleTimeout();
                }
                return;
            }
            if (TurnId is null)
            {
                _earlyNotifications.Add((turnId, new AppServerEvent(notification.Method, parameters.Clone())));
            }
            else if (turnId == TurnId)
            {
                Collect(notification);
            }
        }
    }

    /// <summary>
    /// 無法歸屬的完成通知只啟動閒置逾時，重複異常通知不延長等待。
    /// </summary>
    private void WatchForValidCompletion()
    {
        lock (_sync)
        {
            if (_disposed || Completion.IsCompleted || _missingIdTimer is not null)
            {
                return;
            }
            _logger.LogWarning("Ignoring turn/completed without a valid turn ID on thread {ThreadId}", _threadId);
            _missingIdTimer = new Timer(_ => CheckIdleTimeout(), null, Timeout.Infinite, Timeout.Infinite);
            ResetIdleTimeout();
        }
    }

    /// <summary>
    /// 在同步鎖內更新已確認回合的最後活動時間。
    /// </summary>
    private void ResetIdleTimeout()
    {
        if (_missingIdTimer is null || TurnId is null || Completion.IsCompleted)
        {
            return;
        }
        _lastActivity = Stopwatch.GetTimestamp();
        _missingIdTimer.Change(_missingIdTimeout, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// 重新核對閒置時間，避免已排入佇列的舊回呼誤判逾時。
    /// </summary>
    internal void CheckIdleTimeout()
    {
        lock (_sync)
        {
            if (_missingIdTimer is null || TurnId is null || Completion.IsCompleted)
            {
                return;
            }
            TimeSpan remaining = _missingIdTimeout - Stopwatch.GetElapsedTime(_lastActivity);
            if (remaining > TimeSpan.Zero)
            {
                _missingIdTimer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
                return;
            }
            _completion.TrySetException(new TimeoutException("No matching Turn completion after a notification without a Turn ID."));
        }
    }

    /// <summary>
    /// 在同步鎖內處理已確認屬於本回合的通知，完成後不再修改回覆與診斷。
    /// </summary>
    private void Collect(AppServerEvent notification)
    {
        if (Completion.IsCompleted)
        {
            return;
        }
        ResetIdleTimeout();
        JsonElement parameters = notification.Params;
        switch (notification.Method)
        {
            case "item/started":
            case "item/completed":
                if (parameters.TryGetProperty("item", out var item))
                {
                    CollectItem(item, notification.Method == "item/completed");
                }
                break;
            case "error":
                _logger.LogWarning("Codex reported an error event. Details: {Details}", parameters);
                _errors.Add(parameters.Clone());
                _publishDiagnostics(Snapshot());
                break;
            case "item/agentMessage/delta":
                if (parameters.TryGetProperty("delta", out var delta))
                {
                    _response.Append(delta.GetString());
                }
                break;
            case "turn/completed":
                _completion.TrySetResult(parameters.GetProperty("turn").Clone());
                break;
        }
    }

    private void CollectItem(JsonElement item, bool completed)
    {
        if (completed)
        {
            _items.Add(item.Clone());
            _publishDiagnostics(Snapshot());
        }

        if (!item.TryGetProperty("type", out var type))
        {
            return;
        }

        ItemActivity?.Invoke(item, completed);
        switch (type.GetString())
        {
            case "commandExecution":
                LogCommand(item, completed);
                break;
            case "agentMessage" when completed && item.TryGetProperty("text", out var text):
                _finalResponse = text.GetString();
                break;
        }
    }

    private void LogCommand(JsonElement item, bool completed)
    {
        string? itemId = item.TryGetProperty("id", out var id) ? id.GetString() : null;
        if (!completed)
        {
            _logger.LogInformation("Command started: {ItemId}, {Command}", itemId,
                item.TryGetProperty("command", out var command) ? command.GetString() : null);
        }
        else
        {
            _logger.LogInformation("Command completed: {ItemId}, ExitCode: {ExitCode}", itemId,
                item.TryGetProperty("exitCode", out var exitCode) ? exitCode.ToString() : null);
        }
    }

    /// <summary>
    /// 回合結束或取消後停止監看異常通知。
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _missingIdTimer?.Dispose();
            _missingIdTimer = null;
        }
    }
}
