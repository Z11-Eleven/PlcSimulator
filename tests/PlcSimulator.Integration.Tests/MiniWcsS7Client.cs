using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace PlcSimulator.Integration.Tests;

// 独立构造客户端线报文，跨 TCP 验证 COTP、协商、读写及分包；不调用服务端编码器。
internal sealed class MiniWcsS7Client : IDisposable
{
    private readonly TcpClient _tcp = new();
    private ushort _reference;
    public static async Task<MiniWcsS7Client> ConnectAsync(int port)
    {
        var client = new MiniWcsS7Client();
        await client._tcp.ConnectAsync(IPAddress.Loopback, port);
        byte[] cc = await client.ExchangeAsync(Convert.FromHexString("0300001611E00000000100C1020100C2020101C0010A"));
        Assert.Equal(0xD0, cc[5]);
        byte[] setup = await client.JobAsync([0xF0, 0, 0, 1, 0, 1, 3, 0xC0], []);
        Assert.Equal(0, setup[17]);
        Assert.Equal(0, setup[18]);
        return client;
    }

    public async Task<byte[]> ReadAsync(int db, int offset, int length)
    {
        byte[] response = await JobAsync(Parameters(4, db, offset, length), []);
        Assert.Equal(0xFF, response[21]);
        return response[25..];
    }

    public async Task<byte> WriteAsync(int db, int offset, byte[] bytes)
    {
        byte[] data = new byte[4 + bytes.Length];
        data[1] = 4;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), (ushort)(bytes.Length * 8));
        bytes.CopyTo(data, 4);
        return (await JobAsync(Parameters(5, db, offset, bytes.Length), data))[21];
    }

    private static byte[] Parameters(byte function, int db, int offset, int length)
    {
        byte[] p = [function, 1, 0x12, 0x0A, 0x10, 2, 0, 0, 0, 0, 0x84, 0, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(6), (ushort)length);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(8), (ushort)db);
        int bits = offset * 8;
        p[11] = (byte)(bits >> 16);
        p[12] = (byte)(bits >> 8);
        p[13] = (byte)bits;
        return p;
    }

    private Task<byte[]> JobAsync(byte[] parameters, byte[] data)
    {
        byte[] frame = new byte[17 + parameters.Length + data.Length];
        frame[0] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)frame.Length);
        frame[4] = 2; frame[5] = 0xF0; frame[6] = 0x80; frame[7] = 0x32; frame[8] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(11), ++_reference);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(13), (ushort)parameters.Length);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(15), (ushort)data.Length);
        parameters.CopyTo(frame, 17);
        data.CopyTo(frame, 17 + parameters.Length);
        return ExchangeAsync(frame);
    }

    private async Task<byte[]> ExchangeAsync(byte[] request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        NetworkStream stream = _tcp.GetStream();
        // 拆开 TPKT 头，避免服务端误把单次 TCP Read 当成完整报文。
        await stream.WriteAsync(request.AsMemory(0, 2), timeout.Token);
        await stream.WriteAsync(request.AsMemory(2), timeout.Token);
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, timeout.Token);
        byte[] response = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2))];
        header.CopyTo(response, 0);
        await stream.ReadExactlyAsync(response.AsMemory(4), timeout.Token);
        return response;
    }
    public void Dispose() => _tcp.Dispose();
}
