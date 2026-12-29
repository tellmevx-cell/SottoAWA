using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using SottoAwA.Core;
using PixelRect = SottoAwA.Core.PixelRect;

namespace SottoAwA.Platform;

/// <summary>
/// Zero-dependency offline Windows.Media.Ocr engine using an on-demand Windows PowerShell 5.1 WinRT worker.
/// Includes pure-C# image preprocessing (ClearType-free grayscale, 2.5x Catmull-Rom bicubic upscale,
/// adaptive border padding), dual-language auto-routing (zh-Hans -> en-US when installed),
/// and gentle English OCR post-processing. Adds 0 KB to NativeAOT binary and 0 MB idle RAM.
/// </summary>
public sealed partial class WindowsOcrEngine : IDisposable
{
    private const int IdleTimeoutMs = 20_000;
    private const int MaxPreparedDimension = 2600;
    private const int PaddingPx = 24;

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

$script:availTags = @()
foreach ($al in [Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages) { $script:availTags += $al.LanguageTag }
$script:enTag = ($script:availTags | Where-Object { $_ -like 'en*' } | Select-Object -First 1)

function New-Engine([string]$langTag) {
  if ($langTag) {
    $matched = ($script:availTags | Where-Object { $_ -ieq $langTag -or $_ -like ($langTag + '*') } | Select-Object -First 1)
    if ($matched) {
      $lang = New-Object Windows.Globalization.Language($matched)
      $eng = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($lang)
      if ($eng) { return $eng }
    }
  }
  $eng = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
  if ($eng) { return $eng }
  if ($script:availTags.Count -gt 0) {
    return [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage((New-Object Windows.Globalization.Language($script:availTags[0])))
  }
  return $null
}

function Extract-Lines($ocrResult) {
  $lines = New-Object System.Collections.Generic.List[object]
  foreach ($l in $ocrResult.Lines) {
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
  return ,($lines.ToArray())
}

function Is-MostlyLatin($lines) {
  $latin = 0; $cjk = 0
  foreach ($item in $lines) {
    foreach ($ch in $item.text.ToCharArray()) {
      $code = [int]$ch
      if (($code -ge 65 -and $code -le 90) -or ($code -ge 97 -and $code -le 122)) { $latin++ }
      elseif ($code -ge 0x4E00 -and $code -le 0x9FFF) { $cjk++ }
    }
  }
  return ($latin -ge 8 -and $latin -gt ($cjk * 3))
}

function Send-Line([string]$line) {
  $bytes = [System.Text.Encoding]::UTF8.GetBytes($line + "`n")
  $stdout = [Console]::OpenStandardOutput()
  $stdout.Write($bytes, 0, $bytes.Length)
  $stdout.Flush()
}

Send-Line (ConvertTo-Json -Compress @{ ready = $true; langs = $script:availTags })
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
    $lines = Extract-Lines $result

    # Auto dual-pass: if default recognizer is non-English (e.g. zh-Hans) and image is predominantly English,
    # re-run with installed English recognizer for much higher English word accuracy.
    if (-not $req.lang -and $script:enTag -and ($engine.RecognizerLanguage.LanguageTag -notlike 'en*') -and (Is-MostlyLatin $lines)) {
      $enEng = New-Engine $script:enTag
      if ($enEng) {
        $enRes = Await ($enEng.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
        $enLines = Extract-Lines $enRes
        if ($enLines.Length -gt 0) { $lines = $enLines }
      }
    }

    $out = @{ ok = $true; lines = $lines }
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

    public string AvailableLanguagesSummary { get; private set; } = string.Empty;

    public async Task<IReadOnlyList<OcrLine>> RecognizeAsync(Bitmap bitmap, string? langTag = null, CancellationToken ct = default)
    {
        // Preprocess: ClearType-free grayscale + 2.5x bicubic upscale + 24px adaptive border padding
        using var prepared = PreprocessForOcr(bitmap, out double scale, out int pad);
        byte[] pngBytes = PngCodec.Encode(prepared);
        var rawLines = await RecognizePngAsync(pngBytes, langTag, ct);

        if (rawLines.Count == 0)
            return rawLines;

        // Map bounding boxes back from padded/upscaled space to exact original bitmap coordinates
        var mapped = new List<OcrLine>(rawLines.Count);
        foreach (var line in rawLines)
        {
            int x = (int)Math.Floor((line.Box.X - pad) / scale);
            int y = (int)Math.Floor((line.Box.Y - pad) / scale);
            int r = (int)Math.Ceiling((line.Box.Right - pad) / scale);
            int b = (int)Math.Ceiling((line.Box.Bottom - pad) / scale);

            x = Math.Clamp(x, 0, Math.Max(0, bitmap.Width - 1));
            y = Math.Clamp(y, 0, Math.Max(0, bitmap.Height - 1));
            int w = Math.Clamp(r - x, 2, bitmap.Width - x);
            int h = Math.Clamp(b - y, 2, bitmap.Height - y);

            string cleaned = CleanOcrText(line.Text);
            if (!string.IsNullOrWhiteSpace(cleaned))
                mapped.Add(new OcrLine(cleaned, new PixelRect(x, y, w, h)));
        }

        return mapped;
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

    /// <summary>
    /// Converts BGRA bitmap to ClearType-free luminance grayscale, upscales 2.0x-2.5x using
    /// Catmull-Rom bicubic interpolation with gentle contrast enhancement, and adds uniform
    /// edge-matched padding so Windows.Media.Ocr accurately reads 1x-DPI small screen fonts.
    /// </summary>
    private static Bitmap PreprocessForOcr(Bitmap src, out double scale, out int pad)
    {
        int sw = src.Width;
        int sh = src.Height;
        int maxDim = Math.Max(sw, sh);

        scale = maxDim switch
        {
            <= 600 => 2.5,
            <= 1100 => 2.25,
            <= 1600 => 1.75,
            _ => 1.0,
        };

        if (maxDim * scale + PaddingPx * 2 > MaxPreparedDimension)
            scale = Math.Max(1.0, (MaxPreparedDimension - PaddingPx * 2) / (double)maxDim);

        pad = PaddingPx;
        int scaledW = Math.Max(1, (int)Math.Round(sw * scale));
        int scaledH = Math.Max(1, (int)Math.Round(sh * scale));
        int outW = scaledW + pad * 2;
        int outH = scaledH + pad * 2;

        // Extract luminance array (eliminates ClearType RGB subpixel fringing!)
        var lum = new byte[sw * sh];
        long edgeSum = 0;
        int edgeCount = 0;
        for (int y = 0; y < sh; y++)
        {
            var row = src.GetRow(y);
            int dstOff = y * sw;
            for (int x = 0; x < sw; x++)
            {
                int i = x * 4;
                // Rec. 709 luminance from BGRA
                int l = (row[i + 2] * 54 + row[i + 1] * 183 + row[i] * 19) >> 8;
                byte b = (byte)l;
                lum[dstOff + x] = b;
                if (y == 0 || y == sh - 1 || x == 0 || x == sw - 1)
                {
                    edgeSum += b;
                    edgeCount++;
                }
            }
        }

        byte padLum = edgeCount > 0 ? (byte)(edgeSum / edgeCount) : (byte)255;

        var dst = new Bitmap(new PixelSize(outW, outH), PixelFormat.Bgra8888);

        // Fill padding with edge luminance
        for (int y = 0; y < outH; y++)
        {
            var row = dst.GetRow(y);
            for (int x = 0; x < outW; x++)
            {
                int i = x * 4;
                row[i] = padLum;
                row[i + 1] = padLum;
                row[i + 2] = padLum;
                row[i + 3] = 255;
            }
        }

        // Catmull-Rom bicubic upscale into center region
        double invScale = 1.0 / scale;
        for (int dy = 0; dy < scaledH; dy++)
        {
            double sy = (dy + 0.5) * invScale - 0.5;
            int iy = (int)Math.Floor(sy);
            double fy = sy - iy;

            double wy0 = CubicWeight(-1 - fy);
            double wy1 = CubicWeight(-fy);
            double wy2 = CubicWeight(1 - fy);
            double wy3 = CubicWeight(2 - fy);

            int y0 = Math.Clamp(iy - 1, 0, sh - 1) * sw;
            int y1 = Math.Clamp(iy, 0, sh - 1) * sw;
            int y2 = Math.Clamp(iy + 1, 0, sh - 1) * sw;
            int y3 = Math.Clamp(iy + 2, 0, sh - 1) * sw;

            var dstRow = dst.GetRow(dy + pad);

            for (int dx = 0; dx < scaledW; dx++)
            {
                double sx = (dx + 0.5) * invScale - 0.5;
                int ix = (int)Math.Floor(sx);
                double fx = sx - ix;

                double wx0 = CubicWeight(-1 - fx);
                double wx1 = CubicWeight(-fx);
                double wx2 = CubicWeight(1 - fx);
                double wx3 = CubicWeight(2 - fx);

                int x0 = Math.Clamp(ix - 1, 0, sw - 1);
                int x1 = Math.Clamp(ix, 0, sw - 1);
                int x2 = Math.Clamp(ix + 1, 0, sw - 1);
                int x3 = Math.Clamp(ix + 2, 0, sw - 1);

                double v =
                    wy0 * (wx0 * lum[y0 + x0] + wx1 * lum[y0 + x1] + wx2 * lum[y0 + x2] + wx3 * lum[y0 + x3]) +
                    wy1 * (wx0 * lum[y1 + x0] + wx1 * lum[y1 + x1] + wx2 * lum[y1 + x2] + wx3 * lum[y1 + x3]) +
                    wy2 * (wx0 * lum[y2 + x0] + wx1 * lum[y2 + x1] + wx2 * lum[y2 + x2] + wx3 * lum[y2 + x3]) +
                    wy3 * (wx0 * lum[y3 + x0] + wx1 * lum[y3 + x1] + wx2 * lum[y3 + x2] + wx3 * lum[y3 + x3]);

                // Gentle contrast stretch around midpoint to crisp up 1x-DPI glyphs
                double stretched = (v - 128.0) * 1.12 + 128.0;
                byte val = (byte)Math.Clamp((int)Math.Round(stretched), 0, 255);

                int idx = (dx + pad) * 4;
                dstRow[idx] = val;
                dstRow[idx + 1] = val;
                dstRow[idx + 2] = val;
                dstRow[idx + 3] = 255;
            }
        }

        dst.Invalidate();
        return dst;
    }

    private static double CubicWeight(double x)
    {
        x = Math.Abs(x);
        if (x < 1.0) return 1.5 * x * x * x - 2.5 * x * x + 1.0;
        if (x < 2.0) return -0.5 * x * x * x + 2.5 * x * x - 4.0 * x + 2.0;
        return 0.0;
    }

    [GeneratedRegex(@"(^|[.!?]\s+)lt\b")]
    private static partial Regex LeadingLtRegex();

    [GeneratedRegex(@"\bfo\s+r\b", RegexOptions.IgnoreCase)]
    private static partial Regex SplitForRegex();

    [GeneratedRegex(@"\bLJnlike\b")]
    private static partial Regex UnlikeGlitchRegex();

    private static string CleanOcrText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string s = text.Trim();
        s = LeadingLtRegex().Replace(s, "${1}It");
        s = SplitForRegex().Replace(s, "for");
        s = UnlikeGlitchRegex().Replace(s, "Unlike");
        return s;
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

        using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readyCts.CancelAfter(TimeSpan.FromSeconds(10));
        string? readyLine = await _stdout.ReadLineAsync(readyCts.Token);
        if (readyLine is null || !readyLine.Contains("ready", StringComparison.Ordinal))
        {
            KillWorkerLocked();
            throw new InvalidOperationException("Windows OCR 引擎初始化失败");
        }

        try
        {
            using var doc = JsonDocument.Parse(readyLine);
            if (doc.RootElement.TryGetProperty("langs", out var langsEl) && langsEl.ValueKind == JsonValueKind.Array)
            {
                var tags = new List<string>();
                foreach (var el in langsEl.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                        tags.Add(el.GetString()!);
                }
                AvailableLanguagesSummary = string.Join(", ", tags);
            }
        }
        catch { }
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
