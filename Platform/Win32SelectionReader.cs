using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;

namespace SottoAwA.Platform;

/// <summary>
/// Captures currently selected text from the foreground window via guarded Ctrl+C
/// (backs up and restores previous clipboard text) with zero third-party dependencies.
/// </summary>
public static partial class Win32SelectionReader
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_ALT = 0x12;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_C = 0x43;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public nint dwExtraInfo;
    }

    [LibraryImport("user32.dll")]
    private static partial uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();

    public static async Task<string?> CaptureSelectionAsync(Clipboard clipboard)
    {
        string? backup = null;
        try { backup = await clipboard.GetTextAsync(); } catch { }

        uint seqBefore = GetClipboardSequenceNumber();
        SendGuardedCopy();

        // Poll clipboard sequence up to 240ms
        bool changed = false;
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(20);
            if (GetClipboardSequenceNumber() != seqBefore)
            {
                changed = true;
                break;
            }
        }

        string? selected = null;
        if (changed)
        {
            uint copiedSequence = GetClipboardSequenceNumber();
            try { selected = await clipboard.GetTextAsync(); } catch { }
            if (GetClipboardSequenceNumber() != copiedSequence) return null;
            // Restore original clipboard text best-effort
            if (backup is not null && backup != selected)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(80);
                    if (GetClipboardSequenceNumber() != copiedSequence) return;
                    try { await clipboard.SetTextAsync(backup); } catch { }
                });
            }
        }
        return string.IsNullOrWhiteSpace(selected) ? null : selected.Trim();
    }

    private static void SendGuardedCopy()
    {
        // Release Alt/Shift in case user triggered via Ctrl+Alt+D
        var inputs = new INPUT[]
        {
            KeyEvent(VK_ALT, KEYEVENTF_KEYUP),
            KeyEvent(VK_SHIFT, KEYEVENTF_KEYUP),
            KeyEvent(VK_CONTROL, 0),
            KeyEvent(VK_C, 0),
            KeyEvent(VK_C, KEYEVENTF_KEYUP),
            KeyEvent(VK_CONTROL, KEYEVENTF_KEYUP),
        };
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static INPUT KeyEvent(ushort vk, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT { wVk = vk, dwFlags = flags },
        },
    };
}

/// <summary>
/// Generates a clean 32x32 BGRA8888 Sotto-inspired blue speech-bubble icon in memory
/// for both the window titlebar and system tray (zero embedded PNG asset bloat).
/// </summary>
public static class AppIconFactory
{
    public static Bitmap CreateTrayIcon(int size = 32)
    {
        var bmp = new Bitmap(new PixelSize(size, size), PixelFormat.Bgra8888);
        float cx = size * 0.5f;
        float cy = size * 0.46f;
        float rx = size * 0.43f;
        float ry = size * 0.37f;

        // Sotto signature blue #2F7FE8 -> BGRA (232, 127, 47)
        for (int y = 0; y < size; y++)
        {
            var row = bmp.GetRow(y);
            for (int x = 0; x < size; x++)
            {
                float nx = (x + 0.5f - cx) / rx;
                float ny = (y + 0.5f - cy) / ry;
                float d = nx * nx + ny * ny;

                // Bubble tail at bottom-left
                bool inTail = x >= size * 0.16f && x <= size * 0.38f &&
                              y >= size * 0.72f && y <= size * 0.93f &&
                              (x - size * 0.16f) + (y - size * 0.72f) * 0.9f <= size * 0.24f;

                if (d <= 1.0f || inTail)
                {
                    // Soft anti-alias on bubble edge
                    byte alpha = 255;
                    if (!inTail && d > 0.86f)
                        alpha = (byte)Math.Clamp((1.0f - d) / 0.14f * 255f, 0, 255);

                    // Draw clean white "S" glyph inside bubble
                    float ux = (x + 0.5f) / size;
                    float uy = (y + 0.5f) / size;
                    bool isS = IsLetterS(ux, uy);

                    int idx = x * 4;
                    if (isS && alpha > 180)
                    {
                        row[idx] = 255;     // B
                        row[idx + 1] = 250; // G
                        row[idx + 2] = 247; // R
                        row[idx + 3] = 255; // A
                    }
                    else
                    {
                        // Premultiplied BGRA
                        float a = alpha / 255f;
                        row[idx] = (byte)(232 * a);     // B
                        row[idx + 1] = (byte)(127 * a); // G
                        row[idx + 2] = (byte)(47 * a);  // R
                        row[idx + 3] = alpha;           // A
                    }
                }
            }
        }
        bmp.Invalidate();
        return bmp;
    }

    private static bool IsLetterS(float x, float y)
    {
        // Stylized compact 'S' centered around (0.50, 0.46)
        if (x < 0.33f || x > 0.67f || y < 0.26f || y > 0.66f) return false;
        // Top bar
        if (y is >= 0.26f and <= 0.34f && x is >= 0.38f and <= 0.64f) return true;
        // Upper-left vertical
        if (x is >= 0.36f and <= 0.45f && y is >= 0.29f and <= 0.46f) return true;
        // Middle bar
        if (y is >= 0.42f and <= 0.50f && x is >= 0.38f and <= 0.62f) return true;
        // Lower-right vertical
        if (x is >= 0.55f and <= 0.64f && y is >= 0.46f and <= 0.63f) return true;
        // Bottom bar
        if (y is >= 0.58f and <= 0.66f && x is >= 0.36f and <= 0.62f) return true;
        return false;
    }
}

/// <summary>
/// Zero-dependency NativeAOT-safe reader for Windows AppsUseLightTheme preference.
/// </summary>
public static partial class Win32ThemeHelper
{
    private static readonly nint HKEY_CURRENT_USER = unchecked((nint)0x80000001);
    private const uint RRF_RT_REG_DWORD = 0x00000010;

    [LibraryImport("advapi32.dll", EntryPoint = "RegGetValueW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegGetValue(
        nint hkey,
        string lpSubKey,
        string lpValue,
        uint dwFlags,
        out uint pdwType,
        out uint pvData,
        ref uint pcbData);

    public static bool IsSystemDarkMode()
    {
        try
        {
            uint size = 4;
            int status = RegGetValue(
                HKEY_CURRENT_USER,
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme",
                RRF_RT_REG_DWORD,
                out _,
                out uint value,
                ref size);
            return status == 0 && value == 0;
        }
        catch
        {
            return false;
        }
    }
}
