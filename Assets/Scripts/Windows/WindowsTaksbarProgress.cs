using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SVN.Core;

public static class WindowsTaskbarProgress
{
    public enum TaskbarState
    {
        NoProgress = 0,
        Indeterminate = 0x1,
        Normal = 0x2,
        Error = 0x4,
        Paused = 0x8
    }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN

    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr hwnd);
        [PreserveSig] int DeleteTab(IntPtr hwnd);
        [PreserveSig] int ActivateTab(IntPtr hwnd);
        [PreserveSig] int SetActiveAlt(IntPtr hwnd);
        [PreserveSig] int MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);
        [PreserveSig] int SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
        [PreserveSig] int SetProgressState(IntPtr hwnd, TaskbarState tbpFlags);
    }

    [ComImport, Guid("56fdf344-fd6d-11d0-958a-006097c9a090"), ClassInterface(ClassInterfaceType.None)]
    private class CTaskbarList { }

    private const int S_OK = 0;

    private static readonly object SyncRoot = new object();
    private static ITaskbarList3 _taskbarList;
    private static IntPtr _mainWindowHandle;

    private static bool InitializeLocked()
    {
        if (_taskbarList != null && _mainWindowHandle != IntPtr.Zero)
            return true;

        try
        {
            IntPtr hwnd = Process.GetCurrentProcess().MainWindowHandle;
            if (hwnd == IntPtr.Zero)
                return false;

            var taskbar = (ITaskbarList3)new CTaskbarList();
            int hr = taskbar.HrInit();
            if (hr != S_OK)
            {
                ReleaseComObjectSafe(taskbar);
                return false;
            }

            _mainWindowHandle = hwnd;
            _taskbarList = taskbar;
            return true;
        }
        catch
        {
            ResetStateLocked();
            return false;
        }
    }

    public static void SetState(TaskbarState state)
    {
        lock (SyncRoot)
        {
            if (!InitializeLocked()) return;

            try
            {
                _taskbarList.SetProgressState(_mainWindowHandle, state);
            }
            catch { }
        }
    }

    public static void SetProgress(int current, int total)
    {
        lock (SyncRoot)
        {
            if (!InitializeLocked()) return;

            try
            {
                if (total <= 0) return;

                if (current < 0) current = 0;
                if (current > total) current = total;

                _taskbarList.SetProgressValue(_mainWindowHandle, (ulong)current, (ulong)total);
            }
            catch { }
        }
    }

    public static void Reset()
    {
        SetState(TaskbarState.NoProgress);
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    public static void Flash(uint count = 3, uint timeout = 0, uint flags = 0x00000003)
    {
        try
        {
            IntPtr hwnd = Process.GetCurrentProcess().MainWindowHandle;
            if (hwnd == IntPtr.Zero) return;

            var fw = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = hwnd,
                dwFlags = flags,
                uCount = count,
                dwTimeout = timeout
            };

            FlashWindowEx(ref fw);
        }
        catch { }
    }

    public static void Release()
    {
        lock (SyncRoot)
        {
            if (_taskbarList != null && _mainWindowHandle != IntPtr.Zero)
            {
                try { _taskbarList.SetProgressState(_mainWindowHandle, TaskbarState.NoProgress); }
                catch { }
            }

            ResetStateLocked();
        }
    }

    private static void ResetStateLocked()
    {
        if (_taskbarList != null)
            ReleaseComObjectSafe(_taskbarList);

        _taskbarList = null;
        _mainWindowHandle = IntPtr.Zero;
    }

    private static void ReleaseComObjectSafe(object comObj)
    {
        if (comObj == null) return;
        try
        {
            if (Marshal.IsComObject(comObj))
                Marshal.FinalReleaseComObject(comObj);
        }
        catch { }
    }

#else
    public static void SetState(TaskbarState state) { }
    public static void SetProgress(int current, int total) { }
    public static void Reset() { }
    public static void Flash(uint count = 3, uint timeout = 0, uint flags = 0x00000003) { }
    public static void Release() { }
#endif
}