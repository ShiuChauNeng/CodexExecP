using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexClient.AppServer.Workflows.ConsoleUI;

/// <summary>
/// 優先使用 App Server 的動作分類。僅辨識已知命令及靜態路徑，不執行腳本或展開變數。
/// </summary>
internal static class CommandActivitySummary
{
    private const string Generic = "執行命令";
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Shell = new(
        """^(?:"[^"]*\\(?:pwsh|powershell)(?:\.exe)?"|'[^']*\\(?:pwsh|powershell)(?:\.exe)?'|(?:\S*[\\/])?(?:pwsh|powershell)(?:\.exe)?)\s+(?:-(?:NoProfile|NoLogo|NonInteractive)\s+)*-(?:Command|c)\s+""", IgnoreCase);
    private static readonly Regex PathCondition = new(@"^if\s*\(\s*Test-Path\s+", IgnoreCase);
    private static readonly Regex FileMethod = new(
        @"^(?:\$\w+\s*=\s*)?\[(?:System\.)?IO\.File\]::(WriteAllText|WriteAllLines|AppendAllText|ReadAllText|ReadAllLines|Exists|Delete)\s*\(\s*(?:\(Join-Path\s+\(Get-Location\)\s+)?", IgnoreCase);
    private static readonly Regex PathArgument = new(
        """^(?:-(?:Raw|Force|Recurse|NoNewline|File|Directory)\s+)*(?:-(?:LiteralPath|Path)\s+)?(?:'([^']+)'|"([^"]+)"|([^\s'",()]+))(?=$|[\s,)])""", IgnoreCase);

    internal static string Describe(JsonElement item)
    {
        var summaries = new List<string>();
        if (item.TryGetProperty("commandActions", out var actions) && actions.ValueKind == JsonValueKind.Array)
        {
            foreach (var action in actions.EnumerateArray())
            {
                if (action.ValueKind != JsonValueKind.Object) continue;
                switch (StepActivityLog.Text(action, "type"))
                {
                    case "read":
                        summaries.Add(WithPath("讀取檔案", StepActivityLog.Text(action, "path") ?? StepActivityLog.Text(action, "name")));
                        break;
                    case "listFiles":
                        summaries.Add("列出檔案");
                        break;
                    case "search":
                        summaries.Add("搜尋檔案");
                        break;
                    default:
                        AddCommands(StepActivityLog.Text(action, "command"), summaries);
                        break;
                }
            }
        }
        if (summaries.Count == 0) AddCommands(StepActivityLog.Text(item, "command"), summaries);
        return summaries.Count switch
        {
            0 => Generic,
            1 => summaries[0],
            2 => $"{summaries[0]}、{summaries[1]}",
            _ => $"{summaries[0]}、{summaries[1]} 等 {summaries.Count} 個動作"
        };
    }

    private static void AddCommands(string? command, List<string> summaries)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > 65536) return;
        string script = command.Trim();
        var shell = Shell.Match(script);
        if (shell.Success)
        {
            script = script[shell.Length..];
            if (script.Length >= 2 && script[0] is '"' or '\'' && script[^1] == script[0])
            {
                script = script[1..^1];
            }
        }
        foreach (string part in Statements(script))
        {
            string? summary = DescribeStatement(part);
            if (summary is not null) summaries.Add(summary);
        }
    }

    // 避免把寫入值、註解和 PowerShell 多行字串裡的範例命令當成實際操作。
    private static IEnumerable<string> Statements(string script)
    {
        int start = 0;
        int blockDepth = 0;
        char quote = '\0';
        for (int i = 0; i < script.Length; i++)
        {
            char c = script[i];
            if (c == '`' && quote != '\'') { i++; continue; }
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'')
            {
                if (i > 0 && script[i - 1] == '@' && i + 1 < script.Length && script[i + 1] is '\r' or '\n')
                {
                    int end = script.IndexOf($"\n{c}@", i + 1, StringComparison.Ordinal);
                    if (end < 0) yield break;
                    i = end + 2;
                }
                else quote = c;
                continue;
            }
            if (c == '#' && blockDepth > 0)
            {
                i = script.IndexOf('\n', i);
                if (i < 0) yield break;
                continue;
            }
            if (c == '<' && i + 1 < script.Length && script[i + 1] == '#')
            {
                int end = script.IndexOf("#>", i + 2, StringComparison.Ordinal);
                if (end < 0) yield break;
                i = end + 1;
                continue;
            }
            // 不推測條件分支、迴圈或函式內部是否執行。
            if (c == '{') blockDepth++;
            if (c == '}' && blockDepth > 0) blockDepth--;
            if (blockDepth > 0) continue;
            if (c is not (';' or '\n' or '|' or '#')) continue;
            if (i > start) yield return script[start..i].Trim();
            if (c == '#')
            {
                i = script.IndexOf('\n', i);
                if (i < 0) yield break;
            }
            start = i + 1;
        }
        if (blockDepth == 0 && quote == '\0' && start < script.Length) yield return script[start..].Trim();
    }

    private static string? DescribeStatement(string part)
    {
        if (part.Length == 0) return null;
        var method = FileMethod.Match(part);
        if (method.Success)
        {
            string label = method.Groups[1].Value.ToLowerInvariant() switch
            {
                "readalltext" or "readalllines" => "讀取檔案",
                "appendalltext" => "附加檔案內容",
                "exists" => "檢查路徑",
                "delete" => "刪除檔案",
                _ => "寫入檔案"
            };
            return DescribePath(label, part[method.Length..]);
        }

        var condition = PathCondition.Match(part);
        if (condition.Success)
        {
            return DescribePath("檢查路徑", part[condition.Length..]);
        }

        int split = part.IndexOfAny([' ', '\t', '\r']);
        string name = (split < 0 ? part : part[..split]).ToLowerInvariant();
        string args = split < 0 ? "" : part[split..].TrimStart();
        return name switch
        {
            "get-content" => DescribePath("讀取檔案", args),
            "set-content" => DescribePath("寫入檔案", args),
            "add-content" => DescribePath("附加檔案內容", args),
            "test-path" => DescribePath("檢查路徑", args),
            "get-item" => DescribePath("查看項目", args),
            "get-childitem" => DescribePath("列出檔案", args),
            "new-item" => DescribePath("建立項目", args),
            "remove-item" => DescribePath("刪除項目", args),
            "select-string" => "搜尋文字",
            "rg" or "rg.exe" => "搜尋程式碼",
            "get-location" => "查看目前目錄",
            "dotnet" or "dotnet.exe" => Verb("dotnet", args, ["build", "test", "run"]),
            "git" or "git.exe" => Verb("git", args, ["status", "diff"]),
            _ => null
        };
    }

    private static string Verb(string tool, string args, string[] allowed)
    {
        foreach (string verb in allowed)
        {
            if (args.StartsWith(verb, StringComparison.OrdinalIgnoreCase) &&
                (args.Length == verb.Length || char.IsWhiteSpace(args[verb.Length])))
                return $"執行 {tool} {verb}";
        }
        return $"執行 {tool}";
    }

    private static string DescribePath(string label, string args)
    {
        var match = PathArgument.Match(args);
        if (!match.Success) return label;
        string path = match.Groups[1].Value + match.Groups[2].Value + match.Groups[3].Value;
        return WithPath(label, path);
    }

    private static string WithPath(string label, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('-') ||
            path.IndexOfAny(['$', '`', '*', '?', '=', '\n', '\r', '|', '<', '>']) >= 0 ||
            path.Contains("://", StringComparison.Ordinal)) return label;
        string file = StepActivityLog.FileName(path);
        return file.Length == 0 ? label : $"{label} {file}";
    }
}
