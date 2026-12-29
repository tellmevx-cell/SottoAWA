using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Graphics;
using AwAUI.Imaging;
using SottoAwA.Core;

namespace SottoAwA.Platform;

/// <summary>
/// Zero-dependency offline Windows.Media.Ocr engine using an on-demand Windows PowerShell 5.1 WinRT worker.
/// Adds 0 KB to NativeAOT binary size and 0 MB idle RAM (auto-exits after 20s idle).
/// </summary>
public sealed class WindowsOcrEngine : IDisposable
{
    private const int IdleTimeoutMs = 20_000;

    // Persistent multi-request PowerShell 5.1 WinRT worker (exits cleanly when stdin closes or idle)
    private const string WorkerScript = """
$ErrorActionPreference = 'Stop'
$OutputEncoding = New-Object System.Text.UTF8Encoding($false)
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$script:asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
function Await($op, $resultType) {
  $task = $script:asTask.MakeGenericMethod($resultType).Invoke($null, @($op))
  $task.Wait(-1) | Out-Null
  $task.Result
}
$null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Foundation, ContentType=WindowsRuntime]
$null = [Windows.Globalization.Language, Windows.Foundation, ContentType=WindowsRuntime]
function New-Engine([string]$langTag) {
  if ($langTag) {
    $lang = New-Object Windows.Globalization.Language($langTag)
    $eng = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($lang)
    if ($eng) { return $eng }
  }
  $eng = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
  if ($eng) { return $eng }
  $avail = [Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages
  if ($avail -and $avail.Count -gt 0) { return [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($avail[0]) }
  return $null
}
function Send-Line([string]$line) {
  $bytes = [System.Text.Encoding]::UTF8.GetBytes($line + "`n")
  $stdout = [Console]::OpenStandardOutput()
  $stdout.Write($bytes, 0, $bytes.Length)
  $stdout.Flush()
}
Send-Line '{"ready":true}'
$stdin = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), [System.Text.Encoding]::UTF8, $false, 65536)
while ($true) {
  $line = $stdin.ReadLine()
  if ($null -eq $line) { break }
  if ($line.Length -eq 0) { continue }
  $bitmap = $null; $ras = $null; $stream = $null
  try {
    $req = $line | ConvertFrom-Json
    $engine = New-Engine $req.lang
    if (-not $engine) { throw 'Windows OCR language pack not available' }
    $bytes = [Convert]::FromBase64String($req.png)
    if ($bytes.Length -eq 0) { throw 'empty image' }
    $stream = New-Object System.IO.MemoryStream (,$bytes)
    $ras = [System.IO.WindowsRuntimeStreamExtensions]::AsRandomAccessStream($stream)
    $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($ras)) ([Windows.Graphics.Imaging.BitmapDecoder])
    $bitmap = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
    $result = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
    $lines = New-Object System.Collections.Generic.List[object]
    foreach ($l in $result.Lines) {
      $words = New-Object System.Collections.Generic.List[object]
      foreach ($w in $l.Words) { $words.Add($w) }
      if ($words.Count -eq 0) { continue }
      $first = $words[0].BoundingRect
      $x = [int]$first.X; $y = [int]$first.Y
      $right = [int]($first.X + $first.Width); $bottom = [int]($first.Y + $first.Height)
      foreach ($w in $words) {
        $br = $w.BoundingRect
        if ([int]$br.X -lt $x) { $x = [int]$br.X }
        if ([int]$br.Y -lt $y) { $y = [int]$br.Y }
        if ([int]($br.X + $br.Width) -gt $right) { $right = [int]($br.X + $br.Width) }
        if ([int]($br.Y + $br.Height) -gt $bottom) { $bottom = [int]($br.Y + $br.Height) }
      }
      $text = $l.Text
      if (-not $text) { $text = ($words | ForEach-Object { $_.Text }) -join '' }
      $lines.Add(@{ text = $text; box = @($x, $y, ($right - $x), ($bottom - $y)) })
    }
    $out = @{ ok = $true; lines = $lines.ToArray() }
  } catch {
    $msg = ($_.Exception.Message -replace '"', "'")
    $out = @{ ok = $false; error = $msg }
  } finally {
    foreach ($r in @($bitmap, $ras, $stream)) { if ($r) { try { $r.Dispose() } catch {} } }
  }
  Send-Line (ConvertTo-Json -InputObject $out -Compress -Depth 4)
}
""";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _worker;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private Timer? _idleTimer;
    private int _disposed;

    public async Task<IReadOnlyList<OcrLine>> RecognizeAsync(Bitmap bitmap, string? langTag = null, CancellationToken ct = default)
    {
        byte[] pngBytes = PngCodec.Encode(bitmap);
        return await RecognizePngAsync(pngBytes, langTag, ct);
    }

    public async Task<IReadOnlyList<OcrLine>> RecognizePngAsync(byte[] pngBytes, string? langTag = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            await EnsureWorkerAsync(ct);

            var req = new OcrWorkerRequest
            {
                Png = Convert.ToBase64String(pngBytes),
                Lang = langTag,
            };
            string payload = JsonSerializer.Serialize(req, AppJsonContext.Default.OcrWorkerRequest);
            await _stdin!.WriteLineAsync(payload.AsMemory(), ct);
            await _stdin.FlushAsync(ct);

            string? responseLine = await _stdout!.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(responseLine))
            {
                KillWorkerLocked();
                throw new InvalidOperationException("Windows OCR 进程意外退出");
            }

            var resp = JsonSerializer.Deserialize(responseLine, AppJsonContext.Default.OcrWorkerResponse);
            if (resp is null || !resp.Ok)
                throw new InvalidOperationException(resp?.Error ?? "OCR 识别失败");

            var list = new List<OcrLine>();
            if (resp.Lines is not null)
            {
                foreach (var item in resp.Lines)
                {
                    if (string.IsNullOrWhiteSpace(item.Text) || item.Box is not { Length: 4 })
                        continue;
                    int x = Math.Max(0, item.Box[0]);
                    int y = Math.Max(0, item.Box[1]);
                    int w = Math.Max(2, item.Box[2]);
                    int h = Math.Max(2, item.Box[3]);
                    list.Add(new OcrLine(item.Text.Trim(), new PixelRect(x, y, w, h)));
                }
            }

            ScheduleIdleReleaseLocked();
            return list;
        }
        catch
        {
            KillWorkerLocked();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureWorkerAsync(CancellationToken ct)
    {
        if (_worker is { HasExited: false } && _stdin is not null && _stdout is not null)
            return;

        KillWorkerLocked();

        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(WorkerScript));
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
        };

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Windows OCR 服务");
        _worker = proc;
        _stdin = proc.StandardInput;
        _stdout = proc.StandardOutput;

        // Wait for {"ready":true}
        using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readyCts.CancelAfter(TimeSpan.FromSeconds(10));
        string? readyLine = await _stdout.ReadLineAsync(readyCts.Token);
        if (readyLine is null || !readyLine.Contains("ready", StringComparison.Ordinal))
        {
            KillWorkerLocked();
            throw new InvalidOperationException("Windows OCR 引擎初始化失败");
        }
    }

    private void ScheduleIdleReleaseLocked()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _idleTimer ??= new Timer(_ =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            bool entered = false;
            try
            {
                entered = _gate.Wait(0);
                if (entered && Volatile.Read(ref _disposed) == 0)
                    KillWorkerLocked();
            }
            catch (ObjectDisposedException) { }
            finally
            {
                if (entered)
                {
                    try { _gate.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }, null, IdleTimeoutMs, Timeout.Infinite);
        try { _idleTimer.Change(IdleTimeoutMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    private void KillWorkerLocked()
    {
        try { _stdin?.Dispose(); } catch { }
        try { _stdout?.Dispose(); } catch { }
        if (_worker is not null)
        {
            try
            {
                if (!_worker.HasExited) _worker.Kill(entireProcessTree: true);
            }
            catch { }
            try { _worker.Dispose(); } catch { }
        }
        _stdin = null;
        _stdout = null;
        _worker = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _idleTimer?.Dispose(); } catch { }
        _idleTimer = null;

        bool entered = false;
        try
        {
            entered = _gate.Wait(500);
            KillWorkerLocked();
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (entered)
            {
                try { _gate.Release(); } catch { }
            }
            try { _gate.Dispose(); } catch { }
        }
    }
}
