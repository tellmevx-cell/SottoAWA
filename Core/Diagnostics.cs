using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SottoAwA.Core;

/// <summary>Local timings and error categories only. Never record user text, URLs or exception messages.</summary>
public static class Diagnostics
{
    private static readonly object Gate = new();
    private static readonly Queue<string> Events = new();
    private static readonly Stopwatch Startup = Stopwatch.StartNew();
    private static long _readyMs;
    private static string _path = string.Empty;

    public static void Initialize()
    {
        Startup.Restart();
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log("unhandled", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => Log("task", args.Exception.GetBaseException());
    }

    public static void SetDirectory(string directory)
    {
        lock (Gate)
        {
            Events.Clear();
            _path = Path.Combine(directory, "diagnostics.log");
            try
            {
                if (!File.Exists(_path)) return;
                foreach (var line in File.ReadLines(_path).TakeLast(40)) Events.Enqueue(line);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static void Ready() => Interlocked.Exchange(ref _readyMs, Startup.ElapsedMilliseconds);

    public static void Log(string operation, Exception? error = null, long? elapsedMs = null)
    {
        string line = $"{DateTime.Now:MM-dd HH:mm:ss}  {operation}  {error?.GetType().Name ?? "OK"}";
        if (elapsedMs.HasValue) line += $"  {elapsedMs} ms";
        lock (Gate)
        {
            Events.Enqueue(line);
            while (Events.Count > 40) Events.Dequeue();
            if (string.IsNullOrEmpty(_path) || error is null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllLines(_path, Events);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static string Report()
    {
        using var process = Process.GetCurrentProcess();
        var report = new StringBuilder();
        report.AppendLine($"主窗初始化 {_readyMs} ms   ·   主进程私有内存 {process.PrivateMemorySize64 / 1048576.0:F1} MiB");
        report.AppendLine($"{Environment.OSVersion.VersionString}   ·   .NET {Environment.Version}");
        lock (Gate)
            foreach (string line in Events.Reverse()) report.AppendLine(line);
        return report.ToString().TrimEnd();
    }

    public static void Clear()
    {
        lock (Gate)
        {
            if (_path.Length > 0) File.Delete(_path);
            Events.Clear();
        }
    }
}
