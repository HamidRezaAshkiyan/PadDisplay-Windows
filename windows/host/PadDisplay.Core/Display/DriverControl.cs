using System.Runtime.InteropServices;

namespace PadDisplay.Core;

public sealed class DriverControl
{
    public static readonly Guid InterfaceGuid = new("A7E5C3B1-4D2F-4A18-9C61-7B0E5D11A4C2");
    private const uint SetMode = (0x22u << 16) | (0x800u << 2);
    private const uint Arrive = (0x22u << 16) | (0x801u << 2);
    private const uint Depart = (0x22u << 16) | (0x802u << 2);
    private const uint Status = (0x22u << 16) | (0x803u << 2);

    public bool TryOpen(out string? error)
    {
        error = null;
        var path = FindPath();
        if (path == null)
        {
            error = "PadDisplay driver is not installed. Build and install it with scripts\\build-driver.ps1 and scripts\\install-driver.ps1.";
            return false;
        }
        Path = path;
        return true;
    }

    public string? Path { get; private set; }

    public void SetModeAndArrive(int width, int height, int refreshHz)
    {
        width &= ~1;
        height &= ~1;
        var mode = new byte[12];
        BitConverter.GetBytes(width).CopyTo(mode, 0);
        BitConverter.GetBytes(height).CopyTo(mode, 4);
        BitConverter.GetBytes(refreshHz).CopyTo(mode, 8);
        IoctlOrThrow(SetMode, mode, "Set PadDisplay mode");
        IoctlOrThrow(Arrive, null, "Plug PadDisplay monitor");
    }

    public void DepartMonitor() => Ioctl(Depart, null, null, out _);

    public bool TryStatus(out bool connected, out bool ready, out int width, out int height)
    {
        connected = false;
        ready = false;
        width = 0;
        height = 0;
        var output = new byte[20];
        if (!Ioctl(Status, null, output, out _))
        {
            return false;
        }
        connected = BitConverter.ToUInt32(output, 0) != 0;
        width = BitConverter.ToInt32(output, 4);
        height = BitConverter.ToInt32(output, 8);
        ready = BitConverter.ToUInt32(output, 16) != 0;
        return true;
    }

    private void IoctlOrThrow(uint code, byte[]? input, string action)
    {
        if (!Ioctl(code, input, null, out var error))
        {
            throw new InvalidOperationException($"{action} failed (Win32 {error}). Confirm the PadDisplay driver is installed and test signing is on.");
        }
    }

    private bool Ioctl(uint code, byte[]? input, byte[]? output, out int error)
    {
        error = 0;
        if (Path == null && !TryOpen(out _))
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }
        var handle = NativeDevice.CreateFile(Path!, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle == new IntPtr(-1))
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }
        try
        {
            var ok = NativeDevice.DeviceIoControl(handle, code, input, (uint)(input?.Length ?? 0), output, (uint)(output?.Length ?? 0), out _, IntPtr.Zero);
            if (!ok)
            {
                error = Marshal.GetLastWin32Error();
            }
            return ok;
        }
        finally
        {
            NativeDevice.CloseHandle(handle);
        }
    }

    private static string? FindPath()
    {
        var guid = InterfaceGuid;
        var list = NativeDevice.SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, 0x12);
        if (list == new IntPtr(-1))
        {
            return null;
        }
        try
        {
            var data = new NativeDevice.DeviceInterfaceData { Size = Marshal.SizeOf<NativeDevice.DeviceInterfaceData>() };
            if (!NativeDevice.SetupDiEnumDeviceInterfaces(list, IntPtr.Zero, ref guid, 0, ref data))
            {
                return null;
            }
            NativeDevice.SetupDiGetDeviceInterfaceDetail(list, ref data, IntPtr.Zero, 0, out var required, IntPtr.Zero);
            var buffer = Marshal.AllocHGlobal((int)required);
            try
            {
                Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                if (!NativeDevice.SetupDiGetDeviceInterfaceDetail(list, ref data, buffer, required, out _, IntPtr.Zero))
                {
                    return null;
                }
                return Marshal.PtrToStringUni(buffer + 4);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            NativeDevice.SetupDiDestroyDeviceInfoList(list);
        }
    }
}

internal static class NativeDevice
{
    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInterfaceData
    {
        public int Size;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref DeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref DeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(IntPtr device, uint code, byte[]? input, uint inputSize, byte[]? output, uint outputSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);
}
