// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
using System.Runtime.InteropServices;
using System.Windows.Interop;
using AcerToolkit.Lib;

namespace AcerToolkit.WPF.Services;

/// <summary>
/// The laptop's NitroSense key, read the way Acer's agent reads it: keyboard scan code E0 75 with no virtual key (measured
/// on the AN515-57), or a report starting 81 FF on Acer's vendor HID collection (usage page 0x88). Raw input registered for
/// background delivery to a message-only window on the UI thread. Raises <see cref="Pressed"/> once per press.
/// </summary>
public sealed unsafe class NitroSenseKey : IDisposable
{
    private const ushort ScanCode = 0x75;
    private const int WM_INPUT = 0x00FF;
    private const uint RIDEV_INPUTSINK = 0x00000100, RIDEV_REMOVE = 0x00000001;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIM_TYPEKEYBOARD = 1, RIM_TYPEHID = 2;
    private const ushort RI_KEY_BREAK = 1, RI_KEY_E0 = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public nint Device;
        public nint WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawKeyboard
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint input, uint command, byte* data, ref uint size, uint headerSize);

    private HwndSource? _source;
    private bool _keyDown;

    public event Action? Pressed;

    public void Start()
    {
        if (_source is not null)
            return;
        var parameters = new HwndSourceParameters("AcerToolkit.NitroSenseKey") { ParentWindow = new nint(-3), Width = 0, Height = 0 }; // HWND_MESSAGE
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);

        RawInputDevice[] devices =
        [
            new() { UsagePage = 0x01, Usage = 0x06, Flags = RIDEV_INPUTSINK, Target = _source.Handle },
            new() { UsagePage = 0x88, Usage = 0x01, Flags = RIDEV_INPUTSINK, Target = _source.Handle },
        ];
        if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)sizeof(RawInputDevice)))
        {
            Log.Write($"NitroSense key: RegisterRawInputDevices failed ({Marshal.GetLastWin32Error()})");
            Dispose();
            return;
        }
        Log.Write("Listening for the NitroSense key");
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_INPUT)
            OnInput(lParam);
        return 0;
    }

    private void OnInput(nint input)
    {
        uint size = 0;
        var headerSize = (uint)sizeof(RawInputHeader);
        if (GetRawInputData(input, RID_INPUT, null, ref size, headerSize) != 0 || size == 0 || size > 4096)
            return;
        var buffer = stackalloc byte[(int)size];
        if (GetRawInputData(input, RID_INPUT, buffer, ref size, headerSize) != size)
            return;
        var header = (RawInputHeader*)buffer;

        if (header->Type == RIM_TYPEKEYBOARD)
        {
            var key = (RawKeyboard*)(buffer + headerSize);
            if (key->MakeCode != ScanCode || (key->Flags & RI_KEY_E0) == 0)
                return;
            var down = (key->Flags & RI_KEY_BREAK) == 0;
            if (down && !_keyDown)
                Pressed?.Invoke();
            _keyDown = down;
        }
        else if (header->Type == RIM_TYPEHID)
        {
            // RAWHID: dwSizeHid, dwCount, then the reports.
            var hid = buffer + headerSize;
            var reportSize = *(uint*)hid;
            var report = new ReadOnlySpan<byte>(hid + 8, (int)Math.Min(reportSize, size - headerSize - 8));
            if (report.Length >= 3 && report[1] == 0x81 && report[2] == 0xFF)
                Pressed?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_source is null)
            return;
        RawInputDevice[] devices =
        [
            new() { UsagePage = 0x01, Usage = 0x06, Flags = RIDEV_REMOVE },
            new() { UsagePage = 0x88, Usage = 0x01, Flags = RIDEV_REMOVE },
        ];
        RegisterRawInputDevices(devices, (uint)devices.Length, (uint)sizeof(RawInputDevice));
        _source.RemoveHook(WndProc);
        _source.Dispose();
        _source = null;
    }
}
