using System.Runtime.InteropServices;

namespace JustAPDFReader;

internal static unsafe partial class NativeWinApi
{
    private const nint HkeyCurrentUser = unchecked((nint)0x80000001);
    private const uint KeyRead = 0x20019;
    private const uint KeyWrite = 0x20006;
    private const uint RegSz = 1;
    private const uint RegDword = 4;

    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingCurrentVersion = 1;
    private const uint PowerThrottlingExecutionSpeed = 0x1;

    private const int ThreadPriorityBelowNormal = -1;
    private const int ThreadPriorityNormal = 0;

    private const uint GmemMoveable = 0x0002;
    private const uint CfUnicodeText = 13;

    private const int DwmwaUseImmersiveDarkMode = 20;

    public const uint MbOk = 0x00000000;
    public const uint MbIconError = 0x00000010;
    public const uint MbIconWarning = 0x00000030;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    // ---- Registry (advapi32.dll) ----

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyExW(
        nint hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out nint phkResult);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegCreateKeyExW(
        nint hKey,
        string lpSubKey,
        uint reserved,
        nint lpClass,
        uint dwOptions,
        uint samDesired,
        nint lpSecurityAttributes,
        out nint phkResult,
        out uint lpdwDisposition);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueExW(
        nint hKey,
        string lpValueName,
        nint lpReserved,
        out uint lpType,
        void* lpData,
        ref uint lpcbData);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegSetValueExW(
        nint hKey,
        string lpValueName,
        uint reserved,
        uint dwType,
        void* lpData,
        uint cbData);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(nint hKey);

    // ---- Process / Thread / Memory (kernel32.dll) ----

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentThread();

    [LibraryImport("kernel32.dll")]
    public static partial ulong GetTickCount64();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSizeEx(
        nint hProcess,
        nint dwMinimumWorkingSetSize,
        nint dwMaximumWorkingSetSize,
        uint flags);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(
        nint hProcess,
        int processInformationClass,
        void* processInformation,
        uint processInformationSize);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadPriority(nint hThread, int nPriority);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint hMem);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint hMem);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint hMem);

    // ---- Window / DPI / Clipboard / MessageBox (user32.dll) ----

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint hWndNewOwner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint uFormat, nint hMem);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint hWnd, string lpText, string lpCaption, uint uType);

    // ---- DWM Dark Titlebar (dwmapi.dll) ----

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(
        nint hwnd,
        int dwAttribute,
        void* pvAttribute,
        int cbAttribute);

    // ---- Managed Helpers ----

    public static bool TryOpenHkcuRead(string subKey, out nint hKey)
    {
        if (RegOpenKeyExW(HkeyCurrentUser, subKey, 0, KeyRead, out hKey) == 0)
            return true;
        hKey = 0;
        return false;
    }

    public static bool TryCreateHkcuWrite(string subKey, out nint hKey)
    {
        if (RegCreateKeyExW(HkeyCurrentUser, subKey, 0, 0, 0, KeyWrite, 0, out hKey, out _) == 0)
            return true;
        hKey = 0;
        return false;
    }

    public static void CloseRegKey(nint hKey)
    {
        if (hKey != 0) RegCloseKey(hKey);
    }

    public static bool TryReadRegString(nint hKey, string valueName, out string value)
    {
        char* buf = stackalloc char[128];
        uint cbData = 128 * sizeof(char);
        if (RegQueryValueExW(hKey, valueName, 0, out uint type, buf, ref cbData) == 0 &&
            type == RegSz &&
            cbData >= sizeof(char))
        {
            int chars = (int)(cbData / sizeof(char));
            while (chars > 0 && buf[chars - 1] == '\0') chars--;
            value = new string(buf, 0, chars);
            return true;
        }

        value = string.Empty;
        return false;
    }

    public static bool TryReadRegDword(nint hKey, string valueName, out int value)
    {
        int raw = 0;
        uint cbData = sizeof(int);
        if (RegQueryValueExW(hKey, valueName, 0, out uint type, &raw, ref cbData) == 0 &&
            type == RegDword &&
            cbData == sizeof(int))
        {
            value = raw;
            return true;
        }

        value = 0;
        return false;
    }

    public static void WriteRegString(nint hKey, string valueName, string value)
    {
        fixed (char* ptr = value)
        {
            uint cbData = (uint)((value.Length + 1) * sizeof(char));
            RegSetValueExW(hKey, valueName, 0, RegSz, ptr, cbData);
        }
    }

    public static void WriteRegDword(nint hKey, string valueName, int value)
    {
        RegSetValueExW(hKey, valueName, 0, RegDword, &value, sizeof(int));
    }

    public static void TrimWorkingSet()
    {
        try
        {
            SetProcessWorkingSetSizeEx(GetCurrentProcess(), (nint)(-1), (nint)(-1), 0);
        }
        catch
        {
            // Ignore OS restrictions
        }
    }

    public static void SetEcoQos(bool enabled)
    {
        try
        {
            var state = new ProcessPowerThrottlingState
            {
                Version = PowerThrottlingCurrentVersion,
                ControlMask = PowerThrottlingExecutionSpeed,
                StateMask = enabled ? PowerThrottlingExecutionSpeed : 0u,
            };
            SetProcessInformation(
                GetCurrentProcess(),
                ProcessPowerThrottling,
                &state,
                (uint)sizeof(ProcessPowerThrottlingState));
        }
        catch
        {
            // Unsupported on older Windows builds
        }
    }

    public static void SetCurrentThreadBelowNormal(bool belowNormal)
    {
        try
        {
            SetThreadPriority(GetCurrentThread(), belowNormal ? ThreadPriorityBelowNormal : ThreadPriorityNormal);
        }
        catch
        {
            // Ignore
        }
    }

    public static double GetWindowDpiScale(nint hwnd)
    {
        if (hwnd == 0) return 1.0;
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi >= 96) return Math.Clamp(dpi / 96.0, 1.0, 2.0);
        }
        catch
        {
            // Fallback to default DPI
        }
        return 1.0;
    }

    public static void SetWindowDarkTitleBar(nint hwnd, bool dark)
    {
        if (hwnd == 0) return;
        try
        {
            int useDark = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, &useDark, sizeof(int));
        }
        catch
        {
            // Ignore on Windows versions without DWM dark mode attribute
        }
    }

    public static bool TrySetClipboardText(nint ownerHwnd, string text)
    {
        nuint byteCount = (nuint)(text.Length + 1) * sizeof(char);
        nint hGlobal = GlobalAlloc(GmemMoveable, byteCount);
        if (hGlobal == 0) return false;

        nint locked = GlobalLock(hGlobal);
        if (locked == 0)
        {
            GlobalFree(hGlobal);
            return false;
        }

        try
        {
            fixed (char* src = text)
            {
                Buffer.MemoryCopy(src, (void*)locked, (long)byteCount, (long)text.Length * sizeof(char));
                ((char*)locked)[text.Length] = '\0';
            }
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        // Clipboard may briefly be locked by another process; retry a few times.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(ownerHwnd))
            {
                try
                {
                    EmptyClipboard();
                    if (SetClipboardData(CfUnicodeText, hGlobal) != 0)
                    {
                        hGlobal = 0; // Ownership transferred to Windows
                        return true;
                    }
                }
                finally
                {
                    CloseClipboard();
                }
                break;
            }
            Thread.Sleep(10);
        }

        if (hGlobal != 0) GlobalFree(hGlobal);
        return false;
    }

    public static void ShowMessageBox(nint ownerHwnd, string text, string caption, uint flags)
    {
        MessageBoxW(ownerHwnd, text, caption, flags);
    }
}
