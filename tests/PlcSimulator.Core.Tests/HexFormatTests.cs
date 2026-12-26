namespace PlcSimulator.Core.Tests;

public class HexFormatTests
{
    [Fact]
    public void FormatDump_EmptyBytes_ReturnsEmptyString()
    {
        Assert.Equal(string.Empty, HexFormat.FormatDump([]));
    }

    [Fact]
    public void FormatDump_Exact16Bytes_FormatsOffsetHexAndAsciiWithDotsForNonPrintable()
    {
        byte[] data =
        [
            0x00, 0x01, 0x1F, 0x20, (byte)'A', (byte)'B', (byte)'C', (byte)'1',
            (byte)'2', (byte)'3', 0x7E, 0x7F, 0x80, 0xFE, 0xFF, (byte)'Z',
        ];

        string dump = HexFormat.FormatDump(data);
        Assert.Equal(
            "0000: 00 01 1F 20 41 42 43 31 32 33 7E 7F 80 FE FF 5A  | ... ABC123~....Z",
            dump);
    }

    [Fact]
    public void FormatDump_UnalignedLastLine_PadsHexSectionSoPipeAlignsVertically()
    {
        byte[] data = new byte[20];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(0x41 + i);
        }

        string[] lines = HexFormat.FormatDump(data).Split(Environment.NewLine);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("0000: ", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("0010: ", lines[1], StringComparison.Ordinal);
        Assert.Equal(lines[0].IndexOf('|'), lines[1].IndexOf('|'));
        Assert.EndsWith("| QRST", lines[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    public void FormatDump_NonPositiveBytesPerLine_Throws(int width)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => HexFormat.FormatDump([0x01], width));
    }
}
