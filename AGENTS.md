# AGENTS.md — SottoAwA Engineering & Style Guide

> This document defines the architecture, coding style, AwAUI guardrails, NativeAOT rules, and verification gates for **SottoAwA**. Every AI agent and contributor working on this repository must follow these conventions strictly.

---

## 1. Project Identity & Hard Targets

- **Product**: Ultra-lightweight native Windows desktop translator (multi-engine bubble, Youdao-style in-place screenshot overlay translation, high-accuracy local OCR, custom global hotkeys, system tray).
- **Stack**: `.NET 11` (`net11.0`, `WinExe`) · `AwAUI 0.3.28` (`Shadcn` + `Tailwind v4` + `Lucide`) · `Sdcb.SimdPaddleOCR 3.0.0` (pure C# SIMD, zero native DLLs).
- **Hard Engineering Budgets**:
  - **Single-file NativeAOT**: `~17.6 MB` (`PublishAot=true`), **0 warnings / 0 errors**.
  - **Idle Memory**: `~30 MB` private RAM when minimized to tray (zero permanent OCR/GPU bloat).
  - **Zero Heavy Native Dependencies**: Never introduce WebView2, Electron, OpenCV, ONNX Runtime, Paddle Inference, SkiaSharp, or `CsWinRT` SDK packs.

---

## 2. Repository Structure & Ownership

```text
SottoAwA/
├── Program.cs                     # Entry point: --ocr-worker fast-path (before AwAUI), software renderer default, --gpu/--minimized
├── _Imports.awaui                 # Shared @using imports for all .awaui templates
├── SottoAwA.csproj                # NativeAOT size/trim flags & dependencies (ImplicitUsings=disable, Nullable=enable)
├── Core/
│   ├── Models.cs                  # Records, AppSettings, and source-generated AppJsonContext
│   ├── AppController.cs           # Singleton coordinator: windows, hotkeys, tray, OCR routing & pre-warm
│   ├── AppController.Translation.cs # Text actions, translation memory, history & streaming dispatch
│   ├── AppController.Images.cs    # Watch mode (fixed-region pixel-diff) & multi-image batch OCR/translate/export
│   ├── Diagnostics.cs             # Bounded local error/timing log & startup diagnostics
│   ├── HotKeyParser.cs            # Zero-reflection hotkey parser/formatter
│   ├── LangDetector.cs            # Lightweight language detection & developer naming chips
│   └── SettingsStore.cs           # Atomic settings, credential rotation, history & translation memory
├── Platform/
│   ├── Win32ScreenCapture.cs      # Pure Win32 GDI parallel multi-monitor BitBlt + SIMD alpha fill + CaptureRegion
│   ├── ImageFiles.cs              # Bounded multi-format image file picker & decoder -> BGRA8888
│   ├── PortableUpdate.cs          # Atomic in-place portable AOT EXE swap with ready-event & rollback
│   ├── PaddleOcrEngine.cs         # Host for same-EXE short-lived --ocr-worker subprocess (pre-warm + 30s idle exit)
│   ├── PaddleOcrWorker.cs         # Raw BGRA32 binary pipe worker running PP-OCRv6 (Small/Tiny/Cascade, CPU, no-cls)
│   ├── PaddleOcrModelManager.cs   # On-demand NuGet CDN download + NativeAOT PEReader resource extractor (%LocalAppData%)
│   ├── WindowsOcrEngine.cs        # Fallback offline Windows.Media.Ocr worker + parallel fixed-point grayscale upscale
│   ├── Win32SelectionReader.cs    # Sequence-guarded Ctrl+C selection reader, theme detection, tray icon bitmap factory
│   └── Win32AutoStart.cs          # Non-admin HKCU Run registry auto-start (--minimized)
├── Services/
│   ├── ITranslationProvider.cs    # Provider & IBatchTranslationProvider contracts + SharedHttp (via NetworkGate)
│   ├── NetworkGate.cs             # Global DelegatingHandler enforcing OfflineOnly across all HTTP clients
│   ├── Glossary.cs                # User glossary + inline `code` fragment placeholder protection
│   ├── MicrosoftEdgeProvider.cs   # Keyless Edge batch translation
│   ├── YoudaoWebProvider.cs       # Keyless Youdao translation + English IPA dictionary
│   ├── GoogleTranslateProvider.cs # Keyless Chrome-ex batch + gtx fallback
│   ├── OpenAiProviders.cs         # Bilibili IndexTranslate & OpenAI-compatible SSE streaming (multi-action)
│   ├── VisionOcrService.cs        # OpenAI-compatible Vision LLM OCR (Utf8JsonWriter + JsonDocument)
│   ├── ImageTranslateEngine.cs    # Line grouping, 2px ring color sampling, WCAG-AA contrast, batch translation
│   ├── TranslationOrchestrator.cs # Glossary, translation memory, 128-entry LRU cache & provider routing
│   └── UpdateService.cs           # GitHub Releases vX.Y.Z check & SHA-256 verified portable EXE downloader
└── UI/
    ├── TranslationBubble.awaui    # Frameless main bubble, streaming cards, history drawer
    ├── SnipOverlayView.awaui      # Per-monitor 120fps DrawingSurface snip overlay
    ├── ImageOverlayView.awaui     # In-place translated overlay, side-by-side compare, selectable OCR text drawer
    ├── SettingsView.awaui         # Two-column settings (General, Engines, OCR, Hotkeys)
    └── BrandIcons.cs              # Static pre-parsed SVG icon cache
```

Keep boundaries strict:
- `Platform/` holds Win32 P/Invoke and OS/worker isolation; no UI logic.
- `Services/` holds pure translation/OCR HTTP and domain algorithms; no `Window` references.
- `Core/` coordinates state and lifecycle.
- `UI/` holds `.awaui` views and static SVG assets.

---

## 3. AwAUI 0.3.28 Hard Rules (Do Not Violate)

1. **Only 7 Intrinsic Tags**: `div`, `text`, `span`, `img`, `input`, `textarea`, `svg`. Never hallucinate HTML tags like `<p>`, `<h1>`, `<button>`, `<label>`, `<section>`, or `<ul>`.
2. **Attribute Casing**:
   - Intrinsic tags use lowercase `class="..."`.
   - C# components (`<Button>`, `<Input>`, `<Image>`, `<SelectTrigger>`, `<Svg>`, `<Badge>`) use PascalCase `Class="..."`.
3. **Built-in Namespace Isolation**: `SottoAwA.csproj` sets `<AwAUIMarkupBuiltInNamespaces>none</AwAUIMarkupBuiltInNamespaces>`. Always use `AwAUI.Shadcn` components imported via `_Imports.awaui`.
4. **`[State]` Naming Rule (`AW1010`)**: `[State] string _foo = "";` source-generates a PascalCase property `Foo`. **Always read and write `Foo`, never `_foo`**, inside both markup and `@code` (otherwise reactivity breaks and `AW1010` fires).
5. **Scoped CSS vs Child Components**: `<style>` blocks inside `.awaui` do **not** match child C# components like `<Button>`. Style `<Button>` active/highlight states via `Variant="..."` and Tailwind utility classes in `Class="..."` (e.g., `bg-primary text-primary-foreground`).
6. **Frameless Window Drag Rule**: **Never** put `@onpointerdown="...BeginDragMove()"` on a container that wraps interactive buttons or inputs — Win32's modal drag loop swallows pointer clicks on descendants. Always place a dedicated sibling `.drag-strip` beside interactive button clusters.
7. **`PixelRect` Disambiguation**: When `using AwAUI;` is in scope, `AwAUI.PixelRect` collides with `SottoAwA.Core.PixelRect`. Always add `using PixelRect = SottoAwA.Core.PixelRect;` or fully qualify it.
8. **High-Frequency Interactive Drawing**: Overlays like screenshot selection (`SnipOverlayView.awaui`) must render via `DrawingSurface` invalidation rather than rebuilding DOM elements per pointer move.

---

## 4. NativeAOT & C# Code Style Rules

- **Explicit Usings & Nullability**: `<ImplicitUsings>disable</ImplicitUsings>` and `<Nullable>enable</Nullable>`. Keep explicit `using` directives tidy and handle nullable types cleanly without `!` abuse.
- **File-Scoped Namespaces & Sealing**: Always use file-scoped namespaces (`namespace SottoAwA.Platform;`) and mark classes/records `sealed` by default.
- **Zero-Reflection JSON**:
  - Never call reflection-based `JsonSerializer.Serialize(obj)` or `JsonSerializer.Deserialize<T>(json)`.
  - Either register DTOs in `AppJsonContext` (`Core/Models.cs`) and pass `AppJsonContext.Default.<Type>`, or manually use `Utf8JsonWriter` + `JsonDocument` (as in `VisionOcrService.cs` and `GoogleTranslateProvider.cs`).
- **Source-Generated P/Invoke (`[LibraryImport]`)**:
  - Prefer `[LibraryImport]` over `[DllImport]` on `partial` classes/methods.
  - Use `unsafe` blittable structs (`fixed ushort`, `sizeof(...)`) instead of `MarshalAs(UnmanagedType.ByValTStr)` so AOT emits zero marshalling warnings.
- **Source-Generated Regex**: Always use `[GeneratedRegex(...)]` on `partial` classes.
- **No Dynamic Assembly Loading**: Never use `Assembly.Load` / `Assembly.LoadFrom` for external files; inspect .NET resource assemblies via `System.Reflection.PortableExecutable.PEReader` + `System.Reflection.Metadata.MetadataReader` (see `PaddleOcrModelManager.cs`).
- **Thread Safety & UI Dispatch**:
  - Never mutate AwAUI `State<T>` or `Window` properties from background threads. Always marshal back via `AppController.Instance.PostToUi(...)`.
  - Guard async flows with `CancellationToken` and monotonic sequence counters (`Interlocked.Increment`) so stale responses never overwrite newer UI state.

---

## 5. Performance, Memory & Lifecycle Discipline

1. **Same-EXE Short-Lived Worker Pattern (OCR)**:
   - Heavy transient inference (`PP-OCRv6`) runs in a child process launched from the same executable (`SottoAwA.exe --ocr-worker <tier> <modelsRoot>`), intercepted on line 1 of `Program.Main` before AwAUI boots.
   - Communicate via **raw binary stdin/stdout framing** (raw `BGRA32` pixels — no PNG encode/decode, no Base64, no JSON).
   - Speculatively pre-warm (`AppController.PrewarmOcrAsync()`) when the screenshot hotkey fires so the model loads during the user's drag gesture.
   - Auto-exit the worker after 30s idle so the OS reclaims **100%** of physical and private RAM.
   - Keep `OcrBackend.Cpu` and `UseDirectionClassification = false` for desktop screenshots (avoids ~200 MB non-reclaimable Vulkan driver bloat and unnecessary 180° classification).
2. **Idempotent `Dispose()` (Mandatory)**:
   - Both `QuitApplication()` and `Application.OnExit()` may trigger disposal.
   - Any class owning `SemaphoreSlim`, `Timer`, or child `Process` handles **must** guard `Dispose()` with `if (Interlocked.Exchange(ref _disposed, 1) != 0) return;` to avoid `ObjectDisposedException` / NativeAOT `0xC0000409` exit crashes.
3. **Renderer & Idle Memory Trimming**:
   - Default to `UseSoftwareRenderer()` unless `--gpu` is specified.
   - Call `AppController.TrimIdleMemory()` when hiding the main bubble or closing secondary windows.
4. **Multi-Monitor Correctness**:
   - Capture all displays via `EnumDisplayMonitors` (parallel `BitBlt` + SIMD alpha fill).
   - Clamp floating windows to the **chosen monitor's `WorkingArea`**, supporting mixed DPI and negative X/Y secondary monitor coordinates. Never assume `Primary`.
5. **Secrets & Offline Policy**:
   - Store API keys via `SettingsStore` / `Platform.SecureStorage` using staged credential ID rotation; never write plaintext keys to `settings.json` or log them.
   - All outbound HTTP clients **must** pass through `NetworkGate` so `OfflineOnly` blocks 100% of network traffic immediately.

---

## 6. UI & UX Design Style

- **Visual Language**: Calm, compact, Sotto-inspired Shadcn UI (`Neutral` base + `Blue` accent + `Md` radius) with automatic Windows light/dark theme sync.
- **Minimal Copy**: Avoid verbose multi-line helper descriptions under every toggle row (keep engine lists and toolbars scannable and uncluttered).
- **Clear Active States**: Toggled icon buttons (Pin, History, Show Original, Text Panel) must show an unambiguous active highlight (`ButtonVariant.Default` + `bg-primary text-primary-foreground`).
- **Keyboard Ergonomics**: Never hijack `Ctrl+C` when the user has an active text selection or focus inside `input`/`textarea` (see `ImageOverlayView.awaui`).

---

## 7. Build, Test & Release Gates

This workspace runs on Windows PowerShell 5.1 (use `;` and `$LASTEXITCODE`, not `&&`).

### Local Run (Debug)
```powershell
dotnet run --project SottoAwA.csproj
```

### Framework-Dependent Release
```powershell
dotnet publish SottoAwA.csproj -c Release -r win-x64 --self-contained false -o publish/win-x64-fdd
```

### NativeAOT Single-File Release (Primary Verification Gate)
```powershell
Get-Process SottoAwA -ErrorAction SilentlyContinue | Stop-Process -Force
dotnet publish SottoAwA.csproj -c Release -r win-x64 -p:NativeAot=true -o publish/win-x64-aot
```

### Required Checklist Before Completing Changes
- [ ] `dotnet publish -p:NativeAot=true` succeeds with **0 warnings and 0 errors**.
- [ ] Binary size (`publish/win-x64-aot/SottoAwA.exe`) stays lean with no unintended bloat.
- [ ] Launch `publish/win-x64-aot/SottoAwA.exe --minimized`, verify idle private RAM (`~30 MB`), stop cleanly, and confirm **0 crash events** in Windows Application Event Log.
- [ ] If UI `.awaui` files changed, verify layout visually (headless snapshot or live run) for clipping, alignment, and light/dark contrast.
- [ ] Never commit `bin/`, `obj/`, `publish/`, or local user secrets/model caches.
- [ ] Releases are published automatically by `.github/workflows/release.yml` when pushing a `v*` tag; keep `README.md`, `README_EN.md`, and release notes in sync when shipping features.
