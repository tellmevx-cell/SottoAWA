<h1 align="center">SottoAwA</h1>

<p align="center">
  <strong>An ultra-lightweight native desktop translator built with AwAUI & .NET NativeAOT</strong>
</p>

<p align="center">
  <a href="README.md">简体中文</a> · <strong>English</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Framework-AwAUI%200.3-2F7FE8" alt="AwAUI">
  <img src="https://img.shields.io/badge/.NET-11%20NativeAOT-512BD4" alt=".NET NativeAOT">
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D6" alt="Windows">
  <img src="https://img.shields.io/badge/Single%20EXE-17.9%20MiB-success" alt="Binary Size">
  <img src="https://img.shields.io/badge/Memory-~30%20MB-brightgreen" alt="Memory">
  <img src="https://img.shields.io/badge/License-MIT-lightgrey" alt="License">
</p>

<p align="center">
  Multi-Engine Comparison · In-Place Screenshot Overlay · Pure-C# SIMD PP-OCRv6 Local OCR · Multi-Monitor Snipping · 17.9 MiB NativeAOT
</p>

---

## Using 0.9.0

- The action menu offers multi-engine translation, identifier naming, commit subjects, comment translation, error analysis, technical explanations, polishing, summaries and custom prompts. AI actions use the enabled OpenAI-compatible service. Use `{target}` for the target language in a custom prompt.
- Extract text runs locally. Saving Offline mode blocks every HTTP request, including local Ollama, downloads and update checks. Installed OCR models, Windows OCR and exact local matches remain available.
- Fixed region runs local OCR on changed frames and translates changed text when engines are enabled. Hide the window or press Stop to end capture. Batch images supports local extraction and translation, per-file errors and TXT export, including partial results after stopping.
- Enter one glossary pair per line, for example `[zh-HANS] workspace = 工作区`. The optional prefix defaults to the configured target language. Save up to 500 translations explicitly. History holds 50 entries and the in-memory cache holds up to 128 results.
- Keys use system credential storage or last only for the current session when storage is unavailable. Updates and diagnostics includes local OCR timing and manual update checks. Startup checks default to off. Installation requires confirmation and verifies the published SHA-256 checksum before restarting.

## Screenshots from earlier versions

### 1. Translation Bubble (Multi-Engine Comparison · Dictionary IPA · Developer Naming Chips)

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/bubble-light.png" alt="Light mode multi-engine bubble" width="100%" />
      <br /><sub>Light Mode · Side-by-side multi-engine cards & active Pin highlight</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/bubble-dark-dict.png" alt="Dark mode dictionary and naming chips" width="100%" />
      <br /><sub>Dark Mode · Dictionary phonetics, examples & developer naming chips</sub>
    </td>
  </tr>
</table>

### 2. In-Place Screenshot Translation (Side-by-Side Compare & Selectable OCR Source Text)

<p align="center">
  <img src="docs/images/screenshot-overlay.png" alt="In-place screenshot translation overlay" width="100%" />
</p>

### 3. Two-Column Settings (Engines · High-Accuracy OCR · Custom Hotkeys · Auto-Start)

<table>
  <tr>
    <td align="center" width="33%">
      <img src="docs/images/settings-engines.png" alt="Translation engines settings" width="100%" />
      <br /><sub>Clean translation provider toggles</sub>
    </td>
    <td align="center" width="33%">
      <img src="docs/images/settings-ocr.png" alt="PP-OCRv6 High-Accuracy Local OCR Settings" width="100%" />
      <br /><sub>PP-OCRv6 Local OCR & Vision LLM OCR</sub>
    </td>
    <td align="center" width="33%">
      <img src="docs/images/settings-hotkeys.png" alt="Custom hotkey recorder" width="100%" />
      <br /><sub>Global hotkey recorder & conflict status</sub>
    </td>
  </tr>
</table>

---

## Key Features

### 1. Ultra-Lightweight Native Performance (NativeAOT Ready)
- **Pure C# Native UI**: Powered by [AwAUI](https://awaui.com/) (Shadcn + Tailwind v4 + Lucide) with **zero WebView / Electron overhead**. All `.awaui` templates and JSON DTOs are compile-time source-generated for 100% reflection-free NativeAOT.
- **Single-File 17.9 MiB Binary**: Publishes as a single self-contained `SottoAwA.exe` (~17.9 MiB, including the pure-C# SIMD PP-OCRv6 inference engine) with zero runtime prerequisites.
- **Tiny Memory Footprint**: Uses a crisp low-memory software renderer by default (pass `--gpu` for GPU rendering), cold-starts in **~240 ms**, uses **~30 MB private RAM**, and proactively trims memory (`UIHost.TrimMemory(true)`) when hidden to the system tray.
- **Three-Tier High-Accuracy OCR (Zero Idle RAM Overhead)**:
  - **Local PP-OCRv6 SIMD (Recommended)**: Powered by [Sdcb.SimdPaddleOCR](https://github.com/sdcb/SimdPaddleOCR) (pure C# AVX2/AVX-512, zero native DLLs). Runs inside a **same-EXE short-lived binary pipe worker (`--ocr-worker`)** with **speculative drag-time pre-warming** — zero PNG/Base64 overhead. The worker exits after 30 seconds of inactivity. Download `Small (25 MB)`, `Tiny (5.5 MB)` or `Cascade (Tiny+Small)` on demand.
  - **Enhanced Offline Windows OCR (Zero-Download Fallback)**: Pure-C# ClearType-free grayscale, parallel fixed-point 2.5× upscaling, 24px adaptive padding, and automatic English dual-pass routing.
  - **Online Vision LLM OCR**: Works with any OpenAI-compatible Vision endpoint (one-click presets for Zhipu `GLM-4V-Flash`, SiliconFlow `Qwen2.5-VL`, OpenAI `GPT-4o-mini`, or local Ollama) with automatic local OCR fallback.

### 2. In-Place Screenshot Overlay Translation
- **Seamless Multi-Monitor Support**: Captures all displays simultaneously via pure Win32 GDI `EnumDisplayMonitors` + `BitBlt` (handles mixed DPI and negative secondary monitor coordinates). Trigger from Monitor A, move freely to Monitor B, snip immediately, and view the floating result right on Monitor B.
- **Color-Sampled In-Place Overlay**: Samples a 2px outer ring around each OCR text block for background color and ensures WCAG AA foreground contrast directly over the captured image.
- **Flexible Reading & Copy Modes**:
  - **Side-by-Side Compare Toggle**: Switch effortlessly between in-place overlay and split Original / Translated panes.
  - **Selectable OCR Source Text**: Drag-select or double-click text directly on the original screenshot, or open the bottom dual-pane **Source / Translation** text drawer for free selection and one-click copy.
  - **Quick Actions**: Copy translated image (`Ctrl+C`), save as PNG (`Ctrl+S`), or send OCR text straight to the main bubble for multi-engine comparison.

### 3. Keyless Built-In Engines + Custom OpenAI-Compatible LLMs
- **Microsoft Translate (Edge Keyless)**: Fast authorization-free Edge batch endpoint with native 1-to-1 JSON array alignment for screenshot OCR regions.
- **Youdao Translate & Dictionary (Keyless)**: Instant UK/US IPA phonetics, definitions, and bilingual examples for English word lookups plus sentence translation.
- **Google Translate (Keyless)**: Chrome extension batch endpoint with automatic fallback to classic `gtx`.
- **Bilibili IndexTranslate (Keyless)**: Open translation LLM with real-time SSE streaming.
- **OpenAI-Compatible API**: Configure custom Base URL, model, and API key (stored in Windows Credential Manager; works with OpenAI, DeepSeek, SiliconFlow, or local Ollama) with **Translate / Polish / Summarize** modes.

### 4. Thoughtful Desktop Craftsmanship
- **Developer Naming Converter**: Automatically offers `camelCase`, `PascalCase`, `snake_case`, `CONSTANT_CASE`, and `kebab-case` one-click copy chips for concise English translations.
- **Customizable Global Hotkeys**: Interactive key-combination recorder in Settings with conflict detection, clear, and reset-to-defaults.
- **Selection Translation**: Guarded `Ctrl+C` selection capture with automatic clipboard text backup & restore.
- **Silent Login Auto-Start & System Tray**: One-click `HKCU` auto-start without UAC prompts (boots quietly into the tray via `--minimized`), plus clear visual highlight when the bubble is pinned on top.

---

## Default Shortcuts (Customizable in Settings)

| Action | Default Hotkey | Description |
| :--- | :--- | :--- |
| Translation Bubble | `Ctrl + Alt + A` | Toggle main window (`Enter` to translate, `Shift + Enter` newline, `Esc` hide) |
| Screenshot Translate | `Ctrl + Alt + S` | Freeze all monitors and drag-select region (Right-click or `Esc` to cancel) |
| Selection Translate | `Ctrl + Alt + D` | Capture selected text from the active app and translate |

---

## Build & Publish

### Prerequisites
- [.NET 11 SDK](https://dotnet.microsoft.com/) (Windows 10 / 11 x64)
- For **NativeAOT** single-file builds: Visual Studio C++ Build Tools (`Microsoft.VisualStudio.Component.VC.Tools.x86.x64` + Windows 11 SDK)

### Run Locally
```powershell
dotnet run --project SottoAwA.csproj

# Optional flags:
# --gpu        Use GPU renderer (default is low-memory software renderer)
# --minimized  Start silently minimized to system tray
```

### Publish Framework-Dependent (~9.5 MB)
```powershell
dotnet publish SottoAwA.csproj -c Release -r win-x64 --self-contained false -o publish/win-x64-fdd
```

### Publish NativeAOT Single-File (~17.9 MiB, Zero Runtime Dependencies)
```powershell
dotnet publish SottoAwA.csproj -c Release -r win-x64 -p:NativeAot=true -o publish/win-x64-aot
```

---

## Acknowledgments

- [AwAUI](https://awaui.com/) — Modern pure-C# cross-platform UI engine with NativeAOT-ready `.awaui` compilation and Shadcn components.
- [Sotto](https://github.com/doyuli/sotto) — Inspiration for the calm visual language, multi-engine bubble comparison, and in-place screenshot overlay workflow.

## License

Licensed under the [MIT License](LICENSE).
