using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;
using SottoAwA.Platform;
using SottoAwA.Services;
using SottoAwA.UI;

namespace SottoAwA.Core;

/// <summary>
/// Central application controller coordinating windows, reactive translation state,
/// global hotkeys, system tray, screenshot capture -> OCR -> overlay/bubble flow, and memory trimming.
/// </summary>
public sealed class AppController : IDisposable
{
    public static AppController Instance { get; private set; } = null!;

    public SettingsStore Store { get; }
    public TranslationOrchestrator Orchestrator { get; }
    public PaddleOcrEngine PaddleOcr { get; } = new();
    public WindowsOcrEngine OcrEngine { get; } = new();
    public VisionOcrService VisionOcr { get; } = new();

    // Shared reactive bubble state
    public State<string> SourceText { get; } = new(string.Empty);
    public State<string> SourceLang { get; } = new("auto");
    public State<string> TargetLang { get; } = new("auto");
    public State<string> DetectedLang { get; } = new(string.Empty);
    public State<string> ResolvedTargetLang { get; } = new("zh-HANS");
    public State<IReadOnlyList<ProviderCardState>> Cards { get; } = new([]);
    public State<bool> IsPinned { get; } = new(false);
    public State<bool> IsDark { get; } = new(true);
    public State<string> StatusBanner { get; } = new(string.Empty);
    public State<bool> ShowHistory { get; } = new(false);
    public State<IReadOnlyList<HistoryItem>> HistoryItems { get; } = new([]);
    public State<int> ReadingFontSize { get; } = new(14);
    public State<string> HotKeyStatus { get; } = new("Ctrl+Alt+A 翻译 · Ctrl+Alt+S 截图 · Ctrl+Alt+D 划词");
    public State<string> ScreenshotHotKeyLabel { get; } = new("Ctrl+Alt+S");
    public State<string> BubbleHotKeyStatus { get; } = new("已生效");
    public State<string> ScreenshotHotKeyStatus { get; } = new("已生效");
    public State<string> SelectionHotKeyStatus { get; } = new("已生效");

    private Window? _mainWindow;
    private readonly List<Window> _snipWindows = [];
    private readonly List<CapturedMonitor> _snipMonitors = [];
    private Window? _settingsWindow;
    private readonly List<Window> _overlayWindows = [];
    private TrayIcon? _trayIcon;
    private Bitmap? _appIconBitmap;
    private readonly List<GlobalHotKeyRegistration> _hotKeys = [];
    private IAppearancePreference? _appearancePref;
    private CancellationTokenSource? _translateCts;
    private long _translateSeq;
    private bool _snipActive;
    private int _disposed;

    public AppController(PlatformServices platform)
    {
        Instance = this;
        Store = new SettingsStore(platform);
        Store.LoadSync();
        Orchestrator = new TranslationOrchestrator(Store);
        ReadingFontSize.Value = Math.Clamp(Store.Settings.ReadingFontSize, 12, 22);
        HistoryItems.Value = [.. Store.History];
    }

    public void AttachMainWindow(Window mainWindow)
    {
        _mainWindow = mainWindow;
        _appIconBitmap = AppIconFactory.CreateTrayIcon(32);
        mainWindow.Icon = _appIconBitmap;

        _appearancePref = mainWindow.Platform.Get<IAppearancePreference>();
        if (mainWindow.Platform.Settings is { } platformSettings)
            platformSettings.Changed += OnSystemAppearanceChanged;

        ApplyThemeToAllWindows();

        // Load saved secrets asynchronously
        _ = Store.LoadSecretsAsync();

        // Minimize to tray instead of quitting on X
        mainWindow.ClosingRequested += e =>
        {
            if (e.Reason == WindowCloseReason.UserClosing)
            {
                e.Cancel = true;
                HideMainWindow();
            }
        };

        // Optional blur auto-hide when unpinned (keep visible while settings or snip are open)
        mainWindow.Deactivated += _ =>
        {
            if (!IsPinned.Peek() && _snipWindows.Count == 0 && _settingsWindow is null)
            {
                // Keep main window accessible via hotkey/tray
            }
        };

        SetupTray(mainWindow.Platform);
        RegisterHotKeys(mainWindow.Platform);
    }

    public void PostToUi(Action action)
    {
        var host = _mainWindow?.Host;
        if (host?.Dispatcher is { } dispatcher) dispatcher.Post(action);
        else action();
    }

    private void OnSystemAppearanceChanged()
    {
        if (Store.Settings.ThemeMode == "system")
            PostToUi(ApplyThemeToAllWindows);
    }

    public bool ComputeIsDark() => Store.Settings.ThemeMode switch
    {
        "dark" => true,
        "light" => false,
        _ => _appearancePref?.PrefersDark ?? Win32ThemeHelper.IsSystemDarkMode(),
    };

    public void ApplyThemeToAllWindows()
    {
        bool dark = ComputeIsDark();
        IsDark.Value = dark;
        var winTheme = dark ? WindowTheme.Dark : WindowTheme.Light;

        void Apply(Window? w)
        {
            if (w is null || w.IsClosed) return;
            w.Theme = winTheme;
            if (w.Host?.Root is { } root)
            {
                ShadcnTheme.Apply(
                    root,
                    dark: dark,
                    baseColor: ShadcnBaseColor.Neutral,
                    accent: ShadcnAccentColor.Blue,
                    radius: ShadcnRadius.Md);
            }
        }

        Apply(_mainWindow);
        Apply(_settingsWindow);
        foreach (var ov in _overlayWindows) Apply(ov);
    }

    public void ToggleThemeQuick()
    {
        var next = IsDark.Peek() ? "light" : "dark";
        var s = Store.Settings;
        s.ThemeMode = next;
        _ = Store.SaveSettingsAsync(s);
        ApplyThemeToAllWindows();
    }

    public void TogglePinned()
    {
        bool next = !IsPinned.Peek();
        IsPinned.Value = next;
        if (_mainWindow is not null && !_mainWindow.IsClosed)
            _mainWindow.Topmost = next;
    }

    public void ShowMainWindow(bool focus = true)
    {
        if (_mainWindow is null || _mainWindow.IsClosed) return;
        _mainWindow.Show();
        if (focus)
        {
            _mainWindow.BringToFront();
            _mainWindow.Activate();
        }
    }

    public void ToggleMainWindow()
    {
        if (_mainWindow is null || _mainWindow.IsClosed) return;
        if (_mainWindow.IsVisible && _mainWindow.IsActive)
            HideMainWindow();
        else
            ShowMainWindow(focus: true);
    }

    public void HideMainWindow()
    {
        if (_mainWindow is null || _mainWindow.IsClosed) return;
        _mainWindow.Hide();
        TrimIdleMemory();
    }

    public void TrimIdleMemory()
    {
        try
        {
            _mainWindow?.Host?.TrimMemory(aggressive: true);
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }
        catch { }
    }

    // ---- Translation Flow ----

    public void SubmitTranslation(string? overrideText = null)
    {
        string text = (overrideText ?? SourceText.Peek()).Trim();
        if (overrideText is not null)
            SourceText.Value = text;

        if (text.Length == 0)
        {
            Cards.Value = [];
            DetectedLang.Value = string.Empty;
            StatusBanner.Value = string.Empty;
            return;
        }

        _translateCts?.Cancel();
        _translateCts?.Dispose();
        var cts = new CancellationTokenSource();
        _translateCts = cts;
        long seq = Interlocked.Increment(ref _translateSeq);

        string srcLang = SourceLang.Peek();
        string reqTarget = TargetLang.Peek();
        string resolvedTarget = LangDetector.ResolveTargetLanguage(text, reqTarget, Store.Settings.DefaultTargetLang);
        string dominant = LangDetector.DetectDominant(text);

        var providers = Orchestrator.GetEnabledProviders();
        var initialCards = providers
            .Select(p => new ProviderCardState(p.Id, p.DisplayName, CardStatus.Loading, string.Empty, null, false))
            .ToArray();

        Reactive.Batch(() =>
        {
            ShowHistory.Value = false;
            StatusBanner.Value = string.Empty;
            ResolvedTargetLang.Value = resolvedTarget;
            if (srcLang == "auto") DetectedLang.Value = dominant;
            Cards.Value = initialCards;
        });

        var request = new TranslationRequest(text, srcLang, resolvedTarget, AllowDictionary: true);
        int historySaved = 0;

        foreach (var provider in providers)
        {
            var localProvider = provider;
            _ = Task.Run(async () =>
            {
                try
                {
                    long lastStreamTick = 0;
                    Action<string>? streamCb = localProvider.SupportsStreaming
                        ? partial =>
                        {
                            long now = Environment.TickCount64;
                            if (now - lastStreamTick < 45) return;
                            lastStreamTick = now;
                            PostToUi(() =>
                            {
                                if (seq != Volatile.Read(ref _translateSeq)) return;
                                UpdateCard(localProvider.Id, c => c with
                                {
                                    Status = CardStatus.Streaming,
                                    Text = partial,
                                    ErrorMessage = null,
                                });
                            });
                        }
                        : null;

                    var result = await localProvider.TranslateAsync(request, streamCb, cts.Token);
                    if (cts.IsCancellationRequested) return;

                    bool saveFirst = Interlocked.CompareExchange(ref historySaved, 1, 0) == 0;
                    if (saveFirst)
                    {
                        Store.AddHistory(text, result.Text, srcLang == "auto" ? (result.DetectedLang ?? dominant) : srcLang, resolvedTarget, localProvider.DisplayName);
                    }

                    PostToUi(() =>
                    {
                        if (seq != Volatile.Read(ref _translateSeq)) return;
                        if (srcLang == "auto" && !string.IsNullOrEmpty(result.DetectedLang))
                            DetectedLang.Value = result.DetectedLang;
                        UpdateCard(localProvider.Id, c => c with
                        {
                            Status = CardStatus.Done,
                            Text = result.Text,
                            ErrorMessage = null,
                            Dictionary = result.Dictionary,
                            DetectedLang = result.DetectedLang,
                        });
                        if (saveFirst)
                        {
                            HistoryItems.Value = [.. Store.History];
                            if (Store.Settings.AutoCopyFirstResult && _mainWindow is not null)
                                _ = _mainWindow.Platform.Clipboard.SetTextAsync(result.Text);
                        }
                    });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    PostToUi(() =>
                    {
                        if (seq != Volatile.Read(ref _translateSeq)) return;
                        UpdateCard(localProvider.Id, c => c with
                        {
                            Status = CardStatus.Error,
                            ErrorMessage = ex.Message,
                        });
                    });
                }
            }, cts.Token);
        }
    }

    public void RetryProvider(string providerId)
    {
        var provider = Orchestrator.FindProvider(providerId);
        string text = SourceText.Peek().Trim();
        if (provider is null || text.Length == 0) return;

        long seq = Volatile.Read(ref _translateSeq);
        string srcLang = SourceLang.Peek();
        string resolvedTarget = ResolvedTargetLang.Peek();
        var request = new TranslationRequest(text, srcLang, resolvedTarget, AllowDictionary: true);

        UpdateCard(providerId, c => c with { Status = CardStatus.Loading, ErrorMessage = null, Text = string.Empty });
        var ct = _translateCts?.Token ?? CancellationToken.None;

        _ = Task.Run(async () =>
        {
            try
            {
                var res = await provider.TranslateAsync(request, null, ct);
                PostToUi(() =>
                {
                    if (seq != Volatile.Read(ref _translateSeq)) return;
                    UpdateCard(providerId, c => c with
                    {
                        Status = CardStatus.Done,
                        Text = res.Text,
                        ErrorMessage = null,
                        Dictionary = res.Dictionary,
                    });
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                PostToUi(() =>
                {
                    if (seq != Volatile.Read(ref _translateSeq)) return;
                    UpdateCard(providerId, c => c with { Status = CardStatus.Error, ErrorMessage = ex.Message });
                });
            }
        }, ct);
    }

    public void ToggleCardCollapsed(string providerId)
    {
        UpdateCard(providerId, c => c with { Collapsed = !c.Collapsed });
    }

    public void SwapLanguages()
    {
        string curSrc = SourceLang.Peek();
        string curTgt = TargetLang.Peek();
        string det = DetectedLang.Peek();
        string resTgt = ResolvedTargetLang.Peek();

        string effectiveSrc = curSrc == "auto" ? (string.IsNullOrEmpty(det) ? "en" : det) : curSrc;
        string effectiveTgt = curTgt == "auto" ? resTgt : curTgt;
        if (effectiveSrc == effectiveTgt) return;

        Reactive.Batch(() =>
        {
            SourceLang.Value = effectiveTgt;
            TargetLang.Value = effectiveSrc;
            DetectedLang.Value = string.Empty;
            ResolvedTargetLang.Value = effectiveSrc;
        });

        if (!string.IsNullOrWhiteSpace(SourceText.Peek()))
            SubmitTranslation();
    }

    private void UpdateCard(string providerId, Func<ProviderCardState, ProviderCardState> transform)
    {
        Cards.Update(list =>
        {
            var next = new ProviderCardState[list.Count];
            for (int i = 0; i < list.Count; i++)
                next[i] = list[i].ProviderId == providerId ? transform(list[i]) : list[i];
            return next;
        });
    }

    // ---- Selection Translation (Ctrl+Alt+D) ----

    public void TriggerSelectionTranslate()
    {
        if (_mainWindow is null) return;
        var clipboard = _mainWindow.Platform.Clipboard;
        _ = Task.Run(async () =>
        {
            var selected = await Win32SelectionReader.CaptureSelectionAsync(clipboard);
            PostToUi(() =>
            {
                ShowMainWindow(focus: true);
                if (!string.IsNullOrWhiteSpace(selected))
                {
                    SubmitTranslation(selected);
                }
                else
                {
                    StatusBanner.Value = "未检测到选中文本，请直接输入或使用截图翻译";
                }
            });
        });
    }

    // ---- Screenshot Translation (Ctrl+Alt+S) ----

    public void StartScreenshotTranslate(bool forceBubbleMode = false)
    {
        if (_snipActive) return;
        _snipActive = true;

        // Snapshot AwAUI Screen geometry on UI thread before moving to capture worker
        var awScreens = _mainWindow?.Platform.Screens.IsSupported == true
            ? _mainWindow.Platform.Screens.All.ToArray()
            : null;

        // Speculatively pre-warm PaddleOCR worker during user drag gesture (eliminates perceived cold-start!)
        _ = PrewarmOcrAsync();

        // Hide unpinned main window briefly so it doesn't obstruct any screen
        bool wasMainVisible = _mainWindow is { IsVisible: true, IsClosed: false };
        if (wasMainVisible && !IsPinned.Peek())
            _mainWindow!.Hide();

        _ = Task.Run(async () =>
        {
            if (wasMainVisible && !IsPinned.Peek())
                await Task.Delay(16);

            List<CapturedMonitor> monitors;
            try
            {
                monitors = Win32ScreenCapture.CaptureAllMonitors(awScreens);
            }
            catch (Exception ex)
            {
                _snipActive = false;
                PostToUi(() =>
                {
                    ShowMainWindow(focus: true);
                    StatusBanner.Value = "截屏失败：" + ex.Message;
                });
                return;
            }

            PostToUi(() => OpenSnipOverlays(monitors, forceBubbleMode));
        });
    }

    private void OpenSnipOverlays(List<CapturedMonitor> monitors, bool forceBubbleMode)
    {
        CloseAllSnipOverlays(disposeMonitors: true);
        _snipActive = true;
        _snipMonitors.AddRange(monitors);

        Window? cursorWindow = null;

        foreach (var mon in monitors)
        {
            var localMon = mon;
            var snipView = new SnipOverlayView
            {
                Monitor = localMon,
                ShowHint = localMon.ContainsCursor || monitors.Count == 1,
                OnCompleted = (chosenMonitor, physRect, localLogicalRect) =>
                {
                    // Crop from chosen monitor FIRST, then immediately close & free ALL monitors!
                    Bitmap cropped = chosenMonitor.Crop(physRect);
                    Rect monBounds = chosenMonitor.WindowBounds;
                    Rect monWork = chosenMonitor.WorkingArea;
                    double monScale = chosenMonitor.DpiScale;

                    CloseAllSnipOverlays(disposeMonitors: true);
                    HandleSnipResult(cropped, monBounds, monWork, localLogicalRect, monScale, forceBubbleMode);
                },
                OnCancelled = () =>
                {
                    CloseAllSnipOverlays(disposeMonitors: true);
                    TrimIdleMemory();
                },
            };

            var win = new Window(new WindowOptions
            {
                Title = "Sotto 截图翻译",
                Position = new Point(localMon.WindowBounds.X, localMon.WindowBounds.Y),
                Size = new Size(localMon.WindowBounds.Width, localMon.WindowBounds.Height),
                Decorations = WindowDecorations.None,
                Resizable = false,
                Topmost = true,
                ShowInTaskbar = false,
                StartupLocation = WindowStartupLocation.Manual,
                CornerPreference = WindowCornerPreference.None,
            })
            {
                Content = snipView,
            };

            win.Closed += _ =>
            {
                _snipWindows.Remove(win);
                if (_snipWindows.Count == 0)
                    _snipActive = false;
            };

            _snipWindows.Add(win);
            win.Show();
            if (localMon.ContainsCursor)
                cursorWindow = win;
        }

        (cursorWindow ?? _snipWindows.FirstOrDefault())?.Activate();
    }

    private void CloseAllSnipOverlays(bool disposeMonitors)
    {
        var wins = _snipWindows.ToArray();
        _snipWindows.Clear();
        _snipActive = false;

        foreach (var win in wins)
        {
            if (!win.IsClosed)
                win.Close();
        }

        if (disposeMonitors)
        {
            foreach (var mon in _snipMonitors)
            {
                try { mon.Dispose(); } catch { }
            }
            _snipMonitors.Clear();
        }
    }

    private void HandleSnipResult(
        Bitmap cropped,
        Rect monitorBounds,
        Rect monitorWorkArea,
        Rect localLogicalRect,
        double dpiScale,
        bool forceBubbleMode)
    {
        bool useOverlay = !forceBubbleMode && Store.Settings.ScreenshotMode == "overlay";
        if (!useOverlay)
        {
            RunBubbleOcrFlow(cropped);
            return;
        }

        double globalX = monitorBounds.X + localLogicalRect.X;
        double globalY = monitorBounds.Y + localLogicalRect.Y;
        OpenImageOverlayWindow(cropped, globalX, globalY, localLogicalRect.Width, localLogicalRect.Height, monitorWorkArea, dpiScale);
    }

    /// <summary>
    /// Speculatively warms up the local PP-OCRv6 worker while the user drags the screenshot box.
    /// </summary>
    public Task PrewarmOcrAsync()
    {
        var s = Store.Settings;
        if (string.Equals(s.OcrEngineMode, "paddle", StringComparison.OrdinalIgnoreCase) &&
            PaddleOcrModelManager.IsTierInstalled(s.PaddleOcrTier))
        {
            return Task.Run(() => PaddleOcr.PrewarmAsync(s.PaddleOcrTier));
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Unified OCR entry point: routes to local PP-OCRv6 SIMD worker, Vision LLM, or enhanced Windows OCR,
    /// with seamless automatic fallback so screenshot translation never breaks.
    /// </summary>
    public async Task<IReadOnlyList<OcrLine>> RecognizeImageAsync(Bitmap bitmap, CancellationToken ct = default)
    {
        var s = Store.Settings;
        if (string.Equals(s.OcrEngineMode, "paddle", StringComparison.OrdinalIgnoreCase))
        {
            if (PaddleOcrModelManager.IsTierInstalled(s.PaddleOcrTier))
            {
                try
                {
                    return await PaddleOcr.RecognizeAsync(bitmap, s.PaddleOcrTier, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    if (!s.OcrFallbackToLocal) throw;
                }
            }
            // Gracefully fall back to Windows OCR when model is not yet downloaded
            return await OcrEngine.RecognizeAsync(bitmap, ct: ct);
        }

        if (string.Equals(s.OcrEngineMode, "vision", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return await VisionOcr.RecognizeAsync(bitmap, s.VisionBaseUrl, s.VisionModel, Store.VisionApiKey, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                if (!s.OcrFallbackToLocal) throw;
                if (PaddleOcrModelManager.IsTierInstalled(s.PaddleOcrTier))
                {
                    try { return await PaddleOcr.RecognizeAsync(bitmap, s.PaddleOcrTier, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }
        }

        return await OcrEngine.RecognizeAsync(bitmap, ct: ct);
    }

    private void RunBubbleOcrFlow(Bitmap cropped)
    {
        ShowMainWindow(focus: true);
        StatusBanner.Value = "正在识别截图文字…";
        Cards.Value = [];

        _ = Task.Run(async () =>
        {
            try
            {
                var lines = await RecognizeImageAsync(cropped);
                string text = string.Join("\n", lines.Select(l => l.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
                PostToUi(() =>
                {
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        StatusBanner.Value = "未识别到文字，请框选包含清晰文字的区域";
                    }
                    else
                    {
                        StatusBanner.Value = string.Empty;
                        SubmitTranslation(text);
                    }
                });
            }
            catch (Exception ex)
            {
                PostToUi(() => StatusBanner.Value = "文字识别失败：" + ex.Message);
            }
            finally
            {
                cropped.Dispose();
            }
        });
    }

    private void OpenImageOverlayWindow(
        Bitmap cropped,
        double logicalX,
        double logicalY,
        double logicalW,
        double logicalH,
        Rect monitorWorkArea,
        double dpiScale)
    {
        // Keep floating overlay comfortable and clamp cleanly inside THAT monitor's working area
        double maxImgW = Math.Max(320, Math.Min(960, monitorWorkArea.Width - 64));
        double maxImgH = Math.Max(200, Math.Min(640, monitorWorkArea.Height - 160));
        double imgW = Math.Clamp(logicalW, 180, maxImgW);
        double aspect = logicalH / Math.Max(1.0, logicalW);
        double imgH = Math.Clamp(imgW * aspect, 80, maxImgH);
        if (imgH < maxImgH && logicalW < 180)
            imgH = Math.Clamp(logicalH, 80, maxImgH);

        double winW = Math.Max(520, imgW + 24);
        double baseWinH = imgH + 104;
        double currentWinW = winW;
        double currentWinH = baseWinH;
        bool compareOpen = false;
        bool textPanelOpen = false;

        // Clamp position inside the monitor where the user actually snipped (supports negative X/Y secondary displays!)
        double posX = logicalX - 10;
        double posY = logicalY - 34;
        double minX = monitorWorkArea.X + 8;
        double minY = monitorWorkArea.Y + 8;
        double maxX = monitorWorkArea.X + monitorWorkArea.Width - winW - 8;
        double maxY = monitorWorkArea.Y + monitorWorkArea.Height - baseWinH - 8;
        posX = maxX >= minX ? Math.Clamp(posX, minX, maxX) : minX;
        posY = maxY >= minY ? Math.Clamp(posY, minY, maxY) : minY;

        Window? overlayWin = null;
        void SyncOverlaySize()
        {
            if (overlayWin is null || overlayWin.IsClosed) return;
            double maxW = Math.Max(540, monitorWorkArea.Width - 24);
            double maxH = Math.Max(260, monitorWorkArea.Height - 24);
            currentWinW = compareOpen ? Math.Max(580, imgW * 2 + 32) : Math.Max(520, imgW + 24);
            currentWinH = textPanelOpen ? baseWinH + 188 : baseWinH;
            overlayWin.Resize(new Size((float)Math.Min(currentWinW, maxW), (float)Math.Min(currentWinH, maxH)));
            overlayWin.EnsureOnScreen();
        }

        var view = new ImageOverlayView
        {
            SourceBitmap = cropped,
            ImageDisplayWidth = imgW,
            ImageDisplayHeight = imgH,
            DpiScale = dpiScale,
            InitialTargetLang = Store.Settings.DefaultTargetLang,
            OnCompareToggled = isCompare =>
            {
                compareOpen = isCompare;
                SyncOverlaySize();
            },
            OnTextPanelToggled = isOpen =>
            {
                textPanelOpen = isOpen;
                SyncOverlaySize();
            },
            OnSendToBubble = text =>
            {
                ShowMainWindow(focus: true);
                SubmitTranslation(text);
            },
            OnRequestClose = () =>
            {
                if (overlayWin is not null && !overlayWin.IsClosed)
                    overlayWin.Close();
            },
        };

        overlayWin = new Window(new WindowOptions
        {
            Title = "截图翻译结果",
            Position = new Point((float)posX, (float)posY),
            Size = new Size((float)winW, (float)baseWinH),
            MinWidth = 480,
            MinHeight = 180,
            Decorations = WindowDecorations.None,
            Resizable = true,
            Topmost = true,
            ShowInTaskbar = false,
            StartupLocation = WindowStartupLocation.Manual,
            CornerPreference = WindowCornerPreference.Round,
            Theme = ComputeIsDark() ? WindowTheme.Dark : WindowTheme.Light,
        })
        {
            Content = view,
        };

        overlayWin.Closed += _ =>
        {
            _overlayWindows.Remove(overlayWin);
            cropped.Dispose();
            TrimIdleMemory();
        };

        _overlayWindows.Add(overlayWin);
        overlayWin.Show();
        if (overlayWin.Host?.Root is { } root)
        {
            ShadcnTheme.Apply(root, dark: ComputeIsDark(), baseColor: ShadcnBaseColor.Neutral, accent: ShadcnAccentColor.Blue, radius: ShadcnRadius.Md);
        }
        overlayWin.Activate();
    }

    // ---- Settings Window ----

    public void OpenSettingsWindow()
    {
        if (_settingsWindow is not null && !_settingsWindow.IsClosed)
        {
            _settingsWindow.BringToFront();
            _settingsWindow.Activate();
            return;
        }

        var win = new Window(new WindowOptions
        {
            Title = "Sotto 设置",
            Size = new Size(680, 520),
            MinWidth = 600,
            MinHeight = 460,
            StartupLocation = WindowStartupLocation.CenterScreen,
            CornerPreference = WindowCornerPreference.Round,
            Theme = ComputeIsDark() ? WindowTheme.Dark : WindowTheme.Light,
        })
        {
            Icon = _appIconBitmap,
            Content = new SettingsView
            {
                OnSaved = () =>
                {
                    ReadingFontSize.Value = Math.Clamp(Store.Settings.ReadingFontSize, 12, 22);
                    ApplyThemeToAllWindows();
                    ReloadHotKeys();
                },
                OnRequestClose = () => _settingsWindow?.Close(),
            },
        };

        win.Closed += _ =>
        {
            if (_settingsWindow == win) _settingsWindow = null;
            TrimIdleMemory();
        };

        _settingsWindow = win;
        win.Show();
        if (win.Host?.Root is { } root)
        {
            ShadcnTheme.Apply(root, dark: ComputeIsDark(), baseColor: ShadcnBaseColor.Neutral, accent: ShadcnAccentColor.Blue, radius: ShadcnRadius.Md);
        }
        win.Activate();
    }

    // ---- Tray & Global HotKeys ----

    private void SetupTray(PlatformServices platform)
    {
        if (!platform.Tray.IsSupported) return;

        var tray = platform.Tray.Create();
        tray.Icon = _appIconBitmap;
        tray.ToolTip = "SottoAwA — 轻量原生翻译助手";
        tray.ClickBehavior = TrayIconClickBehavior.ClickOpensActionRightClickOpensMenu;
        tray.Clicked += () => PostToUi(ToggleMainWindow);
        tray.IsVisible = true;
        _trayIcon = tray;
        RebuildTrayMenu();
    }

    private void RebuildTrayMenu()
    {
        if (_trayIcon is null) return;
        var s = Store.Settings;
        static string WithKey(string label, string? key) =>
            string.IsNullOrWhiteSpace(key) ? label : $"{label} ({key})";

        var menu = new NativeMenu();
        menu.Items.Add(new NativeMenuItem(WithKey("打开翻译面板", s.HotKeyBubble), () => PostToUi(() => ShowMainWindow(true))));
        menu.Items.Add(new NativeMenuItem(WithKey("截图翻译", s.HotKeyScreenshot), () => PostToUi(() => StartScreenshotTranslate())));
        menu.Items.Add(new NativeMenuItem(WithKey("划词翻译", s.HotKeySelection), () => PostToUi(TriggerSelectionTranslate)));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(new NativeMenuItem("切换深浅主题", () => PostToUi(ToggleThemeQuick)));
        menu.Items.Add(new NativeMenuItem("设置…", () => PostToUi(OpenSettingsWindow)));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(new NativeMenuItem("退出 SottoAwA", QuitApplication) { Role = NativeMenuItemRole.Quit });

        _trayIcon.Menu = menu;
        menu.NotifyChanged();
    }

    public void ReloadHotKeys()
    {
        if (_mainWindow is null || _mainWindow.IsClosed) return;
        RegisterHotKeys(_mainWindow.Platform);
        RebuildTrayMenu();
    }

    private void RegisterHotKeys(PlatformServices platform)
    {
        foreach (var hk in _hotKeys)
        {
            try { hk.Dispose(); } catch { }
        }
        _hotKeys.Clear();

        if (!platform.HotKeys.IsSupported)
        {
            HotKeyStatus.Value = "当前环境不支持全局快捷键，可通过托盘或按钮操作";
            BubbleHotKeyStatus.Value = "不支持";
            ScreenshotHotKeyStatus.Value = "不支持";
            SelectionHotKeyStatus.Value = "不支持";
            return;
        }

        (string? BoundLabel, string Status) BindConfigured(string? configured, Action callback)
        {
            if (string.IsNullOrWhiteSpace(configured))
                return (null, "未绑定");

            if (!HotKeyParser.TryParse(configured, out var gesture, out var normalized))
                return (null, "格式无效");

            try
            {
                var reg = platform.HotKeys.Register(gesture, () => PostToUi(callback));
                if (reg is not null)
                {
                    _hotKeys.Add(reg);
                    return (normalized, "已生效");
                }
            }
            catch
            {
                // Occupied by another application
            }
            return (null, "被其他软件占用");
        }

        var s = Store.Settings;
        var (boundBubble, bubbleSt) = BindConfigured(s.HotKeyBubble, ToggleMainWindow);
        var (boundSnip, snipSt) = BindConfigured(s.HotKeyScreenshot, () => StartScreenshotTranslate());
        var (boundSelect, selectSt) = BindConfigured(s.HotKeySelection, TriggerSelectionTranslate);

        Reactive.Batch(() =>
        {
            BubbleHotKeyStatus.Value = bubbleSt;
            ScreenshotHotKeyStatus.Value = snipSt;
            SelectionHotKeyStatus.Value = selectSt;
            ScreenshotHotKeyLabel.Value = boundSnip ?? (string.IsNullOrWhiteSpace(s.HotKeyScreenshot) ? "未绑定" : s.HotKeyScreenshot);

            var parts = new List<string>(3);
            if (boundBubble is not null) parts.Add($"{boundBubble} 翻译");
            if (boundSnip is not null) parts.Add($"{boundSnip} 截图");
            if (boundSelect is not null) parts.Add($"{boundSelect} 划词");
            HotKeyStatus.Value = parts.Count > 0 ? string.Join(" · ", parts) : "可在「设置 → 快捷键」自定义全局快捷键";
        });
    }

    public void QuitApplication()
    {
        Dispose();
        if (Application.Current?.Lifetime is DesktopApplicationLifetime desktop)
            desktop.Shutdown(0);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { CloseAllSnipOverlays(disposeMonitors: true); } catch { }
        try { _translateCts?.Cancel(); } catch { }
        try { _translateCts?.Dispose(); } catch { }
        _translateCts = null;

        foreach (var hk in _hotKeys)
        {
            try { hk.Dispose(); } catch { }
        }
        _hotKeys.Clear();

        try { _trayIcon?.Dispose(); } catch { }
        _trayIcon = null;

        try { PaddleOcr.Dispose(); } catch { }
        try { OcrEngine.Dispose(); } catch { }
        try { _appIconBitmap?.Dispose(); } catch { }
        _appIconBitmap = null;
    }
}
