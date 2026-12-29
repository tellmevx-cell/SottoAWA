using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Threading;
using System.Threading.Tasks;
using SottoAwA.Services;

namespace SottoAwA.Platform;

/// <summary>
/// Manages on-demand downloading, extraction, and local caching of PP-OCRv6 ONNX models
/// into %LocalAppData%\SottoAwA\models\ without bloating the single-file NativeAOT executable.
/// Uses built-in ZipArchive + PEReader/MetadataReader (100% NativeAOT safe, zero Assembly.Load).
/// </summary>
public static class PaddleOcrModelManager
{
    public const string TierSmall = "small";
    public const string TierTiny = "tiny";
    public const string TierCascade = "cascade";

    private const string SmallNupkgUrl =
        "https://api.nuget.org/v3-flatcontainer/sdcb.simdpaddleocr.models.chinesev6small/1.0.0/sdcb.simdpaddleocr.models.chinesev6small.1.0.0.nupkg";
    private const string TinyNupkgUrl =
        "https://api.nuget.org/v3-flatcontainer/sdcb.simdpaddleocr.models.chinesev6tiny/1.0.1/sdcb.simdpaddleocr.models.chinesev6tiny.1.0.1.nupkg";

    public static string ModelsRootDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SottoAwA",
        "models");

    public static string NormalizeTier(string? tier) => tier?.ToLowerInvariant() switch
    {
        TierTiny => TierTiny,
        TierCascade => TierCascade,
        _ => TierSmall,
    };

    public static string GetTierDir(string tier) =>
        Path.Combine(ModelsRootDir, tier == TierTiny ? "ppocr-v6-tiny" : "ppocr-v6-small");

    public static (string DetPath, string RecPath, string DictPath) GetTierFiles(string tier, string? rootOverride = null)
    {
        string root = string.IsNullOrEmpty(rootOverride) ? ModelsRootDir : rootOverride;
        string dir = Path.Combine(root, tier == TierTiny ? "ppocr-v6-tiny" : "ppocr-v6-small");
        return (
            Path.Combine(dir, "det.onnx"),
            Path.Combine(dir, "rec.onnx"),
            Path.Combine(dir, "dict.txt")
        );
    }

    public static bool IsSingleTierInstalled(string singleTier, string? rootOverride = null)
    {
        var (det, rec, dict) = GetTierFiles(singleTier, rootOverride);
        return File.Exists(det) && File.Exists(rec) && File.Exists(dict)
            && new FileInfo(det).Length > 100_000
            && new FileInfo(rec).Length > 100_000
            && new FileInfo(dict).Length > 1_000;
    }

    public static bool IsTierInstalled(string tier, string? rootOverride = null)
    {
        string norm = NormalizeTier(tier);
        return norm switch
        {
            TierTiny => IsSingleTierInstalled(TierTiny, rootOverride),
            TierCascade => IsSingleTierInstalled(TierTiny, rootOverride) && IsSingleTierInstalled(TierSmall, rootOverride),
            _ => IsSingleTierInstalled(TierSmall, rootOverride),
        };
    }

    public static string GetStatusText(string tier)
    {
        string norm = NormalizeTier(tier);
        if (IsTierInstalled(norm))
        {
            long bytes = GetInstalledBytes(norm);
            return $"模型已就绪（离线可用 · {bytes / 1048576.0:F1} MB）";
        }
        return norm switch
        {
            TierTiny => "未下载（需下载 PP-OCRv6 Tiny · 约 5.5 MB）",
            TierCascade => "未就绪（级联模式需下载 Tiny + Small · 共约 30.4 MB）",
            _ => "未下载（需下载 PP-OCRv6 Small · 约 24.9 MB）",
        };
    }

    public static long GetInstalledBytes(string tier)
    {
        string norm = NormalizeTier(tier);
        long total = 0;
        if (norm is TierTiny or TierCascade) total += DirSize(GetTierDir(TierTiny));
        if (norm is TierSmall or TierCascade) total += DirSize(GetTierDir(TierSmall));
        return total;
    }

    private static long DirSize(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long sum = 0;
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            try { sum += new FileInfo(f).Length; } catch { }
        }
        return sum;
    }

    public static async Task DownloadTierAsync(string tier, Action<string>? onProgress, CancellationToken ct)
    {
        string norm = NormalizeTier(tier);
        Directory.CreateDirectory(ModelsRootDir);

        if (norm == TierCascade)
        {
            if (!IsSingleTierInstalled(TierTiny))
                await DownloadSingleTierAsync(TierTiny, TinyNupkgUrl, "PP-OCRv6 Tiny", onProgress, ct);
            if (!IsSingleTierInstalled(TierSmall))
                await DownloadSingleTierAsync(TierSmall, SmallNupkgUrl, "PP-OCRv6 Small", onProgress, ct);
        }
        else if (norm == TierTiny)
        {
            await DownloadSingleTierAsync(TierTiny, TinyNupkgUrl, "PP-OCRv6 Tiny", onProgress, ct);
        }
        else
        {
            await DownloadSingleTierAsync(TierSmall, SmallNupkgUrl, "PP-OCRv6 Small", onProgress, ct);
        }
    }

    private static async Task DownloadSingleTierAsync(
        string singleTier,
        string url,
        string displayName,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        string targetDir = GetTierDir(singleTier);
        Directory.CreateDirectory(targetDir);

        string tempNupkg = Path.Combine(targetDir, $"download_{Guid.NewGuid():N}.nupkg");
        string tempDll = Path.Combine(targetDir, $"extract_{Guid.NewGuid():N}.dll");

        try
        {
            onProgress?.Invoke($"正在连接下载 {displayName}…");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await SharedHttp.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            long? totalBytes = resp.Content.Headers.ContentLength;
            await using (var httpStream = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fs = new FileStream(tempNupkg, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                long received = 0;
                long lastReportTick = 0;
                while (true)
                {
                    int n = await httpStream.ReadAsync(buffer, ct);
                    if (n == 0) break;
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                    received += n;

                    long now = Environment.TickCount64;
                    if (now - lastReportTick >= 120)
                    {
                        lastReportTick = now;
                        if (totalBytes is > 0)
                        {
                            int pct = (int)Math.Clamp(received * 100 / totalBytes.Value, 0, 99);
                            onProgress?.Invoke($"正在下载 {displayName}… {pct}% ({received / 1048576.0:F1} / {totalBytes.Value / 1048576.0:F1} MB)");
                        }
                        else
                        {
                            onProgress?.Invoke($"正在下载 {displayName}… {received / 1048576.0:F1} MB");
                        }
                    }
                }
            }

            onProgress?.Invoke($"正在解压 {displayName} 模型文件…");

            // Extract embedded DLL from .nupkg archive
            using (var zip = ZipFile.OpenRead(tempNupkg))
            {
                ZipArchiveEntry? dllEntry = null;
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                        entry.FullName.Contains("Sdcb.SimdPaddleOCR.Models.", StringComparison.OrdinalIgnoreCase))
                    {
                        dllEntry = entry;
                        break;
                    }
                }
                if (dllEntry is null)
                    throw new InvalidOperationException("模型包结构异常，未找到模型资源文件");

                dllEntry.ExtractToFile(tempDll, overwrite: true);
            }

            // Extract det.onnx, rec.onnx, dict.txt directly from PE manifest resources (zero Assembly.Load, NativeAOT safe)
            ExtractEmbeddedResources(tempDll, targetDir);

            if (!IsSingleTierInstalled(singleTier))
                throw new InvalidOperationException("模型文件校验失败，请重试下载");

            onProgress?.Invoke($"{displayName} 已就绪");
        }
        finally
        {
            TryDelete(tempNupkg);
            TryDelete(tempDll);
        }
    }

    private static void ExtractEmbeddedResources(string dllPath, string targetDir)
    {
        using var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var peReader = new PEReader(fs);
        if (!peReader.HasMetadata)
            throw new InvalidOperationException("模型资源文件缺少元数据");

        var corHeader = peReader.PEHeaders.CorHeader
            ?? throw new InvalidOperationException("无效的 .NET 模型资源包");
        var resDir = corHeader.ResourcesDirectory;
        if (resDir.Size <= 0)
            throw new InvalidOperationException("模型包中未包含内嵌资源");

        var sectionData = peReader.GetSectionData(resDir.RelativeVirtualAddress);
        var mdReader = peReader.GetMetadataReader();

        foreach (var handle in mdReader.ManifestResources)
        {
            var mr = mdReader.GetManifestResource(handle);
            if (!mr.Implementation.IsNil) continue; // only embedded resources

            string resName = mdReader.GetString(mr.Name);
            string? outFile = null;
            if (resName.EndsWith(".det.onnx", StringComparison.OrdinalIgnoreCase)) outFile = "det.onnx";
            else if (resName.EndsWith(".rec.onnx", StringComparison.OrdinalIgnoreCase)) outFile = "rec.onnx";
            else if (resName.EndsWith(".dict.txt", StringComparison.OrdinalIgnoreCase)) outFile = "dict.txt";
            if (outFile is null) continue;

            int offset = checked((int)mr.Offset);
            var reader = sectionData.GetReader(offset, sectionData.Length - offset);
            int byteLen = reader.ReadInt32();
            if (byteLen <= 0 || byteLen > reader.RemainingBytes)
                throw new InvalidOperationException($"模型资源 {outFile} 长度异常");

            string dstPath = Path.Combine(targetDir, outFile);
            string tmpPath = dstPath + ".tmp";
            unsafe
            {
                using var outStream = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
                var span = new ReadOnlySpan<byte>(reader.CurrentPointer, byteLen);
                outStream.Write(span);
            }
            File.Move(tmpPath, dstPath, overwrite: true);
        }
    }

    public static void DeleteAllModels()
    {
        try
        {
            if (Directory.Exists(ModelsRootDir))
                Directory.Delete(ModelsRootDir, recursive: true);
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
