using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using SottoAwA.Core;

namespace SottoAwA.Platform;

public static class PortableUpdate
{
    private const string EventPrefix = @"Local\SottoAwA.Update.";
    private static string Next => Path.Combine(AppContext.BaseDirectory, "SottoAwA.next.exe");
    private static string Backup => Path.Combine(AppContext.BaseDirectory, "SottoAwA.previous.exe");

    public static bool Supported
    {
        get
        {
#if PORTABLE_AOT
            return IsAppName(Path.GetFileName(Environment.ProcessPath));
#else
            return false;
#endif
        }
    }

    // Only replace our portable EXE or an official release filename in the same directory.
    private static bool IsAppName(string? name)
    {
        if (string.Equals(name, "SottoAwA.exe", StringComparison.OrdinalIgnoreCase)) return true;
        const string prefix = "SottoAwA-v";
        const string suffix = "-win-x64.exe";
        if (name is null || name.Length <= prefix.Length + suffix.Length ||
            !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return false;
        string tag = name[prefix.Length..^suffix.Length];
        return Version.TryParse(tag, out var version) && version.Build >= 0 && version.ToString(3) == tag;
    }

    public static void Start(string verifiedPath)
    {
        if (!Supported || verifiedPath != Next) throw new InvalidOperationException("请使用官方单文件版本安装更新");
        using var process = Process.Start(new ProcessStartInfo(Next)
        {
            UseShellExecute = false,
            ArgumentList = { "--finish-update", Environment.ProcessId.ToString(), Path.GetFileName(Environment.ProcessPath!) },
        }) ?? throw new InvalidOperationException("无法启动更新进程");
    }

    public static void SignalReady(string id)
    {
        if (!OperatingSystem.IsWindows() || !Guid.TryParseExact(id, "N", out _)) return;
        if (EventWaitHandle.TryOpenExisting(EventPrefix + id, out var ready))
        {
            using (ready) ready.Set();
        }
    }

    private static void StartAndWait(string app)
    {
        string id = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventPrefix + id);
        using var child = Process.Start(new ProcessStartInfo(app)
        {
            UseShellExecute = false, ArgumentList = { "--update-start", id },
        }) ?? throw new IOException("重启失败");
        var elapsed = Stopwatch.StartNew();
        while (!ready.WaitOne(100))
        {
            if (child.HasExited) throw new IOException("新版启动失败");
            if (elapsed.Elapsed < TimeSpan.FromSeconds(30)) continue;
            // Only the new child created above can be holding the replacement open.
            child.Kill();
            child.WaitForExit(5000);
            throw new TimeoutException("新版启动超时");
        }
    }

    public static int Finish(string parentId, string name)
    {
        if (!string.Equals(Environment.ProcessPath, Next, StringComparison.OrdinalIgnoreCase) || !IsAppName(name) ||
            !int.TryParse(parentId, out int pid) || pid <= 0) return 1;
        string app = Path.Combine(AppContext.BaseDirectory, name);
        string stage = app + ".install";
        try
        {
            try
            {
                using var parent = Process.GetProcessById(pid);
                if (!parent.HasExited && !string.Equals(parent.MainModule?.FileName, app, StringComparison.OrdinalIgnoreCase)) return 1;
                if (!parent.WaitForExit(30000)) return 2;
            }
            catch (ArgumentException) { /* Already exited. */ }
            File.Copy(Next, stage, overwrite: true);
            File.Replace(stage, app, Backup);
            try { StartAndWait(app); }
            catch
            {
                File.Replace(Backup, app, null);
                throw;
            }
            return 0;
        }
        catch (Exception ex)
        {
            Diagnostics.Log("update.install", ex);
            try
            {
                using var restored = Process.Start(new ProcessStartInfo(app)
                {
                    UseShellExecute = false, ArgumentList = { "--update-failed" },
                });
            }
            catch (Exception failure) { Diagnostics.Log("update.rollback", failure); }
            return 3;
        }
        finally
        {
            try { File.Delete(stage); }
            catch (Exception ex) { Diagnostics.Log("update.cleanup", ex); }
        }
    }
}
