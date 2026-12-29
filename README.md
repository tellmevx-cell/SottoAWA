<h1 align="center">SottoAwA</h1>

<p align="center">
  <strong>基于 AwAUI 与 .NET NativeAOT 打造的超轻量原生桌面翻译助手</strong>
</p>

<p align="center">
  <strong>简体中文</strong> · <a href="README_EN.md">English</a>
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
  多引擎同屏对比 · 网易有道风格截图原地译图 · 纯 C# SIMD PP-OCRv6 高精度离线识图 · 多屏无缝框选 · 17.9 MiB 单文件 NativeAOT
</p>

---

## 0.9.0 使用指南

- 主面板左上角切换操作。除多引擎翻译外，代码命名、提交说明、注释翻译、报错分析、技术文档解释、润色、总结和自定义指令都使用已启用的 OpenAI 兼容服务。提示词中的 `{target}` 会替换为目标语言。
- 「提取文字」只在本机识别。需要完全离线时，打开「隐私与数据 → 禁止联网」并保存。这会暂停所有 HTTP 请求，包括本机 Ollama、模型下载和版本检查。离线时可用已安装的 OCR 模型、系统 OCR 和本地精确匹配。
- 「固定区域」只在画面改变后重新识别，文字变化时才提交翻译。隐藏面板或点击停止即可结束。「批量图片」可选择本地提取或翻译，按图片保留失败信息，完成或停止后可导出 TXT。
- 在「术语与记忆」逐行填写 `[zh-HANS] workspace = 工作区`。省略前缀时使用默认目标语言。点击结果下的「记住译文」可保存最多 500 条本地记忆。最近 50 条历史和最多 128 条会话缓存可以单独清空。
- 密钥保存在系统凭据中。系统凭据不可用时，新密钥仅在本次运行有效。「更新与诊断」支持本地 OCR 测速和手动检查更新。启动检查默认关闭，确认安装后校验官方 SHA-256 清单并重启。

## 界面预览（早期版本）

### 1. 翻译主气泡（多引擎对比 · 词典音标 · 开发者命名一键复制）

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/bubble-light.png" alt="浅色模式多引擎对比" width="100%" />
      <br /><sub>浅色模式 · 多引擎同屏对比 & 置顶高亮</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/bubble-dark-dict.png" alt="深色模式词典与命名转换" width="100%" />
      <br /><sub>深色模式 · 英文词典音标例句 & 变量命名芯片</sub>
    </td>
  </tr>
</table>

### 2. 截图原地覆盖翻译（支持左右对照 & 原文自由拖选复制）

<p align="center">
  <img src="docs/images/screenshot-overlay.png" alt="截图原地覆盖翻译与左右对照" width="100%" />
</p>

### 3. 双栏设置面板（翻译引擎 · 高精度 OCR · 自定义全局快捷键 & 开机自启）

<table>
  <tr>
    <td align="center" width="33%">
      <img src="docs/images/settings-engines.png" alt="翻译引擎开关" width="100%" />
      <br /><sub>简洁翻译引擎管理</sub>
    </td>
    <td align="center" width="33%">
      <img src="docs/images/settings-ocr.png" alt="PP-OCRv6 高精度离线 OCR 设置" width="100%" />
      <br /><sub>PP-OCRv6 离线高精度 & 视觉大模型 OCR</sub>
    </td>
    <td align="center" width="33%">
      <img src="docs/images/settings-hotkeys.png" alt="自定义全局快捷键" width="100%" />
      <br /><sub>全局快捷键录制与冲突状态检测</sub>
    </td>
  </tr>
</table>

---

## 核心特性

### 1. 极致轻量与原生性能（NativeAOT 优化）
- **纯 C# 原生渲染**：基于 [AwAUI](https://awaui.com/)（Shadcn + Tailwind v4 + Lucide），**零 WebView / Electron 捆绑**，`.awaui` 模板与 JSON 序列化全部在编译期通过 Roslyn 源码生成，实现零反射 NativeAOT。
- **单文件极小体积**：NativeAOT 发布后仅 **1 个独立 `SottoAwA.exe`（约 17.9 MiB，内置纯 C# SIMD PP-OCRv6 推理引擎）**，免安装 .NET 运行时，拷贝即用。
- **超低内存占用**：默认启用低内存软件渲染器（支持 `--gpu` 切换 GPU 渲染），冷启动约 **240 ms**，私有内存仅 **~30 MB**；隐藏至系统托盘时自动触发 `UIHost.TrimMemory(true)` 主动回收闲置内存。
- **三档高精度 OCR（零残留架构）**：
  - **PaddleOCR 本地高精度（PP-OCRv6，推荐）**：基于 [Sdcb.SimdPaddleOCR](https://github.com/sdcb/SimdPaddleOCR) 纯 C# AVX2/AVX-512 推理引擎，采用**同 EXE 短命二进制子进程（`--ocr-worker`）+ 拖框期隐形预热**，零 PNG/Base64 编解码，空闲 30 秒后子进程退出。支持按需下载 `Small (25 MB)` / `Tiny (5.5 MB)` / `双模型级联`。
  - **Windows 本地增强（免下载开箱兜底）**：内置纯 C# 去 ClearType 彩边灰度化、并行定点 2.5× 放大、24px 边缘留白与英文自动双语路由。
  - **在线视觉大模型 OCR**：支持任意 OpenAI 兼容视觉接口（内置智谱 `GLM-4V-Flash`、硅基流动 `Qwen2.5-VL`、OpenAI `GPT-4o-mini` 预设及本地 Ollama），输出归一化坐标框并支持失败自动回退本地 OCR。

### 2. 网易有道风格 · 截图原地覆盖翻译
- **原生多屏同步冻结**：使用纯 Win32 GDI `EnumDisplayMonitors` + `BitBlt` 一次捕获全部显示器（支持多屏、负坐标副屏与混合 DPI）；主窗在 A 屏触发，鼠标移到 B 屏即可直接框选，结果窗就地弹出在目标屏幕。
- **智能色彩采样覆盖**：采样每段文字外圈 2px 主导背景色及 WCAG AA 高对比度前景色，在截图上方直接叠加清晰原生译文块。
- **多种阅读与复制方式**：
  - **左右对照开关**：一键切换「原地覆盖译图」与「左原图 / 右译图」对照；
  - **原文自由选中复制**：原图上支持直接拖选或双击复制单句原文；点击工具栏「原文」可展开底部双栏只读文本框，自由拖选任意单词或一键复制全文；
  - **一键导出**：支持复制译图（`Ctrl+C`）、保存 PNG（`Ctrl+S`）、一键送入主气泡多引擎对比。

### 3. 免密钥多引擎对比 + 自定义大模型
- **微软翻译（Edge 免密钥）**：采用 Edge 免授权直连批量接口，国内直连速度快，截图翻译原生支持 JSON 数组批量一一对齐、零串行错位。
- **有道翻译与词典（免密钥）**：单英文词自动呈现英/美音标、词性释义与双语例句，句子自动走加密会话翻译。
- **Google 翻译（免密钥）**：集成 Chrome 扩展批量接口与 `gtx` 双通道自动回退。
- **Bilibili IndexTranslate（免密钥）**：开源翻译大模型，支持实时 SSE 流式输出。
- **OpenAI 兼容接口**：可自定义 Base URL、模型名与 API Key（密钥托管至 Windows 凭据管理器，支持 OpenAI / DeepSeek / SiliconFlow / 本地 Ollama），支持 **翻译 / 润色 / 总结** 三种模式。

### 4. 为效率打磨的桌面细节
- **开发者命名转换**：英文短语译文自动生成 `camelCase`、`PascalCase`、`snake_case`、`CONSTANT_CASE`、`kebab-case` 一键复制芯片。
- **自定义全局快捷键**：在「设置 → 全局快捷键」中支持直接按键录制、清除、恢复默认，并实时显示生效/冲突状态。
- **划词翻译**：带剪贴板文本备份与恢复保护的快捷取词。
- **开机静默自启 & 托盘常驻**：设置页一键开关 `HKCU` 开机自启（无需管理员权限，自动以 `--minimized` 静默驻留托盘）；主窗置顶按钮提供醒目高亮状态反馈。

---

## 默认快捷键（可在设置中自定义）

| 功能 | 默认快捷键 | 说明 |
| :--- | :--- | :--- |
| 翻译主气泡 | `Ctrl + Alt + A` | 呼出 / 隐藏主窗口，`Enter` 翻译、`Shift + Enter` 换行、`Esc` 隐藏 |
| 截图翻译 | `Ctrl + Alt + S` | 全屏冻结框选（支持跨多屏），右键或 `Esc` 取消 |
| 划词翻译 | `Ctrl + Alt + D` | 读取当前选中文本并弹出翻译结果 |

---

## 快速构建与运行

### 环境要求
- [.NET 11 SDK](https://dotnet.microsoft.com/)（Windows 10 / 11 x64）
- 如需编译 **NativeAOT 单文件**：安装 Visual Studio C++ 生成工具（`Microsoft.VisualStudio.Component.VC.Tools.x86.x64` + Windows 11 SDK）

### 开发运行
```powershell
dotnet run --project SottoAwA.csproj

# 可选参数：
# --gpu        启用 GPU 渲染器（默认使用低内存软件渲染器）
# --minimized  启动后静默最小化到系统托盘
```

### 发布精简版（需本机 .NET 运行时，约 9.5 MB）
```powershell
dotnet publish SottoAwA.csproj -c Release -r win-x64 --self-contained false -o publish/win-x64-fdd
```

### 发布 NativeAOT 单文件原生可执行程序（零依赖，约 17.9 MiB）
```powershell
dotnet publish SottoAwA.csproj -c Release -r win-x64 -p:NativeAot=true -o publish/win-x64-aot
```

---

## 项目结构

```text
SottoAwA/
├── Program.cs                        # 应用入口、渲染器选择、--minimized 静默启动
├── Core/
│   ├── Models.cs                     # 数据模型与源生成 JSON 上下文 (AppJsonContext)
│   ├── AppController.cs              # 多窗口、热键、托盘、翻译编排与内存回收中枢
│   ├── HotKeyParser.cs               # 零反射全局快捷键解析与格式化
│   ├── LangDetector.cs               # 轻量语种检测 & 开发者命名转换
│   └── SettingsStore.cs              # 本地配置、最近 50 条历史与系统密钥托管
├── Platform/
│   ├── Win32ScreenCapture.cs         # 纯 Win32 GDI 并行多屏截屏 + SIMD Alpha 填充直出 Bitmap
│   ├── PaddleOcrEngine.cs            # 同 EXE 短命二进制子进程宿主（拖框预热 + 空闲 30 秒后退出）
│   ├── PaddleOcrWorker.cs            # 纯 C# AVX2/AVX-512 PP-OCRv6（Small/Tiny/级联）推理子进程
│   ├── PaddleOcrModelManager.cs      # NativeAOT 安全按需下载与 PE 资源解压管理器
│   ├── WindowsOcrEngine.cs           # 按需唤醒 & 并行预处理的 Windows.Media.Ocr 兜底引擎
│   ├── Win32SelectionReader.cs       # 剪贴板保护划词取词、系统主题检测与托盘图标生成
│   └── Win32AutoStart.cs             # 免管理员权限 HKCU 开机自启管理
├── Services/
│   ├── MicrosoftEdgeProvider.cs      # 微软 Edge 免密钥批量翻译
│   ├── YoudaoWebProvider.cs          # 有道免密钥翻译与英文词典查询
│   ├── GoogleTranslateProvider.cs    # Google 批量 + gtx 双通道翻译
│   ├── OpenAiProviders.cs            # Bilibili IndexTranslate & OpenAI 兼容 SSE 流式翻译
│   ├── ImageTranslateEngine.cs       # OCR 区域合并、色彩采样与批量译图编排
│   ├── VisionOcrService.cs           # OpenAI 兼容视觉大模型高精度 OCR 与坐标框解析
│   └── TranslationOrchestrator.cs    # 多引擎并发调度
└── UI/
    ├── TranslationBubble.awaui       # 主翻译气泡与历史抽屉
    ├── SnipOverlayView.awaui         # 120fps 零重建全屏截图框选遮罩
    ├── ImageOverlayView.awaui        # 有道风格原地覆盖译图、左右对照与原文选中抽屉
    ├── SettingsView.awaui            # 双栏设置页与快捷键录制器
    └── BrandIcons.cs                 # 内置静态 SVG 图标缓存
```

---

## 致谢

- [AwAUI](https://awaui.com/)：提供了现代、高性能、原生支持 NativeAOT 的纯 C# UI 引擎与 Shadcn 组件生态。
- [Sotto](https://github.com/doyuli/sotto)：本项目的视觉设计语言、多引擎对比交互与截图原地译图思路深受 Sotto 启发。

## 开源许可

本项目采用 [MIT](LICENSE) 开源协议。
