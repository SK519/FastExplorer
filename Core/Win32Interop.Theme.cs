using System;
using System.Runtime.InteropServices;

namespace FastExplorer.Core
{
    public static partial class Win32Interop
    {
        #region Clipboard & Ole

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool OpenClipboard(nint hWndNewOwner);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool CloseClipboard();

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool EmptyClipboard();

        [LibraryImport("user32.dll", SetLastError = true)]
        public static partial nint GetClipboardData(uint uFormat);

        [LibraryImport("user32.dll", SetLastError = true)]
        public static partial nint SetClipboardData(uint uFormat, nint hMem);

        [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        public static partial uint RegisterClipboardFormatW(string lpszFormat);

        [LibraryImport("user32.dll")]
        public static partial short GetKeyState(int nVirtKey);

        [LibraryImport("user32.dll")]
        public static partial short GetAsyncKeyState(int vKey);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        public static partial nint GlobalAlloc(uint uFlags, nuint dwBytes);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        public static partial nint GlobalLock(nint hMem);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool GlobalUnlock(nint hMem);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        public static partial nint GlobalFree(nint hMem);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint DragQueryFileW(nint hDrop, uint iFile, [Out] System.Text.StringBuilder? lpszFile, uint cch);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool IsClipboardFormatAvailable(uint format);

        [LibraryImport("ole32.dll")]
        public static partial int OleInitialize(nint pvReserved);

        [LibraryImport("ole32.dll")]
        public static partial void OleUninitialize();

        #endregion

        #region Theme & UxTheme

        public enum PreferredAppMode
        {
            Default = 0,
            AllowDark = 1,
            ForceDark = 2,
            ForceLight = 3,
            Max = 4
        }

        [LibraryImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
        public static partial PreferredAppMode SetPreferredAppMode(PreferredAppMode appMode);

        [LibraryImport("uxtheme.dll", EntryPoint = "#133", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool AllowDarkModeForWindow(nint hWnd, [MarshalAs(UnmanagedType.Bool)] bool allow);

        [LibraryImport("uxtheme.dll", EntryPoint = "#136", SetLastError = true)]
        public static partial void FlushMenuThemes();

        [LibraryImport("uxtheme.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        public static partial int SetWindowTheme(nint hWnd, string pszSubAppName, string? pszSubIdList);

        #endregion
    }
}
