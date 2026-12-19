using System.Runtime.InteropServices;
using Hn.Printing.Capabilities;
using Hn.Printing.Win32;

namespace Hn.Printing.Tests;

public class PrinterProbeDevModeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Probe_duplex_copies_full_devmode_including_driver_extra_private_bytes(bool driverAcceptsDuplex)
    {
        var headerSize = Marshal.SizeOf<DevModeW>();
        var totalSize = headerSize + 80;
        var callbackDefaultBytes = new byte[totalSize];
        var inputPrivateBytesAtMerge = Array.Empty<byte>();

        int FakeDocumentProperties(IntPtr hwnd, IntPtr hPrinter, string? printer, IntPtr output, IntPtr input, uint mode)
        {
            if (mode == 0)
            {
                return totalSize;
            }

            if (mode == DevModeConstants.DM_OUT_BUFFER && input == IntPtr.Zero)
            {
                var defaults = DevModeW.Create();
                defaults.dmDriverExtra = 80;
                defaults.dmDuplex = DevModeConstants.DMDUP_SIMPLEX;
                defaults.dmFields = DevModeConstants.DM_DUPLEX;
                Marshal.StructureToPtr(defaults, output, false);
                for (var i = headerSize; i < totalSize; i++)
                {
                    var value = (byte)(0xA0 + (i - headerSize) % 17);
                    Marshal.WriteByte(output, i, value);
                    callbackDefaultBytes[i] = value;
                }

                return 1;
            }

            if (mode == (DevModeConstants.DM_IN_BUFFER | DevModeConstants.DM_OUT_BUFFER) && input != IntPtr.Zero && output != IntPtr.Zero)
            {
                inputPrivateBytesAtMerge = new byte[totalSize - headerSize];
                Marshal.Copy(IntPtr.Add(input, headerSize), inputPrivateBytesAtMerge, 0, inputPrivateBytesAtMerge.Length);
                // 模拟驱动校验合并：先完整拷贝输入（含私有区），再决定 Duplex 回读值。
                var bytes = new byte[totalSize];
                Marshal.Copy(input, bytes, 0, bytes.Length);
                Marshal.Copy(bytes, 0, output, bytes.Length);
                var written = Marshal.PtrToStructure<DevModeW>(output);
                if (!driverAcceptsDuplex)
                {
                    written.dmDuplex = DevModeConstants.DMDUP_SIMPLEX;
                    Marshal.StructureToPtr(written, output, false);
                }

                for (var i = 0; i < (totalSize - headerSize) / 4; i++)
                {
                    // 私有区仍应是驱动默认值，不能出现 0 或随机垃圾。
                    var value = Marshal.ReadByte(output, headerSize + i * 4);
                    if (value != callbackDefaultBytes[headerSize + i * 4])
                    {
                        return -99;
                    }
                }

                return 1;
            }

            return -1;
        }

        var accepted = WinPrinterProbe.TryProbeDevModeDuplex((IntPtr)0x1234, "Fake Queue", out var error, FakeDocumentProperties);

        Assert.Null(error);
        Assert.Equal(driverAcceptsDuplex, accepted);
        Assert.Equal(headerSize + 80, callbackDefaultBytes.Length);
        Assert.Equal(callbackDefaultBytes[headerSize..], inputPrivateBytesAtMerge);
        Assert.Equal(80, inputPrivateBytesAtMerge.Length);
        Assert.Contains(inputPrivateBytesAtMerge, b => b != 0 && b != 0xFF);
    }
}
