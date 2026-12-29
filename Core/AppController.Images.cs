using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using SottoAwA.Platform;
using SottoAwA.Services;

namespace SottoAwA.Core;

public sealed record BatchPage(string Name, string Source, string Translation, string? Error);

public sealed partial class AppController
{
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _imageJob;
    public State<bool> Watching { get; } = new(false);
    public State<bool> BatchRunning { get; } = new(false);
    public State<IReadOnlyList<BatchPage>> Pages { get; } = new([]);
    public State<string> JobMessage { get; } = new("");

    private bool HasBatchResults()
    {
        if (!BatchRunning.Peek() && Pages.Peek().Count == 0) return false;
        ShowMainWindow();
        ShowHistory.Value = false;
        StatusBanner.Value = BatchRunning.Peek() ? "请先停止批量任务" : "请先导出或点「完成」关闭批量结果";
        return true;
    }

    public void StopImageJob()
    {
        if (_imageJob is null) return;
        _imageJob.Cancel();
        _imageJob = null;
        if (Watching.Peek())
        {
            Watching.Value = false;
            if (_mainWindow is { IsClosed: false }) _mainWindow.ExcludeFromCapture = false;
            StopTranslation();
            StatusBanner.Value = "已停止固定区域识别";
            if (Volatile.Read(ref _disposed) == 0) RebuildTrayMenu();
        }
        if (BatchRunning.Peek())
        {
            JobMessage.Value = $"已停止 · 已处理 {Pages.Peek().Count} 张";
            StatusBanner.Value = Pages.Peek().Count == 0 ? "已停止批量处理" : "";
        }
        else JobMessage.Value = "";
        BatchRunning.Value = false;
    }

    public void ToggleWatch()
    {
        if (Watching.Peek()) StopImageJob();
        else StartScreenshotTranslate(mode: "watch");
    }

    private void StartWatch(Bitmap initial, PixelRect region, string device, PixelRect bounds, Rect work, Rect selection, Rect monitor)
    {
        ClearSource();
        SetAction("default");
        Pages.Value = [];
        bool translate = Orchestrator.GetEnabledProviders().Count > 0;
        int seconds = Math.Clamp(Store.Settings.CaptureIntervalSeconds, 1, 30);
        if (_mainWindow is { } window)
        {
            // Keep the result outside the captured area whenever a free strip is available.
            window.ExcludeFromCapture = true;
            double width = window.ClientSize.Width;
            double height = window.ClientSize.Height;
            double x = monitor.X + selection.X;
            double y = monitor.Y + selection.Y;
            double right = x + selection.Width + 12;
            double bottom = y + selection.Height + 12;
            if (right + width <= work.X + work.Width) x = right;
            else if (x - width - 12 >= work.X) x -= width + 12;
            else if (bottom + height <= work.Y + work.Height) y = bottom;
            else y -= height + 12;
            window.Position = new Point((float)Math.Clamp(x, work.X, Math.Max(work.X, work.X + work.Width - width)),
                (float)Math.Clamp(y, work.Y, Math.Max(work.Y, work.Y + work.Height - height)));
        }
        ShowMainWindow();
        Watching.Value = true;
        RebuildTrayMenu();
        var job = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _imageJob = job;
        string label = translate ? "固定区域翻译" : "固定区域本地识别";
        if (!translate) LocalOcrText.Value = true;
        JobMessage.Value = $"{label} · 每 {seconds} 秒检查变化";
        _ = Task.Run(async () =>
        {
            var token = job.Token;
            string? previous = null;
            Bitmap? last = null;
            Bitmap? current = initial;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    current ??= Win32ScreenCapture.CaptureRegion(region, device, bounds);
                    if (last is null || !SameImage(last, current))
                    {
                        var lines = await RecognizeImageAsync(current, token, localOnly: true);
                        string text = string.Join("\n", lines.Select(l => l.Text)).Trim();
                        if (text != previous)
                        {
                            previous = text;
                            PostToUi(() =>
                            {
                                if (token.IsCancellationRequested) return;
                                if (translate && text.Length > 0) SubmitTranslation(text, fromWatch: true);
                                else
                                {
                                    CancelText();
                                    Cards.Value = [];
                                    SourceText.Value = text;
                                    LocalOcrText.Value = true;
                                    StatusBanner.Value = text.Length == 0 ? "等待区域内出现文字" : "";
                                }
                            });
                        }
                        last?.Dispose();
                        last = current;
                    }
                    else current.Dispose();
                    current = null;
                    await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Diagnostics.Log("watch", ex);
                PostToUi(() =>
                {
                    if (_imageJob != job) return;
                    StopImageJob();
                    StatusBanner.Value = "已停止 · " + ex.Message;
                });
            }
            finally
            {
                last?.Dispose();
                current?.Dispose();
                PostToUi(job.Dispose);
            }
        });
    }

    private static bool SameImage(Bitmap left, Bitmap right)
    {
        if (left.Width != right.Width || left.Height != right.Height) return false;
        for (int row = 0; row < left.Height; row++)
            if (!left.GetRow(row).SequenceEqual(right.GetRow(row))) return false;
        return true;
    }

    public void PickBatchImages() => PickBatchImages(false);

    public async void PickBatchImages(bool extractOnly)
    {
        if (_mainWindow is null || HasBatchResults()) return;
        try
        {
            var selection = await _mainWindow.Platform.Files.PickFilesAsync(ImageFiles.Options(true));
            if (!selection.IsOk || selection.Value is not { Count: > 0 } files) return;
            PostToUi(() => StartBatch(files, extractOnly));
        }
        catch (Exception ex) { PostToUi(() => StatusBanner.Value = "打开图片失败 · " + ex.Message); }
    }

    private void StartBatch(IReadOnlyList<StorageFile> files, bool extractOnly)
    {
        ClearSource();
        SetAction("default");
        ShowMainWindow();
        Pages.Value = [];
        string source = SourceLang.Peek();
        string target = TargetLang.Peek();
        bool translate = !extractOnly && Orchestrator.GetEnabledProviders().Count > 0;
        string label = translate ? "批量翻译" : "本地提取";
        var job = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = job.Token;
        _imageJob = job;
        BatchRunning.Value = true;
        JobMessage.Value = $"{label} · 0 / {files.Count}";
        _ = Task.Run(async () =>
        {
            int failed = 0;
            try
            {
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    string original = "";
                    string result = "";
                    string? error = null;
                    try
                    {
                        using var bitmap = await ImageFiles.ReadAsync(file, token);
                        var lines = await RecognizeImageAsync(bitmap, token, localOnly: !translate);
                        var regions = ImageTranslateEngine.ExtractRegions(bitmap, lines);
                        if (regions.Count == 0) throw new InvalidOperationException("未识别到文字");
                        original = string.Join("\n", regions.Select(r => r.SourceText));
                        if (translate)
                        {
                            var output = await Orchestrator.TranslateRegionsAsync(regions, source, target, null, token);
                            result = string.Join("\n", output.Regions.Select(r => r.TranslatedText));
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        failed++;
                        error = ex.Message;
                        Diagnostics.Log("batch", ex);
                    }
                    var page = new BatchPage(file.Name, original, result, error);
                    PostToUi(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        Pages.Value = [.. Pages.Peek(), page];
                        JobMessage.Value = $"{label} · {Pages.Peek().Count} / {files.Count}";
                    });
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                PostToUi(() =>
                {
                    if (_imageJob == job)
                    {
                        _imageJob = null;
                        BatchRunning.Value = false;
                        JobMessage.Value = $"{label}完成 · 成功 {files.Count - failed} 张，失败 {failed} 张";
                    }
                    job.Dispose();
                });
            }
        });
    }

    public void CloseBatch()
    {
        StopImageJob();
        Pages.Value = [];
        JobMessage.Value = "";
        StatusBanner.Value = "";
    }

    public async void ExportBatch()
    {
        if (_mainWindow is null) return;
        var pages = Pages.Peek();
        var options = new FilePickerOptions { Title = "导出识别原文与译文", SuggestedFileName = "SottoAwA.txt", DefaultExtension = "txt" };
        options.FileTypes.Add(new FilePickerFileType("文本文件") { Patterns = { "*.txt" } });
        try
        {
            var pick = await _mainWindow.Platform.Files.PickSaveFileAsync(options);
            if (!pick.IsOk || pick.Value is null) return;
            await using (var output = await pick.Value.OpenWriteAsync())
            {
                if (output.CanSeek) output.SetLength(0);
                await using var writer = new StreamWriter(output, Encoding.UTF8);
                foreach (var page in pages)
                {
                    await writer.WriteLineAsync($"【{page.Name}】");
                    await writer.WriteLineAsync(page.Source);
                    await writer.WriteLineAsync(page.Error ?? page.Translation);
                    await writer.WriteLineAsync();
                }
            }
            PostToUi(() => StatusBanner.Value = "批量结果已导出");
        }
        catch (Exception ex) { PostToUi(() => StatusBanner.Value = "导出失败 · " + ex.Message); }
    }
}
