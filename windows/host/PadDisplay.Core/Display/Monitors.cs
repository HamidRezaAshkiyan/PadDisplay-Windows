using System.Runtime.InteropServices;

namespace PadDisplay.Core;

public readonly record struct PixelRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
}

public readonly record struct MonitorDesc(string DeviceName, string FriendlyName, PixelRect Bounds, bool Primary)
{
    public bool IsPadDisplay => FriendlyName.Contains("PadDisplay", StringComparison.OrdinalIgnoreCase);
}

public static class MonitorLocator
{
    public static IReadOnlyList<MonitorDesc> Enumerate()
    {
        var found = new List<MonitorDesc>();
        bool Callback(IntPtr monitor, IntPtr hdc, ref Native.Rect rect, IntPtr data)
        {
            var info = new Native.MonitorInfoEx { Size = Marshal.SizeOf<Native.MonitorInfoEx>() };
            if (!Native.GetMonitorInfo(monitor, ref info))
            {
                return true;
            }
            var device = new Native.DisplayDevice { Size = Marshal.SizeOf<Native.DisplayDevice>() };
            var friendly = info.DeviceName;
            if (Native.EnumDisplayDevices(info.DeviceName, 0, ref device, 0))
            {
                friendly = device.DeviceString;
            }
            found.Add(new MonitorDesc(
                info.DeviceName,
                friendly,
                new PixelRect(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top),
                (info.Flags & 1) != 0));
            return true;
        }

        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero);
        return found;
    }

    public static bool TryFindPadDisplay(out MonitorDesc monitor) =>
        TryFindArrived(new HashSet<string>(StringComparer.OrdinalIgnoreCase), out monitor);

    public static bool TryFindArrived(IReadOnlySet<string> presentBefore, out MonitorDesc monitor)
    {
        MonitorDesc? named = null;
        MonitorDesc? added = null;
        foreach (var candidate in Enumerate())
        {
            if (candidate.IsPadDisplay)
            {
                named = candidate;
                break;
            }
            if (!presentBefore.Contains(candidate.DeviceName))
            {
                added ??= candidate;
            }
        }

        if (named.HasValue)
        {
            monitor = named.Value;
            return true;
        }
        if (added.HasValue)
        {
            monitor = added.Value;
            return true;
        }

        monitor = default;
        return false;
    }

    public static MonitorDesc Primary()
    {
        var all = Enumerate();
        foreach (var monitor in all)
        {
            if (monitor.Primary)
            {
                return monitor;
            }
        }

        if (all.Count == 0)
        {
            throw new InvalidOperationException("No display is attached.");
        }

        return all[0];
    }
}

public static class PointerInjector
{
    public static bool Apply(InputMessage input, PixelRect bounds)
    {
        if (bounds.Width <= 1 || bounds.Height <= 1)
        {
            return false;
        }

        var x = bounds.Left + (int)(Math.Clamp(input.X, 0, 1) * bounds.Width);
        var y = bounds.Top + (int)(Math.Clamp(input.Y, 0, 1) * bounds.Height);
        var abs = ToAbsolute(x, y);
        var flags = Native.MouseEventAbsolute | Native.MouseEventVirtualDesk | Native.MouseEventMove;
        if (input.Wheel != 0)
        {
            flags |= Native.MouseEventWheel;
        }
        var phase = input.Phase.ToLowerInvariant();
        if (phase is "down")
        {
            flags |= Native.MouseEventLeftDown;
        }
        else if (phase is "up" or "cancel")
        {
            flags |= Native.MouseEventLeftUp;
        }

        var mouse = new Native.Input
        {
            Type = 0,
            Mouse = new Native.MouseInput
            {
                X = abs.X,
                Y = abs.Y,
                MouseData = input.Wheel,
                Flags = flags
            }
        };
        return Native.SendInput(1, [mouse], Marshal.SizeOf<Native.Input>()) == 1;
    }

    public static bool TryReadCursor(out int x, out int y)
    {
        if (!Native.GetCursorPos(out var point))
        {
            x = 0;
            y = 0;
            return false;
        }

        x = point.X;
        y = point.Y;
        return true;
    }

    private static (int X, int Y) ToAbsolute(int x, int y)
    {
        var left = Native.GetSystemMetrics(76);
        var top = Native.GetSystemMetrics(77);
        var width = Math.Max(1, Native.GetSystemMetrics(78));
        var height = Math.Max(1, Native.GetSystemMetrics(79));
        var ax = (int)Math.Round((x - left) * 65535.0 / (width - 1));
        var ay = (int)Math.Round((y - top) * 65535.0 / (height - 1));
        return (Math.Clamp(ax, 0, 65535), Math.Clamp(ay, 0, 65535));
    }
}

internal static class Native
{
    public const uint MouseEventMove = 0x0001;
    public const uint MouseEventLeftDown = 0x0002;
    public const uint MouseEventLeftUp = 0x0004;
    public const uint MouseEventWheel = 0x0800;
    public const uint MouseEventAbsolute = 0x8000;
    public const uint MouseEventVirtualDesk = 0x4000;

    public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref Rect rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseInput
    {
        public int X;
        public int Y;
        public int MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    public struct Input
    {
        [FieldOffset(0)]
        public int Type;
        [FieldOffset(8)]
        public MouseInput Mouse;
    }

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice displayDevice, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct WinPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out WinPoint point);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint count, Input[] inputs, int size);
}
