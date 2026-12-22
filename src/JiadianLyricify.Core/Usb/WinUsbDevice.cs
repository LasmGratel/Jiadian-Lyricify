using System.Runtime.InteropServices;
using System.Text;

namespace JiadianLyricify.Core.Usb;

public sealed class WinUsbDevice : IDisposable
{
    public static readonly Guid GuidDevInterfaceWinUsb = new(0xDEE824EF, 0x729B, 0x4A0E, 0x9C, 0x14, 0xB7, 0x11, 0x7D, 0x33, 0xA8, 0x17);

    public const string GoneMark = "[GONE]";

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    private const uint PIPE_TRANSFER_TIMEOUT = 0x03;
    private const int UsbdPipeTypeBulk = 2;
    private const byte UsbStringDescriptorType = 0x03;
    private const byte SnStringIndex = 3;
    private const ushort LangIdEnUs = 0x0409;

    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;
    private const int ERROR_GEN_FAILURE = 31;
    private const int ERROR_SEM_TIMEOUT = 121;
    private const int ERROR_NO_MORE_ITEMS = 259;
    private const int ERROR_OPERATION_ABORTED = 995;
    private const int ERROR_DEVICE_NOT_CONNECTED = 1167;
    private const int ERROR_NOT_FOUND = 1168;

    private IntPtr _fileHandle;
    private IntPtr _winUsbHandle;
    private bool _disposed;

    public byte PipeOut { get; private set; }
    public byte PipeIn { get; private set; }
    public ushort MaxPacket { get; private set; } = 64;
    public string? Serial { get; private set; }
    public string DevicePath { get; }

    private WinUsbDevice(string path, IntPtr fileHandle, IntPtr winUsbHandle)
    {
        DevicePath = path;
        _fileHandle = fileHandle;
        _winUsbHandle = winUsbHandle;
    }

    public static bool IsGone(string error) => error.Contains(GoneMark, StringComparison.Ordinal);

    private static bool IsGoneCode(int err) =>
        err is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND or ERROR_GEN_FAILURE
            or ERROR_DEVICE_NOT_CONNECTED or ERROR_NOT_FOUND;

    public static void ValidateTimeout(uint ms)
    {
        if (ms == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ms), "USB pipe timeout must be > 0ms (0 disables timeout).");
        }
    }

    public static List<string> ListPaths()
    {
        Guid guid = GuidDevInterfaceWinUsb;
        IntPtr hDev = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (hDev == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            throw new IOException($"SetupDiGetClassDevsW failed: WinError {err}");
        }

        try
        {
            var paths = new List<string>();
            uint idx = 0;
            while (true)
            {
                var did = new SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
                };

                if (!SetupDiEnumDeviceInterfaces(hDev, IntPtr.Zero, ref guid, idx, ref did))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_NO_MORE_ITEMS)
                    {
                        break;
                    }
                    throw new IOException($"SetupDiEnumDeviceInterfaces failed: WinError {err}");
                }

                uint required = 0;
                SetupDiGetDeviceInterfaceDetailW(hDev, ref did, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required == 0)
                {
                    idx++;
                    continue;
                }

                IntPtr buf = Marshal.AllocHGlobal((int)required);
                try
                {
                    // On 64-bit Windows SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize is 8; on 32-bit it is 6.
                    // DevicePath starts at byte offset 4 in both layouts.
                    int cbSize = IntPtr.Size == 8 ? 8 : 6;
                    Marshal.WriteInt32(buf, 0, cbSize);

                    if (!SetupDiGetDeviceInterfaceDetailW(hDev, ref did, buf, required, out _, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        throw new IOException($"SetupDiGetDeviceInterfaceDetailW failed: WinError {err}");
                    }

                    string? path = Marshal.PtrToStringUni(IntPtr.Add(buf, 4));
                    if (!string.IsNullOrEmpty(path))
                    {
                        paths.Add(path);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }

                idx++;
            }

            return paths;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hDev);
        }
    }

    public static WinUsbDevice Open(string path, uint timeoutMs = 3000)
    {
        ValidateTimeout(timeoutMs);

        IntPtr file = CreateFileW(
            path,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);

        if (file == IntPtr.Zero || file == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            if (IsGoneCode(err))
            {
                throw new IOException($"{GoneMark} Device disconnected (CreateFileW WinError {err})");
            }
            throw new IOException($"CreateFileW failed: WinError {err} (5 = access denied / device in use)");
        }

        IntPtr winUsbHandle = IntPtr.Zero;
        if (!WinUsb_Initialize(file, out winUsbHandle) || winUsbHandle == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            CloseHandle(file);
            if (IsGoneCode(err))
            {
                throw new IOException($"{GoneMark} Device disconnected (WinUsb_Initialize WinError {err})");
            }
            throw new IOException($"WinUsb_Initialize failed: WinError {err}");
        }

        var dev = new WinUsbDevice(path, file, winUsbHandle);
        try
        {
            dev.QueryPipes();
            dev.SetTimeout(dev.PipeOut, timeoutMs);
            dev.SetTimeout(dev.PipeIn, timeoutMs);
            dev.Serial = dev.ReadSerial();
            return dev;
        }
        catch
        {
            dev.Dispose();
            throw;
        }
    }

    public static List<(string Path, string? Serial)> ListDevices(uint timeoutMs = 1200)
    {
        var result = new List<(string, string?)>();
        foreach (string path in ListPaths())
        {
            try
            {
                using var dev = Open(path, timeoutMs);
                result.Add((path, dev.Serial));
            }
            catch
            {
                result.Add((path, null));
            }
        }
        return result;
    }

    public static WinUsbDevice FindBySerial(string serial, uint timeoutMs = 3000)
    {
        string target = serial.Trim().ToUpperInvariant();
        string lastError = string.Empty;
        foreach (string path in ListPaths())
        {
            WinUsbDevice? dev = null;
            try
            {
                dev = Open(path, timeoutMs);
                string sn = (dev.Serial ?? string.Empty).Trim().ToUpperInvariant();
                if (sn == target)
                {
                    return dev;
                }
                lastError = $"SN={sn}";
                dev.Dispose();
            }
            catch (Exception ex)
            {
                dev?.Dispose();
                lastError = ex.Message;
            }
        }

        throw new IOException($"WinUSB device with SN={target} not found ({lastError})");
    }

    public static WinUsbDevice FindFirst(uint timeoutMs = 3000)
    {
        string lastError = string.Empty;
        foreach (string path in ListPaths())
        {
            try
            {
                return Open(path, timeoutMs);
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        throw new IOException($"No usable WinUSB display device found ({lastError})");
    }

    private void QueryPipes()
    {
        if (!WinUsb_QueryInterfaceSettings(_winUsbHandle, 0, out var desc))
        {
            int err = Marshal.GetLastWin32Error();
            throw new IOException($"WinUsb_QueryInterfaceSettings failed: WinError {err}");
        }

        if (desc.bInterfaceClass == 0x03)
        {
            throw new IOException("Interface is HID (class 0x03), not the vendor bulk display interface.");
        }

        for (byte i = 0; i < desc.bNumEndpoints; i++)
        {
            if (!WinUsb_QueryPipe(_winUsbHandle, 0, i, out var info))
            {
                continue;
            }

            if (info.PipeType == UsbdPipeTypeBulk)
            {
                if ((info.PipeId & 0x80) != 0)
                {
                    PipeIn = info.PipeId;
                }
                else
                {
                    PipeOut = info.PipeId;
                    MaxPacket = info.MaximumPacketSize == 0 ? (ushort)64 : info.MaximumPacketSize;
                }
            }
        }

        if (PipeOut == 0 || PipeIn == 0)
        {
            throw new IOException($"Bulk endpoints not found (OUT=0x{PipeOut:X2}, IN=0x{PipeIn:X2}).");
        }
    }

    public void SetReadTimeout(uint ms) => SetTimeout(PipeIn, ms);

    public int DrainIn(uint shortTimeoutMs = 60, uint restoreTimeoutMs = 3000, Action<string>? log = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int drained = 0;
        try
        {
            SetTimeout(PipeIn, shortTimeoutMs);
            for (int i = 0; i < 8; i++)
            {
                byte[]? bytes = Read(256);
                if (bytes is null) break;
                drained++;
                string text = Encoding.UTF8.GetString(bytes).Trim('\0', ' ', '\t', '\r', '\n');
                log?.Invoke($"Drained stale USB IN packet #{drained} ({bytes.Length}B): {text}");
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"DrainIn warning: {ex.Message}");
        }
        finally
        {
            try { SetTimeout(PipeIn, restoreTimeoutMs); } catch { }
        }
        return drained;
    }

    private unsafe void SetTimeout(byte pipe, uint ms)
    {
        ValidateTimeout(ms);
        uint value = ms;
        if (!WinUsb_SetPipePolicy(_winUsbHandle, pipe, PIPE_TRANSFER_TIMEOUT, (uint)sizeof(uint), (IntPtr)(&value)))
        {
            int err = Marshal.GetLastWin32Error();
            string mark = IsGoneCode(err) ? GoneMark : string.Empty;
            throw new IOException($"{mark}WinUsb_SetPipePolicy failed (pipe=0x{pipe:X2}, timeoutMs={ms}, WinError {err})");
        }
    }

    private unsafe string? ReadSerial()
    {
        byte* buf = stackalloc byte[0xFF];
        if (!WinUsb_GetDescriptor(_winUsbHandle, UsbStringDescriptorType, SnStringIndex, LangIdEnUs, buf, 0xFF, out uint got)
            || got < 2)
        {
            return null;
        }

        int payloadBytes = (int)got - 2;
        if (payloadBytes <= 0) return null;
        return Encoding.Unicode.GetString(buf + 2, payloadBytes & ~1).Trim('\0', ' ', '\t', '\r', '\n');
    }

    public unsafe int Write(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (data.IsEmpty) return 0;

        fixed (byte* ptr = data)
        {
            if (!WinUsb_WritePipe(_winUsbHandle, PipeOut, ptr, (uint)data.Length, out uint sent, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                if (IsGoneCode(err))
                {
                    throw new IOException($"{GoneMark} Device disconnected (WinUsb_WritePipe WinError {err})");
                }
                throw new IOException($"WinUsb_WritePipe failed: WinError {err}");
            }

            if (sent != (uint)data.Length)
            {
                throw new IOException($"WinUsb_WritePipe short write (pipe=0x{PipeOut:X2}): expected {data.Length}, wrote {sent}");
            }

            return (int)sent;
        }
    }

    public unsafe byte[]? Read(int maxLength)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (maxLength <= 0) return Array.Empty<byte>();

        byte[] buf = new byte[maxLength];
        fixed (byte* ptr = buf)
        {
            if (!WinUsb_ReadPipe(_winUsbHandle, PipeIn, ptr, (uint)maxLength, out uint got, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                if (IsGoneCode(err))
                {
                    throw new IOException($"{GoneMark} Device disconnected (WinUsb_ReadPipe WinError {err})");
                }
                if (err is ERROR_SEM_TIMEOUT or ERROR_OPERATION_ABORTED)
                {
                    return null;
                }
                throw new IOException($"WinUsb_ReadPipe failed: WinError {err}");
            }

            if (got == buf.Length) return buf;
            return buf.AsSpan(0, (int)got).ToArray();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_winUsbHandle != IntPtr.Zero)
        {
            WinUsb_Free(_winUsbHandle);
            _winUsbHandle = IntPtr.Zero;
        }

        if (_fileHandle != IntPtr.Zero && _fileHandle != new IntPtr(-1))
        {
            CloseHandle(_fileHandle);
            _fileHandle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USB_INTERFACE_DESCRIPTOR
    {
        public byte bLength;
        public byte bDescriptorType;
        public byte bInterfaceNumber;
        public byte bAlternateSetting;
        public byte bNumEndpoints;
        public byte bInterfaceClass;
        public byte bInterfaceSubClass;
        public byte bInterfaceProtocol;
        public byte iInterface;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINUSB_PIPE_INFORMATION
    {
        public int PipeType;
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet,
        IntPtr deviceInfoData,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Initialize(IntPtr deviceHandle, out IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Free(IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryInterfaceSettings(
        IntPtr interfaceHandle,
        byte alternateInterfaceNumber,
        out USB_INTERFACE_DESCRIPTOR usbAltInterfaceDescriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryPipe(
        IntPtr interfaceHandle,
        byte alternateInterfaceNumber,
        byte pipeIndex,
        out WINUSB_PIPE_INFORMATION pipeInformation);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_SetPipePolicy(
        IntPtr interfaceHandle,
        byte pipeId,
        uint policyType,
        uint valueLength,
        IntPtr value);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern unsafe bool WinUsb_GetDescriptor(
        IntPtr interfaceHandle,
        byte descriptorType,
        byte index,
        ushort languageId,
        byte* buffer,
        uint bufferLength,
        out uint lengthTransferred);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern unsafe bool WinUsb_WritePipe(
        IntPtr interfaceHandle,
        byte pipeId,
        byte* buffer,
        uint bufferLength,
        out uint lengthTransferred,
        IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern unsafe bool WinUsb_ReadPipe(
        IntPtr interfaceHandle,
        byte pipeId,
        byte* buffer,
        uint bufferLength,
        out uint lengthTransferred,
        IntPtr overlapped);
}
