using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Graphics;
using SottoAwA.Core;
using PixelRect = SottoAwA.Core.PixelRect;

namespace SottoAwA.Platform;

/// <summary>
/// High-performance, zero-idle-RAM host for the same-EXE PP-OCRv6 worker subprocess.
/// Supports speculative pre-warming when the screenshot hotkey fires (eliminating cold-start delay)
/// and shuts down the worker cleanly after 30s idle so the OS reclaims 100% of worker RAM.
/// </summary>
public sealed class PaddleOcrEngine : IDisposable
{
    private const int IdleTimeoutMs = 30_000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _worker;
    private Stream? _stdin;
    private Stream? _stdout;
    private string _loadedTier = string.Empty;
    private Timer? _idleTimer;
    private int _disposed;

    /// <summary>
    /// Speculatively warms up the worker process in the background while the user drags the snip box.
    /// </summary>
    public async Task PrewarmAsync(string tier, CancellationToken ct = default)
    {
        string norm = PaddleOcrModelManager.NormalizeTier(tier);
        if (!PaddleOcrModelManager.IsTierInstalled(norm) || Volatile.Read(ref _disposed) != 0)
            return;

        if (!await _gate.WaitAsync(0, ct))
            return; // already warming or recognizing

        try
        {
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            await EnsureWorkerLockedAsync(norm, ct);
            ScheduleIdleReleaseLocked();
        }
        catch
        {
            KillWorkerLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<OcrLine>> RecognizeAsync(Bitmap bitmap, string tier, CancellationToken ct = default)
    {
        string norm = PaddleOcrModelManager.NormalizeTier(tier);
        if (!PaddleOcrModelManager.IsTierInstalled(norm))
            throw new InvalidOperationException("请先在「设置 → 文字识别」中下载 PP-OCRv6 离线模型");

        // Copy raw BGRA32 pixels cleanly before acquiring IPC lock
        int w = bitmap.Width;
        int h = bitmap.Height;
        int stride = w * 4;
        var pixels = new byte[stride * h];
        for (int y = 0; y < h; y++)
            bitmap.GetRow(y).CopyTo(pixels.AsSpan(y * stride, stride));

        await _gate.WaitAsync(ct);
        try
        {
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            await EnsureWorkerLockedAsync(norm, ct);

            // Send binary request header + raw BGRA32 pixels (<0.3 ms IPC)
            var reqHdr = new byte[16];
            BinaryPrimitives.WriteInt32LittleEndian(reqHdr.AsSpan(0, 4), PaddleOcrWorker.MagicReq);
            BinaryPrimitives.WriteInt32LittleEndian(reqHdr.AsSpan(4, 4), w);
            BinaryPrimitives.WriteInt32LittleEndian(reqHdr.AsSpan(8, 4), h);
            BinaryPrimitives.WriteInt32LittleEndian(reqHdr.AsSpan(12, 4), stride);

            await _stdin!.WriteAsync(reqHdr, ct);
            await _stdin.WriteAsync(pixels, ct);
            await _stdin.FlushAsync(ct);

            var respHdr = new byte[8];
            if (!await ReadExactAsync(_stdout!, respHdr, 8, ct))
            {
                KillWorkerLocked();
                throw new InvalidOperationException("PaddleOCR 进程意外退出");
            }

            int status = BinaryPrimitives.ReadInt32LittleEndian(respHdr.AsSpan(0, 4));
            int countOrLen = BinaryPrimitives.ReadInt32LittleEndian(respHdr.AsSpan(4, 4));

            if (status != 0)
            {
                string err = "PaddleOCR 识别失败";
                if (countOrLen is > 0 and < 65536)
                {
                    var errBuf = new byte[countOrLen];
                    if (await ReadExactAsync(_stdout!, errBuf, countOrLen, ct))
                        err = Encoding.UTF8.GetString(errBuf);
                }
                throw new InvalidOperationException(err);
            }

            var lines = new List<OcrLine>(Math.Max(0, countOrLen));
            var itemHdr = new byte[20];
            for (int i = 0; i < countOrLen; i++)
            {
                if (!await ReadExactAsync(_stdout!, itemHdr, 20, ct))
                {
                    KillWorkerLocked();
                    throw new InvalidOperationException("PaddleOCR 响应中断");
                }
                int x = BinaryPrimitives.ReadInt32LittleEndian(itemHdr.AsSpan(0, 4));
                int y = BinaryPrimitives.ReadInt32LittleEndian(itemHdr.AsSpan(4, 4));
                int bw = BinaryPrimitives.ReadInt32LittleEndian(itemHdr.AsSpan(8, 4));
                int bh = BinaryPrimitives.ReadInt32LittleEndian(itemHdr.AsSpan(12, 4));
                int textLen = BinaryPrimitives.ReadInt32LittleEndian(itemHdr.AsSpan(16, 4));

                var textBuf = new byte[textLen];
                if (textLen > 0 && !await ReadExactAsync(_stdout!, textBuf, textLen, ct))
                {
                    KillWorkerLocked();
                    throw new InvalidOperationException("PaddleOCR 文本读取中断");
                }
                string text = Encoding.UTF8.GetString(textBuf);
                if (!string.IsNullOrWhiteSpace(text))
                    lines.Add(new OcrLine(text, new PixelRect(x, y, bw, bh)));
            }

            ScheduleIdleReleaseLocked();
            return lines;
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

    public void StopWorkerNow()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        bool entered = false;
        try
        {
            entered = _gate.Wait(300);
            if (entered) KillWorkerLocked();
        }
        catch { }
        finally
        {
            if (entered)
            {
                try { _gate.Release(); } catch { }
            }
        }
    }

    private async Task EnsureWorkerLockedAsync(string tier, CancellationToken ct)
    {
        if (_worker is { HasExited: false } && _stdin is not null && _stdout is not null && _loadedTier == tier)
            return;

        KillWorkerLocked();

        string exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法定位主程序路径");

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (Path.GetFileNameWithoutExtension(exePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string entryDll = Path.Combine(AppContext.BaseDirectory, "SottoAwA.dll");
            if (File.Exists(entryDll))
                psi.ArgumentList.Add(entryDll);
        }
        psi.ArgumentList.Add("--ocr-worker");
        psi.ArgumentList.Add(tier);
        psi.ArgumentList.Add(PaddleOcrModelManager.ModelsRootDir);

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 PaddleOCR 工作进程");
        _worker = proc;
        _stdin = proc.StandardInput.BaseStream;
        _stdout = proc.StandardOutput.BaseStream;
        _loadedTier = tier;

        using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readyCts.CancelAfter(TimeSpan.FromSeconds(10));
        var readyBuf = new byte[4];
        if (!await ReadExactAsync(_stdout, readyBuf, 4, readyCts.Token) ||
            BinaryPrimitives.ReadInt32LittleEndian(readyBuf) != PaddleOcrWorker.MagicReady)
        {
            string stderr = string.Empty;
            try { stderr = await proc.StandardError.ReadToEndAsync(CancellationToken.None); } catch { }
            KillWorkerLocked();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr)
                ? "PaddleOCR 引擎初始化失败"
                : "PaddleOCR 初始化失败：" + stderr.Trim());
        }
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(read, count - read), ct);
            if (n <= 0) return false;
            read += n;
        }
        return true;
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
        if (_stdin is not null)
        {
            try
            {
                Span<byte> quit = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(quit, PaddleOcrWorker.MagicQuit);
                _stdin.Write(quit);
                _stdin.Flush();
            }
            catch { }
            try { _stdin.Dispose(); } catch { }
        }
        try { _stdout?.Dispose(); } catch { }
        if (_worker is not null)
        {
            try
            {
                if (!_worker.HasExited && !_worker.WaitForExit(200))
                    _worker.Kill(entireProcessTree: true);
            }
            catch { }
            try { _worker.Dispose(); } catch { }
        }
        _stdin = null;
        _stdout = null;
        _worker = null;
        _loadedTier = string.Empty;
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
