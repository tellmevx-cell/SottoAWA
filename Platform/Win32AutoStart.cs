using System;
using System.Runtime.InteropServices;

namespace SottoAwA.Platform;

/// <summary>
/// Zero-dependency, NativeAOT-safe Windows per-user auto-start manager
/// using HKCU\Software\Microsoft\Windows\CurrentVersion\Run (no UAC/admin required).
/// </summary>
public static partial class Win32AutoStart
{
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "SottoAwA";
    private static readonly nint HKEY_CURRENT_USER = unchecked((nint)0x80000001);
    private const uint KEY_READ = 0x20019;
    private const uint KEY_SET_VALUE = 0x0002;
    private const uint REG_SZ = 1;
    private const uint RRF_RT_REG_SZ = 0x00000002;

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyEx(nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);

    [LibraryImport("advapi32.dll", EntryPoint = "RegCloseKey")]
    private static partial int RegCloseKey(nint hKey);

    [LibraryImport("advapi32.dll", EntryPoint = "RegSetValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int RegSetValueEx(nint hKey, string lpValueName, uint reserved, uint dwType, char* lpData, uint cbData);

    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteValueW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteValue(nint hKey, string lpValueName);

    [LibraryImport("advapi32.dll", EntryPoint = "RegGetValueW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegGetValue(nint hKey, string lpSubKey, string lpValue, uint dwFlags, out uint pdwType, nint pvData, ref uint pcbData);

    public static bool IsEnabled()
    {
        try
        {
            uint size = 0;
            int status = RegGetValue(HKEY_CURRENT_USER, RunSubKey, ValueName, RRF_RT_REG_SZ, out _, 0, ref size);
            return status == 0 && size > 2;
        }
        catch
        {
            return false;
        }
    }

    public static unsafe bool SetEnabled(bool enable)
    {
        try
        {
            if (RegOpenKeyEx(HKEY_CURRENT_USER, RunSubKey, 0, KEY_SET_VALUE | KEY_READ, out nint hKey) != 0)
                return false;

            try
            {
                if (!enable)
                {
                    int del = RegDeleteValue(hKey, ValueName);
                    return del == 0 || del == 2; // ERROR_FILE_NOT_FOUND is already disabled
                }

                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                    return false;

                // Launch quietly into system tray on Windows login
                string cmd = $"\"{exePath}\" --minimized";
                fixed (char* ptr = cmd)
                {
                    uint byteCount = (uint)((cmd.Length + 1) * sizeof(char));
                    return RegSetValueEx(hKey, ValueName, 0, REG_SZ, ptr, byteCount) == 0;
                }
            }
            finally
            {
                RegCloseKey(hKey);
            }
        }
        catch
        {
            return false;
        }
    }
}
