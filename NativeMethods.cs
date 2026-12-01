using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace AirBar;

internal static class NativeMethods
{
    public const int WmNcLeftButtonDown = 0x00A1;
    public const int HtCaption = 2;
    public const int WsChild = 0x40000000;
    public const int WsVisible = 0x10000000;
    public const int WsClipSiblings = 0x04000000;
    public static readonly int ShowWidgetMessage = RegisterWindowMessage("AirBar.ShowWidget");
    public static readonly int TaskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmWindowCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const int DwmCornerRound = 2;
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);
    private static readonly IntPtr HwndTop = IntPtr.Zero;

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    public struct ScreenRect : IEquatable<ScreenRect>
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;

        public readonly bool Equals(ScreenRect other) =>
            Left == other.Left && Top == other.Top && Right == other.Right && Bottom == other.Bottom;

        public override readonly bool Equals(object? other) => other is ScreenRect otherRect && Equals(otherRect);

        public override readonly int GetHashCode() => HashCode.Combine(Left, Top, Right, Bottom);
    }

    private delegate bool EnumWindowsCallback(IntPtr windowHandle, IntPtr callbackParameter);

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr windowHandle, int message, IntPtr wordParameter, IntPtr longParameter);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr windowHandle, out ScreenRect windowBounds);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr windowHandle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr windowHandle, int message, IntPtr wordParameter, IntPtr longParameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string messageName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parentHandle, EnumWindowsCallback callback, IntPtr callbackParameter);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr windowHandle, out uint processId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr windowHandle, int attribute, ref int attributeValue, int attributeSize);

    public static void ApplyModernFrame(IntPtr windowHandle)
    {
        int enabled = 1;
        DwmSetWindowAttribute(windowHandle, DwmUseImmersiveDarkMode, ref enabled, sizeof(int));
        int cornerPreference = DwmCornerRound;
        DwmSetWindowAttribute(windowHandle, DwmWindowCornerPreference, ref cornerPreference, sizeof(int));
        int borderColorRef = 0x00342E2C; // COLORREF (0x00BBGGRR): a faint warm-grey hairline
        DwmSetWindowAttribute(windowHandle, DwmBorderColor, ref borderColorRef, sizeof(int));
    }

    public static void SignalExistingInstance() =>
        PostMessage(HwndBroadcast, ShowWidgetMessage, IntPtr.Zero, IntPtr.Zero);

    public static void MoveWindowAtomically(IntPtr windowHandle, int x, int y, int width, int height) =>
        SetWindowPos(windowHandle, IntPtr.Zero, x, y, width, height, SwpNoZOrder | SwpNoActivate);

    public static IntPtr FindTaskbar() => FindWindow("Shell_TrayWnd", null);

    /// <summary>Positions a child window (coordinates relative to its parent) above its siblings.</summary>
    public static void PlaceChildOnTop(IntPtr childHandle, ScreenRect boundsInParent) =>
        SetWindowPos(childHandle, HwndTop, boundsInParent.Left, boundsInParent.Top, boundsInParent.Width, boundsInParent.Height,
            SwpNoActivate | SwpShowWindow);

    public static int? FindTrayLeft(IntPtr taskbarHandle)
    {
        IntPtr trayHandle = FindWindowEx(taskbarHandle, IntPtr.Zero, "TrayNotifyWnd", null);
        return trayHandle != IntPtr.Zero && GetWindowRect(trayHandle, out ScreenRect trayBounds) && trayBounds.Width > 0
            ? trayBounds.Left
            : null;
    }

    /// <summary>
    /// The free horizontal slot on the left of the taskbar, in screen pixels: from the right edge of
    /// other apps' embedded widgets (e.g. a usage monitor) to the left edge of the Start button / task list.
    /// </summary>
    public static (int SlotLeft, int SlotRight) FindLeftSlot(IntPtr taskbarHandle, IntPtr ownChildHandle)
    {
        GetWindowRect(taskbarHandle, out ScreenRect taskbarBounds);
        GetWindowThreadProcessId(taskbarHandle, out uint explorerProcessId);

        int slotRight = taskbarBounds.Right;
        foreach (string shellClassName in new[] { "Start", "ReBarWindow32" })
        {
            IntPtr shellPartHandle = FindWindowEx(taskbarHandle, IntPtr.Zero, shellClassName, null);
            if (shellPartHandle != IntPtr.Zero
                && GetWindowRect(shellPartHandle, out ScreenRect shellPartBounds)
                && shellPartBounds.Width > 0
                && shellPartBounds.Left > taskbarBounds.Left)
            {
                slotRight = Math.Min(slotRight, shellPartBounds.Left);
            }
        }

        EnumChildWindows(taskbarHandle, (childHandle, _) =>
        {
            if (childHandle == ownChildHandle || GetParent(childHandle) != taskbarHandle || !IsWindowVisible(childHandle))
            {
                return true;
            }

            GetWindowThreadProcessId(childHandle, out uint childProcessId);
            if (childProcessId != explorerProcessId
                && GetWindowRect(childHandle, out ScreenRect foreignBounds)
                && foreignBounds.Right <= slotRight
                && foreignBounds.Width < taskbarBounds.Width / 2)
            {
                neighbourBoundsByHandle[childHandle] = foreignBounds;
            }

            return true;
        }, IntPtr.Zero);

        // Neighbour widgets hide or step aside while a shell flyout (volume, network, calendar) is open.
        // Keep their space reserved for as long as their window exists, so this widget doesn't jump into it and back.
        int slotLeft = taskbarBounds.Left;
        foreach (IntPtr neighbourHandle in neighbourBoundsByHandle.Keys.ToArray())
        {
            if (!IsWindow(neighbourHandle) || GetParent(neighbourHandle) != taskbarHandle)
            {
                neighbourBoundsByHandle.Remove(neighbourHandle);
                continue;
            }

            slotLeft = Math.Max(slotLeft, neighbourBoundsByHandle[neighbourHandle].Right);
        }

        return (slotLeft, slotRight);
    }

    private static readonly Dictionary<IntPtr, ScreenRect> neighbourBoundsByHandle = [];
}
