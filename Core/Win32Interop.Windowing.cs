using System;
using System.Runtime.InteropServices;

namespace FastExplorer.Core
{
    public static partial class Win32Interop
    {
        #region Window Management & DWM

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool SetForegroundWindow(nint hWnd);

        [LibraryImport("user32.dll")]
        public static partial nint GetForegroundWindow();

        [LibraryImport("kernel32.dll")]
        public static partial uint GetCurrentThreadId();

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool BringWindowToTop(nint hWnd);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool ShowWindow(nint hWnd, int nCmdShow);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool IsIconic(nint hWnd);

        [LibraryImport("user32.dll")]
        public static partial nint SetFocus(nint hWnd);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool GetWindowRect(nint hWnd, out RECT lpRect);

        [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

        public static void ResetNonClientCaptionHover(nint hWnd)
        {
            if (hWnd == nint.Zero) return;
            try
            {
                const uint WM_CANCELMODE = 0x001F;
                const uint WM_NCMOUSEMOVE = 0x00A0;
                const uint WM_NCMOUSELEAVE = 0x02A2;
                const uint WM_MOUSEMOVE = 0x0200;
                const uint WM_MOUSELEAVE = 0x02A3;
                const nuint HTCAPTION = 2;

                int x = 40;
                int y = 12;
                if (GetWindowRect(hWnd, out RECT rect))
                {
                    x = rect.Left + 40;
                    y = rect.Top + 12;
                }

                nint screenLParam = (nint)(((y & 0xFFFF) << 16) | (x & 0xFFFF));
                nint clientLParam = (nint)((12 << 16) | 40);

                ReleaseCapture();
                SendMessage(hWnd, WM_CANCELMODE, 0, 0);
                SendMessage(hWnd, WM_NCMOUSEMOVE, HTCAPTION, screenLParam);
                SendMessage(hWnd, WM_NCMOUSELEAVE, 0, 0);
                SendMessage(hWnd, WM_MOUSEMOVE, 0, clientLParam);
                SendMessage(hWnd, WM_MOUSELEAVE, 0, 0);

                nint child = FindWindowExW(hWnd, nint.Zero, null, null);
                while (child != nint.Zero)
                {
                    PostMessage(child, WM_NCMOUSEMOVE, (nint)HTCAPTION, screenLParam);
                    PostMessage(child, WM_NCMOUSELEAVE, nint.Zero, nint.Zero);
                    PostMessage(child, WM_MOUSEMOVE, nint.Zero, clientLParam);
                    PostMessage(child, WM_MOUSELEAVE, nint.Zero, nint.Zero);
                    child = FindWindowExW(hWnd, child, null, null);
                }
            }
            catch { }
        }

        public const int SW_RESTORE = 9;
        public const int SW_SHOW = 5;
        public const int SW_SHOWDEFAULT = 10;
        public const int SM_CXSCREEN = 0;
        public const uint WM_POWERBROADCAST = 0x0218;
        public const nuint PBT_APMSUSPEND = 0x0004;
        public const nuint PBT_APMRESUMESUSPEND = 0x0007;
        public const nuint PBT_APMRESUMEAUTOMATIC = 0x0012;
        public static readonly nint HWND_TOP = nint.Zero;
        public static readonly nint HWND_TOPMOST = (nint)(-1);
        public static readonly nint HWND_NOTOPMOST = (nint)(-2);
        public const uint SWP_SHOWWINDOW = 0x0040;

        [LibraryImport("user32.dll")]
        public static partial int GetSystemMetrics(int nIndex);

        /// <summary>
        /// Windows 10/11 のフォアグラウンド制限を突破し、確実にウィンドウを最前面にアクティブ化する
        /// </summary>
        public static void ForceForegroundWindow(nint hWnd)
        {
            if (hWnd == nint.Zero) return;

            try
            {
                nint fgWnd = GetForegroundWindow();
                uint fgThread = fgWnd != nint.Zero ? GetWindowThreadProcessId(fgWnd, out _) : 0;
                uint curThread = GetCurrentThreadId();

                if (fgThread != 0 && fgThread != curThread)
                {
                    AttachThreadInput(curThread, fgThread, true);
                }

                if (IsIconic(hWnd))
                {
                    ShowWindow(hWnd, SW_RESTORE);
                }
                else
                {
                    ShowWindow(hWnd, SW_SHOW);
                }

                // TOPMOST トグル技法 (Windows OS による最前面化ブロックを確実に回避)
                SetWindowPos(hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                SetWindowPos(hWnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);

                SetForegroundWindow(hWnd);
                BringWindowToTop(hWnd);
                SetFocus(hWnd);

                if (fgThread != 0 && fgThread != curThread)
                {
                    AttachThreadInput(curThread, fgThread, false);
                }
            }
            catch { }
        }

        [LibraryImport("dwmapi.dll")]
        public static partial int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

        public const int DWMWA_TRANSITION_ONOFF = 3;
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_BORDER_COLOR = 34;
        public const int DWMWA_CAPTION_COLOR = 35;
        public const int DWMWA_TEXT_COLOR = 36;
        public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

        public const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
        public const int DWMWA_COLOR_DEFAULT = unchecked((int)0xFFFFFFFF);

        public static void ApplyImmersiveDarkMode(nint hWnd, bool isDark)
        {
            if (hWnd == nint.Zero) return;
            try
            {
                int darkMode = isDark ? 1 : 0;
                int hr = DwmSetWindowAttribute(hWnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
                if (hr != 0)
                {
                    DwmSetWindowAttribute(hWnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref darkMode, sizeof(int));
                }
            }
            catch { }
        }

        public const int GWL_STYLE = -16;
        public const uint WS_CAPTION = 0x00C00000;
        public const uint WS_THICKFRAME = 0x00040000;
        public const uint WS_MINIMIZEBOX = 0x00020000;
        public const uint WS_MAXIMIZEBOX = 0x00010000;
        public const uint WS_SYSMENU = 0x00080000;

        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_FRAMECHANGED = 0x0020;

        public const uint WM_SETICON = 0x0080;
        public const int ICON_SMALL = 0;
        public const int ICON_BIG = 1;
        public const uint IMAGE_ICON = 1;
        public const uint LR_LOADFROMFILE = 0x0010;

        [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        public static partial nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

        [LibraryImport("user32.dll", SetLastError = true)]
        public static partial int GetWindowLongW(nint hWnd, int nIndex);

        [LibraryImport("user32.dll", SetLastError = true)]
        public static partial int SetWindowLongW(nint hWnd, int nIndex, int dwNewLong);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool SetProcessWorkingSetSize(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [LibraryImport("user32.dll")]
        public static partial uint GetDpiForWindow(nint hwnd);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool ReleaseCapture();

        [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
        public static partial nint SendMessage(nint hWnd, uint msg, nuint wParam, nint lParam);

        [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
        public static partial nint FindWindowW(string? lpClassName, string? lpWindowName);

        [LibraryImport("user32.dll")]
        public static partial nint LoadCursorW(nint hInstance, nint lpCursorName);

        [LibraryImport("user32.dll")]
        public static partial nint SetCursor(nint hCursor);

        public const int IDC_ARROW = 32512;
        public const int IDC_SIZEWE = 32644;

        public const uint WM_NCLBUTTONDOWN = 0x00A1;
        public const nuint HTCAPTION = 2;
        public const uint WM_SYSCOMMAND = 0x0112;
        public const nuint SC_MOVE = 0xF010;
        public const nuint SC_RESTORE = 0xF120;

        #endregion
    }
}
