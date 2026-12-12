using System.Diagnostics;
using System.Text;

namespace CodexClient.Internal;

internal static class CodexProcessFactory
{
    /// <summary>
    /// 驗證指定的 Codex 執行檔路徑；未指定時搜尋 PATH 中的執行檔。
    /// </summary>
    public static string ResolveExecutable(string? executablePath = null)
    {
        if (executablePath is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
            string fullPath = Path.GetFullPath(executablePath);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("找不到指定的 Codex 執行檔。", fullPath);
            }

            return fullPath;
        }

        string[] fileNames = OperatingSystem.IsWindows() ? ["codex.exe", "codex.cmd"] : ["codex"];

        string pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

        foreach (string entry in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string directory = entry.Trim('"');

            if (!Path.IsPathFullyQualified(directory))
            {
                continue;
            }

            foreach (string fileName in fileNames)
            {
                string candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        throw new FileNotFoundException("找不到 Codex。請確認已安裝並將執行檔目錄加入 PATH，" + "或透過 executablePath 指定完整路徑。");
    }

    /// <summary>
    /// 建立重新導向標準輸入、輸出與錯誤的 UTF-8 程序啟動設定。
    /// </summary>
    public static ProcessStartInfo CreateStartInfo(string executablePath, string? workingDirectory = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            CreateNoWindow = true
        };

        if (workingDirectory is not null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        return startInfo;
    }
}
