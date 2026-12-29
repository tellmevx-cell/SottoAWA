using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Sdcb.SimdPaddleOCR;

namespace SottoAwA.Platform;

/// <summary>
/// Same-EXE short-lived OCR worker process invoked via `SottoAwA.exe --ocr-worker &lt;tier&gt; &lt;modelsRoot&gt;`.
/// Uses a zero-PNG, zero-Base64 raw BGRA32 binary pipe protocol (&lt;0.3 ms IPC overhead)
/// and skips the 180-degree direction classifier for upright desktop screenshots.
/// When idle for 30s (or when the host closes stdin), the process exits so Windows reclaims 100% of its RAM.
/// </summary>
public static class PaddleOcrWorker
{
    public const int MagicReady = 0x534F4352; // "SOCR"
    public const int MagicReq = 0x52455131;   // "REQ1"
    public const int MagicQuit = 0x51554954;  // "QUIT"

    public static int Run(string tier, string modelsRoot)
    {
        string normTier = PaddleOcrModelManager.NormalizeTier(tier);
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();

        PaddleOcrAll? primaryOcr = null;
        PaddleOcrRecognizer? cascadeSmallRec = null;

        try
        {
            int workers = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
            int detThreads = Math.Clamp(Environment.ProcessorCount / 2, 4, 8);
            var opts = new PaddleOcrOptions
            {
                UseDirectionClassification = false,
                LineWorkerCount = workers,
                DetIntraOpThreads = detThreads,
                RecBatchLines = 4,
                Detector = new PaddleOcrDetectorOptions { Backend = OcrBackend.Cpu },
                Recognizer = new PaddleOcrRecognizerOptions { Backend = OcrBackend.Cpu },
            };

            if (normTier == PaddleOcrModelManager.TierCascade)
            {
                var (tDet, tRec, tDict) = PaddleOcrModelManager.GetTierFiles(PaddleOcrModelManager.TierTiny, modelsRoot);
                using (var ds = File.OpenRead(tDet))
                using (var rs = File.OpenRead(tRec))
                using (var ks = File.OpenRead(tDict))
                {
                    primaryOcr = PaddleOcrAll.Load(ds, null, rs, ks, opts);
                }

                var (_, sRec, sDict) = PaddleOcrModelManager.GetTierFiles(PaddleOcrModelManager.TierSmall, modelsRoot);
                using (var srs = File.OpenRead(sRec))
                using (var sks = File.OpenRead(sDict))
                {
                    cascadeSmallRec = new PaddleOcrRecognizer(srs, sks, new PaddleOcrRecognizerOptions { Backend = OcrBackend.Cpu });
                }
            }
            else
            {
                var (det, rec, dict) = PaddleOcrModelManager.GetTierFiles(normTier, modelsRoot);
                using var ds = File.OpenRead(det);
                using var rs = File.OpenRead(rec);
                using var ks = File.OpenRead(dict);
                primaryOcr = PaddleOcrAll.Load(ds, null, rs, ks, opts);
            }

            // Signal host that worker & models are hot and ready
            Span<byte> readyBuf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(readyBuf, MagicReady);
            stdout.Write(readyBuf);
            stdout.Flush();

            var header = new byte[16];
            byte[] pixelBuf = [];

            while (true)
            {
                if (!ReadExact(stdin, header, 0, 4))
                    break;

                int magic = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
                if (magic == MagicQuit)
                    break;
                if (magic != MagicReq)
                    break;

                if (!ReadExact(stdin, header, 4, 12))
                    break;

                int w = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                int h = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8, 4));
                int stride = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12, 4));
                int totalBytes = checked(stride * h);
                if (w <= 0 || h <= 0 || stride < w * 4 || totalBytes > 128 * 1024 * 1024)
                {
                    WriteError(stdout, "无效图像尺寸");
                    continue;
                }

                if (pixelBuf.Length < totalBytes)
                    pixelBuf = new byte[totalBytes];

                if (!ReadExact(stdin, pixelBuf, 0, totalBytes))
                    break;

                try
                {
                    var result = primaryOcr.Run(pixelBuf.AsSpan(0, totalBytes), w, h, stride, ImagePixelFormat.Bgra32);
                    var outputLines = new List<(int X, int Y, int W, int H, string Text)>(result.Lines.Length);

                    foreach (var line in result.Lines)
                    {
                        string text = line.Text?.Trim() ?? string.Empty;
                        if (text.Length == 0) continue;

                        var b = line.Box;
                        int minX = Math.Clamp((int)Math.Floor(Math.Min(Math.Min(b.X1, b.X2), Math.Min(b.X3, b.X4))), 0, w - 1);
                        int minY = Math.Clamp((int)Math.Floor(Math.Min(Math.Min(b.Y1, b.Y2), Math.Min(b.Y3, b.Y4))), 0, h - 1);
                        int maxX = Math.Clamp((int)Math.Ceiling(Math.Max(Math.Max(b.X1, b.X2), Math.Max(b.X3, b.X4))), minX + 1, w);
                        int maxY = Math.Clamp((int)Math.Ceiling(Math.Max(Math.Max(b.Y1, b.Y2), Math.Max(b.Y3, b.Y4))), minY + 1, h);
                        int bw = Math.Max(2, maxX - minX);
                        int bh = Math.Max(2, maxY - minY);

                        // Cascade refinement: refine low-confidence lines with Small recognizer only (~12 ms/line)
                        if (cascadeSmallRec is not null && line.RecognitionScore < 0.93f)
                        {
                            int padX = Math.Max(2, bh / 8);
                            int padY = Math.Max(2, bh / 8);
                            int cx = Math.Max(0, minX - padX);
                            int cy = Math.Max(0, minY - padY);
                            int cr = Math.Min(w, maxX + padX);
                            int cb = Math.Min(h, maxY + padY);
                            int cw = cr - cx;
                            int ch = cb - cy;
                            if (cw >= 4 && ch >= 4)
                            {
                                var crop = CropBgra(pixelBuf, stride, cx, cy, cw, ch);
                                var refined = cascadeSmallRec.Recognize(crop, cw, ch, cw * 4, ImagePixelFormat.Bgra32);
                                string refinedText = refined.Text?.Trim() ?? string.Empty;
                                if (refinedText.Length > 0 && refined.Score >= line.RecognitionScore - 0.02f)
                                    text = refinedText;
                            }
                        }

                        outputLines.Add((minX, minY, bw, bh, text));
                    }

                    WriteLines(stdout, outputLines);
                }
                catch (Exception ex)
                {
                    WriteError(stdout, ex.Message);
                }
            }

            return 0;
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine(ex.Message); } catch { }
            return 2;
        }
        finally
        {
            primaryOcr?.Dispose();
            cascadeSmallRec?.Dispose();
        }
    }

    private static byte[] CropBgra(byte[] src, int srcStride, int cx, int cy, int cw, int ch)
    {
        int dstStride = cw * 4;
        var dst = new byte[dstStride * ch];
        int srcXOff = cx * 4;
        for (int y = 0; y < ch; y++)
        {
            Buffer.BlockCopy(src, (cy + y) * srcStride + srcXOff, dst, y * dstStride, dstStride);
        }
        return dst;
    }

    private static void WriteLines(Stream stdout, List<(int X, int Y, int W, int H, string Text)> lines)
    {
        using var ms = new MemoryStream(256 + lines.Count * 64);
        Span<byte> buf = stackalloc byte[20];
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(0, 4), 0); // status = OK
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4, 4), lines.Count);
        ms.Write(buf.Slice(0, 8));

        foreach (var l in lines)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(l.Text);
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(0, 4), l.X);
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4, 4), l.Y);
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(8, 4), l.W);
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(12, 4), l.H);
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(16, 4), utf8.Length);
            ms.Write(buf);
            ms.Write(utf8);
        }

        stdout.Write(ms.GetBuffer(), 0, (int)ms.Length);
        stdout.Flush();
    }

    private static void WriteError(Stream stdout, string message)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(message ?? "OCR 识别失败");
        Span<byte> hdr = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(0, 4), 1); // status = Error
        BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(4, 4), utf8.Length);
        stdout.Write(hdr);
        stdout.Write(utf8);
        stdout.Flush();
    }

    private static bool ReadExact(Stream s, byte[] buf, int offset, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buf, offset + read, count - read);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }
}
