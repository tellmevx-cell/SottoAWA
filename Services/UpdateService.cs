using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SottoAwA.Services;

public sealed record ReleaseInfo(Version Version, string FileName, Uri Asset, Uri Checksums);

public static class UpdateService
{
    private const string Repository = "tellmevx-cell/SottoAWA";
    private const string ReleaseRoot = "https://github.com/" + Repository + "/releases/download/";
    public static readonly Version Current = typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 9, 0);
    public static string DisplayVersion => Current.ToString(3);

    public static async Task<ReleaseInfo?> CheckAsync(CancellationToken ct)
    {
        using var session = NetworkGate.Begin(ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/" + Repository + "/releases/latest");
        request.Headers.UserAgent.ParseAdd("SottoAwA/" + DisplayVersion);
        using var response = await SharedHttp.Client.SendAsync(request, session.Token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(session.Token));
        return ParseRelease(json.RootElement);
    }

    public static ReleaseInfo? ParseRelease(JsonElement root)
    {
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!tag.StartsWith('v') || !Version.TryParse(tag.AsSpan(1), out var version) || version.Build < 0 ||
            tag != "v" + version.ToString(3)) throw new InvalidDataException("发布版本号无效");
        if (version <= Current) return null;
        string exe = $"SottoAwA-{tag}-win-x64.exe";
        Uri Find(string name)
        {
            string expected = ReleaseRoot + tag + "/" + name;
            foreach (var item in root.GetProperty("assets").EnumerateArray())
            {
                if (item.GetProperty("name").GetString() == name &&
                    string.Equals(item.GetProperty("browser_download_url").GetString(), expected, StringComparison.OrdinalIgnoreCase))
                    return new Uri(expected);
            }
            throw new InvalidDataException("此版本缺少官方安装文件或校验清单");
        }
        return new ReleaseInfo(version, exe, Find(exe), Find("SHA256SUMS.txt"));
    }

    public static bool Verify(string manifest, string file, ReadOnlySpan<byte> digest)
    {
        foreach (string row in manifest.TrimStart('\uFEFF').Split('\n'))
        {
            var parts = row.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[1] == file && parts[0].Equals(Convert.ToHexString(digest), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static async Task<string> DownloadAsync(ReleaseInfo release, CancellationToken ct)
    {
        using var job = NetworkGate.Begin(ct);
        job.CancelAfter(TimeSpan.FromMinutes(3));
        string manifest = await SharedHttp.Client.GetStringAsync(release.Checksums, job.Token);
        using var response = await SharedHttp.Client.GetAsync(release.Asset, HttpCompletionOption.ResponseHeadersRead, job.Token);
        response.EnsureSuccessStatusCode();
        string path = Path.Combine(AppContext.BaseDirectory, "SottoAwA.next.exe");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                await using var source = await response.Content.ReadAsStreamAsync(job.Token);
                byte[] buffer = new byte[65536];
                int count;
                while ((count = await source.ReadAsync(buffer, job.Token)) > 0)
                {
                    if (output.Position + count > 100 * 1024 * 1024) throw new InvalidDataException("更新包超出大小限制");
                    await output.WriteAsync(buffer.AsMemory(0, count), job.Token);
                }
                output.Position = 0;
                byte[] hash = await SHA256.HashDataAsync(output, job.Token);
                if (!Verify(manifest, release.FileName, hash)) throw new InvalidDataException("SHA-256 校验失败");
            }
            job.Token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
            return path;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
