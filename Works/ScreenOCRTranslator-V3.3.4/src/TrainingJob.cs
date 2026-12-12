#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace ScreenOCRTranslator.DetectionTraining;

internal sealed class TrainingJob(string environment, string script, string logDirectory, string[] arguments)
{
    private Process? process;

    // 用參數陣列執行同一套 CLI。兩個串流分別保存，視窗只顯示近期日誌。
    public async Task<int> RunAsync(Action<string, bool> line)
    {
        string python = Path.Combine(environment, "venv", "Scripts", "python.exe");
        if (!File.Exists(python) || !File.Exists(script))
            throw new FileNotFoundException("找不到獨立 Python 或 det_tool.py。請先執行安裝入口。");
        string[] args = ["-X", "utf8", "-B", script, "--env", environment, .. arguments];
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = Path.GetDirectoryName(script)!,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment["PYTHONUNBUFFERED"] = "1";
        start.Environment["OMP_NUM_THREADS"] = Environment.GetEnvironmentVariable("SCREENOCR_POST_OMP_ONE") == "1" ? "1" : "2";
        start.Environment["OPENBLAS_NUM_THREADS"] = "2";
        string jobName = @"Local\ScreenOCRTraining-" + Guid.NewGuid().ToString("N");
        start.Environment["SCREENOCR_TRAINING_JOB"] = jobName;
        using var limit = TrainingProcessLimit.Create(jobName);
        Directory.CreateDirectory(logDirectory);
        TrainingProject.SaveJson(Path.Combine(logDirectory, "command.json"), new { executable = python, arguments = args, working_directory = start.WorkingDirectory });
        using var child = new Process { StartInfo = start };
        var started = DateTimeOffset.Now;
        if (!child.Start())
            throw new InvalidOperationException("無法啟動 Python。");
        process = child;
        try
        {
            try { TrainingProcessLimit.Assign(limit, child.SafeHandle); }
            catch (System.ComponentModel.Win32Exception) when (child.HasExited) { }
            catch
            {
                Kill();
                throw;
            }
            if (!child.HasExited)
            {
                try { child.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { } // 已快速退出。
            }
            FinalHourProbe.AttachWorker(child);
            if (FinalHourProbe.Enabled) FinalHourJobProbe.Attach(limit);
            Task stdout = ReadPipe(child.StandardOutput, "stdout.log", false, line);
            Task stderr = ReadPipe(child.StandardError, "stderr.log", true, line);
            await Task.WhenAll(child.WaitForExitAsync(), stdout, stderr);
            int exit = child.ExitCode;
            TrainingProject.SaveJson(Path.Combine(logDirectory, "process.json"), new
            {
                pid = child.Id, exit_code = exit, started_at = started, ended_at = DateTimeOffset.Now
            });
            return exit;
        }
        finally { FinalHourJobProbe.Attach(null); FinalHourProbe.DetachWorker(); process = null; }
    }

    public bool Kill()
    {
        if (process is not { HasExited: false } child) return false;
        child.Kill(entireProcessTree: true);
        return true;
    }

    private async Task ReadPipe(StreamReader pipe, string filename, bool error, Action<string, bool> line)
    {
        try
        {
            await using var log = new StreamWriter(Path.Combine(logDirectory, filename), false, new UTF8Encoding(false)) { AutoFlush = true };
            while (await pipe.ReadLineAsync() is { } value)
            {
                await log.WriteLineAsync(value);
                line(value, error);
            }
        }
        catch
        {
            try { Kill(); } catch (InvalidOperationException) { }
            throw;
        }
    }
}
