using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace AcerToolkit.Lib.Hardware;

/// <summary>A 3-byte record of Acer's gaming SMBIOS structure (type 0xAC).</summary>
public readonly record struct AcerSmbiosRecord(byte Id, ushort Value);

/// <summary>Records of the gaming structure that describe hardware (ids as Acer's software reads them). From OpenSense.</summary>
public enum GamingRecord : byte
{
    /// <summary>1, 3 or 4: a keyboard driven by the embedded controller (AN515-57: 4).</summary>
    KeyboardType = 0x08,

    /// <summary>1 single colour, 2 RGB.</summary>
    KeyboardColor = 0x0A,

    /// <summary>1: the firmware shows a custom boot logo from the EFI system partition.</summary>
    CustomBootLogo = 0x0D,

    /// <summary>1: operating-mode controls are supported.</summary>
    OperatingModes = 0x0F,
}

/// <summary>Acer's gaming SMBIOS structure (type 0xAC): the gaming interface version and what the laptop has. Readable without elevation.</summary>
public sealed partial record AcerSmbios(byte? GamingMajor, byte? GamingMinor, IReadOnlyList<AcerSmbiosRecord> GamingRecords)
{
    public static AcerSmbios Empty { get; } = new(null, null, []);

    /// <summary>E.g. 2.83 on the AN515-57 (bytes 02 53).</summary>
    public double? GamingVersion => GamingMajor is { } major && GamingMinor is { } minor ? major + minor / 100.0 : null;

    /// <summary>A record's value; null when the record is missing or reads 0xFF ("not present").</summary>
    public ushort? Gaming(GamingRecord record) =>
        GamingRecords.Where(r => r.Id == (byte)record).Select(r => (ushort?)r.Value).FirstOrDefault() is { } value and not 0xFF ? value : null;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetSystemFirmwareTable(uint provider, uint id, byte* buffer, uint size);

    public static unsafe AcerSmbios Read()
    {
        const uint Rsmb = 0x52534D42; // 'RSMB'
        try
        {
            var size = GetSystemFirmwareTable(Rsmb, 0, null, 0);
            if (size == 0)
                return Empty;
            var buffer = new byte[size];
            fixed (byte* raw = buffer)
            {
                if (GetSystemFirmwareTable(Rsmb, 0, raw, size) != size)
                    return Empty;
            }
            // RawSMBIOSData header: 4 bytes of version info, then the table length.
            var length = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4)), (uint)(buffer.Length - 8));
            return Parse(buffer.AsSpan(8, length));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return Empty;
        }
    }

    internal static AcerSmbios Parse(ReadOnlySpan<byte> table)
    {
        byte? major = null, minor = null;
        var gaming = new List<AcerSmbiosRecord>();
        var offset = 0;
        while (offset + 4 <= table.Length)
        {
            var type = table[offset];
            var formattedLength = table[offset + 1];
            if (formattedLength < 4 || offset + formattedLength > table.Length)
                break;
            var formatted = table.Slice(offset, formattedLength);
            if (type == 0xAC && formatted.Length >= 6)
            {
                major = formatted[4];
                minor = formatted[5];
                for (var i = 6; i + 3 <= formatted.Length; i += 3)
                    gaming.Add(new AcerSmbiosRecord(formatted[i], BinaryPrimitives.ReadUInt16LittleEndian(formatted[(i + 1)..])));
            }
            // Skip the string set, which ends with a double NUL.
            var next = offset + formattedLength;
            while (next + 1 < table.Length && (table[next] != 0 || table[next + 1] != 0))
                next++;
            offset = next + 2;
            if (type == 127) // end of table
                break;
        }
        return new AcerSmbios(major, minor, gaming);
    }
}
