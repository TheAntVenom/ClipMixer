using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using AntVenomClipMixer.Models;

namespace AntVenomClipMixer.Services;

public static class ProcessLauncher
{
    /// <summary>
    /// Trust-First Primary Workflow: Copies exact FFmpeg script to clipboard and opens cmd.exe in output directory.
    /// </summary>
    public static void CopyAndOpenCmd(string commandText, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(commandText)) return;
        Clipboard.SetText(commandText);

        string safeDir = Directory.Exists(workingDirectory)
            ? workingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/K cd /d \"{safeDir}\"",
            UseShellExecute = true
        };
        Process.Start(psi);
    }

    public static bool OpenFolderInExplorer(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return false;
        string expanded = Environment.ExpandEnvironmentVariables(folderPath.Trim().Trim('"'));
        if (!Directory.Exists(expanded)) return false;
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{expanded}\"",
            UseShellExecute = true
        });
        return true;
    }

    public static void OpenAppDataConfigFolder()
    {
        string dir = AppSettings.GetAppDataDir();
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{dir}\"",
            UseShellExecute = true
        });
    }

    public static void OpenVideoFileInDefaultPlayer(string filePath)
    {
        if (!File.Exists(filePath)) return;
        Process.Start(new ProcessStartInfo
        {
            FileName = filePath,
            UseShellExecute = true
        });
    }

    /// <summary>
    /// Reads stream chunks splitting on BOTH '\r' and '\n' so FFmpeg's -stats carriage-return
    /// progress lines stream live sub-second updates to the UI instead of buffering until completion!
    /// </summary>
    private static async Task ReadStreamWithCarriageReturnsAsync(
        StreamReader reader,
        Action<string> onOutputLine)
    {
        char[] buffer = new char[256];
        var sb = new StringBuilder();
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    char c = buffer[i];
                    if (c == '\r' || c == '\n')
                    {
                        if (sb.Length > 0)
                        {
                            string line = sb.ToString().Trim();
                            sb.Clear();
                            if (!string.IsNullOrEmpty(line))
                                onOutputLine(line);
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
            }
            if (sb.Length > 0)
            {
                string tail = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(tail))
                    onOutputLine(tail);
            }
        }
        catch { /* Stream closed on cancellation */ }
    }

    /// <summary>
    /// Optional Secondary Workflow: Runs the displayed prompt directly with real-time progress callbacks.
    /// </summary>
    public static async Task<int> RunCommandDirectlyAsync(
        string fullCommandLine,
        string workingDirectory,
        Action<string> onOutputLine,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/C \"{fullCommandLine}\"",
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.Start();
        proc.StandardInput.Close(); // Nobody can answer an FFmpeg prompt in a hidden window, so never let it wait

        Task outTask = ReadStreamWithCarriageReturnsAsync(proc.StandardOutput, onOutputLine);
        Task errTask = ReadStreamWithCarriageReturnsAsync(proc.StandardError, onOutputLine);

        try
        {
            await proc.WaitForExitAsync(ct);
            await Task.WhenAll(outTask, errTask);
            return proc.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return -1;
        }
    }
}
