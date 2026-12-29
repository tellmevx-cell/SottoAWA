using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using SottoAwA.Core;
using PixelRect = SottoAwA.Core.PixelRect;

namespace SottoAwA.Platform;

public sealed class CapturedMonitor : IDisposable
{
    public string DeviceName { get; }
    public Bitmap Bitmap { get; }
    public PixelRect PhysicalBounds { get; }
    public Rect WindowBounds { get; }
    public Rect WorkingArea { get; }
    public double DpiScale { get; }
    public bool ContainsCursor { get; }

    public CapturedMonitor(
        string deviceName,
        Bitmap bitmap,
        PixelRect physicalBounds,
        Rect windowBounds,
        Rect workingArea,
        double dpiScale,
        bool containsCursor)
    {
        DeviceName = deviceName;
        Bitmap = bitmap;
        PhysicalBounds = physicalBounds;
        WindowBounds = windowBounds;
        WorkingArea = workingArea;
        DpiScale = dpiScale > 0 ? dpiScale : 1.0;
        ContainsCursor = containsCursor;
    }

    public Bitmap Crop(PixelRect localPhysicalRect)
    {
        int x = Math.Clamp(localPhysicalRect.X, 0, Math.Max(0, Bitmap.Width - 1));
        int y = Math.Clamp(localPhysicalRect.Y, 0, Math.Max(0, Bitmap.Height - 1));
        int w = Math.Clamp(localPhysicalRect.Width, 1, Bitmap.Width - x);
        int h = Math.Clamp(localPhysicalRect.Height, 1, Bitmap.Height - y);

        var cropped = new Bitmap(new PixelSize(w, h), PixelFormat.Bgra8888);
        int byteWidth = w * 4;
        int xOffset = x * 4;
        for (int row = 0; row < h; row++)
        {
            var srcRow = Bitmap.GetRow(y + row).Slice(xOffset, byteWidth);
            var dstRow = cropped.GetRow(row);
            srcRow.CopyTo(dstRow);
        }
        cropped.Invalidate();
        return cropped;
    }

    public void Dispose() => Bitmap.Dispose();
}

/// <summary>
/// Pure Win32 GDI multi-monitor screen capture producing AwAUI.Graphics.Bitmap (BGRA8888) directly
/// with zero third-party imaging dependencies and full NativeAOT compatibility.
/// </summary>
public static partial class Win32ScreenCapture
{
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const int CCHDEVICENAME = 32;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        public fixed ushort szDevice[CCHDEVICENAME];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    private sealed record DisplayDesc(string DeviceName, PixelRect PhysBounds, PixelRect PhysWork, double DpiScale, bool ContainsCursor);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT lpPoint);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(POINT pt, uint dwFlags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetMonitorInfoEx(nint hMonitor, MONITORINFOEXW* lpmi);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumDisplayMonitors(
        nint hdc,
        nint lprcClip,
        delegate* unmanaged[Stdcall]<nint, nint, RECT*, nint, int> lpfnEnum,
        nint dwData);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint hWnd, nint hDC);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint hdc, ref BITMAPINFOHEADER pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint hdc, nint h);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint ho);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BitBlt(nint hdcDest, int xDest, int yDest, int width, int height, nint hdcSrc, int xSrc, int ySrc, uint rop);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GdiFlush();

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmFlush();

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static unsafe int EnumMonitorCallback(nint hMonitor, nint hdcMonitor, RECT* lprcMonitor, nint dwData)
    {
        var handle = GCHandle.FromIntPtr(dwData);
        if (handle.Target is List<nint> list)
            list.Add(hMonitor);
        return 1;
    }

    public static (int X, int Y) GetCursorPhysicalPosition() =>
        GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);

    public static CapturedMonitor CaptureActiveMonitor()
    {
        var all = CaptureAllMonitors(null);
        if (all.Count == 0)
            throw new InvalidOperationException("无法获取显示器画面");

        CapturedMonitor? chosen = null;
        foreach (var m in all)
        {
            if (m.ContainsCursor) chosen = m;
            else m.Dispose();
        }
        return chosen ?? all[0];
    }

    /// <summary>
    /// Captures all connected displays in one pass so the user can initiate screenshot
    /// translation from Monitor A and freely snip on Monitor B (including mixed-DPI and negative origins).
    /// </summary>
    public static List<CapturedMonitor> CaptureAllMonitors(IReadOnlyList<Screen>? awScreens)
    {
        try { _ = DwmFlush(); } catch { /* ignore */ }

        GetCursorPos(out var cursorPt);
        nint cursorMonitor = MonitorFromPoint(cursorPt, MONITOR_DEFAULTTONEAREST);

        var handles = EnumerateMonitorHandles();
        if (handles.Count == 0 && cursorMonitor != 0)
            handles.Add(cursorMonitor);

        var descs = new List<DisplayDesc>(handles.Count);
        foreach (nint hMon in handles)
        {
            if (TryDescribeMonitor(hMon, hMon == cursorMonitor, out var desc))
                descs.Add(desc);
        }

        if (descs.Count == 0)
            throw new InvalidOperationException("未检测到可用显示器");

        var bitmaps = new Bitmap?[descs.Count];
        try
        {
            if (descs.Count == 1)
            {
                var d = descs[0];
                bitmaps[0] = BitBltRegion(d.PhysBounds.X, d.PhysBounds.Y, d.PhysBounds.Width, d.PhysBounds.Height);
            }
            else
            {
                Parallel.For(0, descs.Count, i =>
                {
                    var d = descs[i];
                    bitmaps[i] = BitBltRegion(d.PhysBounds.X, d.PhysBounds.Y, d.PhysBounds.Width, d.PhysBounds.Height);
                });
            }

            var captured = new List<CapturedMonitor>(descs.Count);
            for (int i = 0; i < descs.Count; i++)
            {
                var d = descs[i];
                var bitmap = bitmaps[i]!;
                bitmaps[i] = null;
                var matchedScreen = MatchAwScreen(awScreens, d);

                Rect winBounds = matchedScreen is not null
                    ? matchedScreen.Bounds
                    : new Rect(
                        (float)(d.PhysBounds.X / d.DpiScale),
                        (float)(d.PhysBounds.Y / d.DpiScale),
                        (float)(d.PhysBounds.Width / d.DpiScale),
                        (float)(d.PhysBounds.Height / d.DpiScale));

                Rect workArea = matchedScreen is not null
                    ? matchedScreen.WorkingArea
                    : new Rect(
                        (float)(d.PhysWork.X / d.DpiScale),
                        (float)(d.PhysWork.Y / d.DpiScale),
                        (float)(d.PhysWork.Width / d.DpiScale),
                        (float)(d.PhysWork.Height / d.DpiScale));

                double effectiveScale = matchedScreen is { Scaling: > 0 } ? matchedScreen.Scaling : d.DpiScale;

                captured.Add(new CapturedMonitor(
                    d.DeviceName,
                    bitmap,
                    d.PhysBounds,
                    winBounds,
                    workArea,
                    effectiveScale,
                    d.ContainsCursor));
            }
            return captured;
        }
        catch
        {
            foreach (var b in bitmaps) b?.Dispose();
            throw;
        }
    }

    private static unsafe List<nint> EnumerateMonitorHandles()
    {
        var list = new List<nint>(4);
        var gc = GCHandle.Alloc(list);
        try
        {
            EnumDisplayMonitors(0, 0, &EnumMonitorCallback, GCHandle.ToIntPtr(gc));
        }
        finally
        {
            gc.Free();
        }
        return list;
    }

    private static unsafe bool TryDescribeMonitor(nint hMonitor, bool containsCursor, out DisplayDesc desc)
    {
        desc = null!;
        MONITORINFOEXW info = default;
        info.cbSize = (uint)sizeof(MONITORINFOEXW);
        if (!GetMonitorInfoEx(hMonitor, &info))
            return false;

        int pw = info.rcMonitor.Right - info.rcMonitor.Left;
        int ph = info.rcMonitor.Bottom - info.rcMonitor.Top;
        if (pw <= 0 || ph <= 0)
            return false;

        double scale = 1.0;
        try
        {
            if (GetDpiForMonitor(hMonitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX >= 96)
                scale = dpiX / 96.0;
        }
        catch
        {
            scale = 1.0;
        }

        string deviceName = new string((char*)info.szDevice).TrimEnd('\0');
        var physBounds = new PixelRect(info.rcMonitor.Left, info.rcMonitor.Top, pw, ph);
        var physWork = new PixelRect(
            info.rcWork.Left,
            info.rcWork.Top,
            Math.Max(1, info.rcWork.Right - info.rcWork.Left),
            Math.Max(1, info.rcWork.Bottom - info.rcWork.Top));

        desc = new DisplayDesc(deviceName, physBounds, physWork, scale, containsCursor);
        return true;
    }

    private static Screen? MatchAwScreen(IReadOnlyList<Screen>? screens, DisplayDesc desc)
    {
        if (screens is null || screens.Count == 0) return null;
        if (!string.IsNullOrEmpty(desc.DeviceName))
        {
            foreach (var s in screens)
            {
                if (string.Equals(s.Name, desc.DeviceName, StringComparison.OrdinalIgnoreCase))
                    return s;
            }
        }
        // Fallback: match closest logical origin
        double expectX = desc.PhysBounds.X / desc.DpiScale;
        double expectY = desc.PhysBounds.Y / desc.DpiScale;
        Screen? best = null;
        double bestDist = double.MaxValue;
        foreach (var s in screens)
        {
            double dx = s.Bounds.X - expectX;
            double dy = s.Bounds.Y - expectY;
            double dist = dx * dx + dy * dy;
            if (dist < bestDist)
            {
                bestDist = dist;
                best = s;
            }
        }
        return best;
    }

    public static Bitmap CaptureRegion(PixelRect region, string device, PixelRect expectedBounds)
    {
        foreach (nint handle in EnumerateMonitorHandles())
        {
            if (TryDescribeMonitor(handle, false, out var monitor) && monitor.DeviceName == device && monitor.PhysBounds == expectedBounds)
                return BitBltRegion(region.X, region.Y, region.Width, region.Height);
        }
        throw new InvalidOperationException("显示器布局已改变，请重新选择区域");
    }

    private static unsafe Bitmap BitBltRegion(int px, int py, int pw, int ph)
    {
        nint screenDc = GetDC(0);
        if (screenDc == 0)
            throw new InvalidOperationException("GetDC(0) 失败");

        nint memDc = 0;
        nint hBmp = 0;
        nint prevObj = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0)
                throw new InvalidOperationException("CreateCompatibleDC 失败");

            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = pw,
                biHeight = -ph, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
            };

            hBmp = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out nint bits, 0, 0);
            if (hBmp == 0 || bits == 0)
                throw new InvalidOperationException("CreateDIBSection 失败");

            prevObj = SelectObject(memDc, hBmp);
            if (prevObj == 0)
                throw new InvalidOperationException("SelectObject 失败");

            if (!BitBlt(memDc, 0, 0, pw, ph, screenDc, px, py, SRCCOPY | CAPTUREBLT))
                throw new InvalidOperationException("BitBlt 截屏失败");

            GdiFlush();

            var bitmap = new Bitmap(new PixelSize(pw, ph), PixelFormat.Bgra8888);
            int rowBytes = pw * 4;
            byte* srcBase = (byte*)bits;

            var alphaMask256 = Vector256.Create(0xFF000000u).AsByte();
            var alphaMask128 = Vector128.Create(0xFF000000u).AsByte();

            for (int y = 0; y < ph; y++)
            {
                byte* srcRow = srcBase + (y * rowBytes);
                var dstRow = bitmap.GetRow(y);
                fixed (byte* dstPtr = dstRow)
                {
                    int i = 0;
                    if (Vector256.IsHardwareAccelerated)
                    {
                        for (; i <= rowBytes - 32; i += 32)
                        {
                            var v = Vector256.Load(srcRow + i);
                            Vector256.BitwiseOr(v, alphaMask256).Store(dstPtr + i);
                        }
                    }
                    if (Vector128.IsHardwareAccelerated)
                    {
                        for (; i <= rowBytes - 16; i += 16)
                        {
                            var v = Vector128.Load(srcRow + i);
                            Vector128.BitwiseOr(v, alphaMask128).Store(dstPtr + i);
                        }
                    }
                    for (; i < rowBytes; i += 4)
                    {
                        dstPtr[i] = srcRow[i];
                        dstPtr[i + 1] = srcRow[i + 1];
                        dstPtr[i + 2] = srcRow[i + 2];
                        dstPtr[i + 3] = 255;
                    }
                }
            }
            bitmap.Invalidate();
            return bitmap;
        }
        finally
        {
            if (prevObj != 0 && memDc != 0) SelectObject(memDc, prevObj);
            if (hBmp != 0) DeleteObject(hBmp);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }
}
