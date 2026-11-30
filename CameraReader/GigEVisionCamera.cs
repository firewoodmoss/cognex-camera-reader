using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CameraReader;

internal sealed class GigEVisionCamera : IDisposable
{
    private const int ControlPort = 3956;
    private const int Controller = 0x0a00;
    private const int DestinationPort = 0x0d00;
    private const int DestinationIp = 0x0d18;
    private const int XmlAddress = 0x10000;
    private const int HeaderSize = 8;
    private const int IpUdpHeaderSize = 28;
    private readonly UdpClient control;
    private readonly UdpClient stream;
    private readonly IPAddress localIp;
    private readonly byte[] memory;
    private readonly int width;
    private readonly int height;
    private readonly object state = new();
    private int pendingTriggers;
    private ushort frameId;
    private long lastControllerMessage;

    public GigEVisionCamera(IPAddress localIp, IPAddress mask, CameraFrame format)
    {
        this.localIp = localIp;
        width = format.Width;
        height = format.Height;
        byte[] xml = Encoding.UTF8.GetBytes(GigEFeatures.Describe());
        memory = new byte[XmlAddress + xml.Length + 4];
        xml.CopyTo(memory, XmlAddress);
        Store(0, 0x00010001);
        Store(4, 0x80000000);
        Store(8, 0x0257);
        Store(12, 0x43520001);
        Store(0x10, 4);
        Store(0x14, 4);
        localIp.GetAddressBytes().CopyTo(memory, 0x24);
        mask.GetAddressBytes().CopyTo(memory, 0x34);
        WriteText(0x48, "CameraReader");
        WriteText(0x68, "Cognex GigE Bridge");
        WriteText(0x88, "1.0");
        WriteText(0xa8, "CameraReader virtual GigE Vision device");
        WriteText(0xd8, "CR2000139C");
        WriteText(0xe8, "CameraReader");
        WriteText(0x200, $"Local:CameraReader.xml;{XmlAddress:X};{xml.Length:X}");
        Store(0x600, 1);
        Store(0x904, 1);
        Store(0x938, 5000);
        Store(0x940, 1_000_000);
        Store(GigEFeatures.PacketSize, 1500);
        Store(GigEFeatures.Width, (uint)width);
        Store(GigEFeatures.Height, (uint)height);
        Store(GigEFeatures.PixelFormat, GigEFeatures.Rgb8);
        Store(GigEFeatures.PayloadSize, (uint)(width * height * 3));
        control = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            control.Client.ExclusiveAddressUse = true;
            control.Client.Bind(new IPEndPoint(IPAddress.Any, ControlPort));
            stream = new UdpClient(new IPEndPoint(localIp, 0));
            stream.Client.SendBufferSize = 1 << 20;
            Store(0x0d1c, (uint)((IPEndPoint)stream.Client.LocalEndPoint!).Port);
        }
        catch
        {
            control.Dispose();
            throw;
        }
    }

    public async Task RunAsync(Func<CancellationToken, Task<byte[]>> captureRgb, Action<Exception> report,
        CancellationToken token, Action? frameSent = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task controlTask = ReceiveCommandsAsync(lifetime.Token);
        Task streamTask = StreamFramesAsync(captureRgb, report, frameSent, lifetime.Token);
        await Task.WhenAny(controlTask, streamTask).ConfigureAwait(false);
        lifetime.Cancel();
        try
        {
            await Task.WhenAll(controlTask, streamTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task ReceiveCommandsAsync(CancellationToken token)
    {
        while (true)
        {
            UdpReceiveResult request = await control.ReceiveAsync(token).ConfigureAwait(false);
            if (!request.RemoteEndPoint.Address.Equals(localIp))
                continue;
            byte[]? response = HandleCommand(request.Buffer);
            if (response is not null)
                await control.SendAsync(response, request.RemoteEndPoint, token).ConfigureAwait(false);
        }
    }

    private byte[]? HandleCommand(byte[] request)
    {
        if (request.Length < HeaderSize || request[0] != 0x42 || Read16(request, 4) != request.Length - HeaderSize)
            return null;
        int command = Read16(request, 2);
        int id = Read16(request, 6);
        ReadOnlySpan<byte> body = request.AsSpan(HeaderSize);
        lock (state)
        {
            if (command == 2 && body.Length == 0)
                return Reply(command, id, memory.AsSpan(0, 248));

            if (Load(Controller) != 0)
                lastControllerMessage = Stopwatch.GetTimestamp();

            if (command == 0x80 && body.Length > 0 && body.Length % 4 == 0)
            {
                byte[] values = new byte[body.Length];
                for (int index = 0; index < body.Length; index += 4)
                {
                    uint address = Read32(body, index);
                    uint value = address <= memory.Length - 4 ? Load((int)address) : 0;
                    Write32(values, index, value);
                }
                return Reply(command, id, values);
            }

            if (command == 0x82 && body.Length > 0 && body.Length % 8 == 0)
            {
                for (int index = 0; index < body.Length; index += 8)
                    if (!WriteRegister(Read32(body, index), Read32(body, index + 4)))
                        return Reply(command, id, [], status: 0x8004);
                byte[] count = new byte[4];
                Write32(count, 0, (uint)(body.Length / 8));
                return Reply(command, id, count);
            }

            if (command == 0x84 && body.Length == 8)
            {
                uint address = Read32(body, 0);
                int length = Read16(body, 6);
                if (length > 4096 || address + (ulong)length > (ulong)memory.Length)
                    return Reply(command, id, [], status: 0x8003);
                byte[] data = new byte[4 + length];
                Write32(data, 0, address);
                memory.AsSpan((int)address, length).CopyTo(data.AsSpan(4));
                return Reply(command, id, data);
            }
            return Reply(command, id, [], status: 0x8001);
        }
    }

    private bool WriteRegister(uint address, uint value)
    {
        switch (address)
        {
            case Controller:
                Store(Controller, value & 3);
                lastControllerMessage = Stopwatch.GetTimestamp();
                if (value == 0)
                {
                    Store(GigEFeatures.Acquisition, 0);
                    pendingTriggers = 0;
                }
                return true;
            case GigEFeatures.TriggerSoftware:
                if (Load(GigEFeatures.Acquisition) == 0 || pendingTriggers >= 8)
                    return false;
                pendingTriggers++;
                return true;
            case GigEFeatures.Acquisition:
                pendingTriggers = 0;
                break;
            case GigEFeatures.PacketSize:
                value &= 0x7fffffff;
                if ((value & 0xffff) is < 576 or > 9000)
                    return false;
                break;
            case DestinationPort:
            case DestinationIp:
            case GigEFeatures.TriggerMode:
            case 0x938:
            case 0x944:
            case 0x0d08:
                break;
            default:
                return false;
        }
        if (Load(Controller) == 0)
            return false;
        Store((int)address, value);
        return true;
    }

    private async Task StreamFramesAsync(
        Func<CancellationToken, Task<byte[]>> captureRgb, Action<Exception> report, Action? frameSent,
        CancellationToken token)
    {
        while (true)
        {
            IPEndPoint? destination = null;
            int packetSize = 0;
            lock (state)
            {
                if (Load(Controller) != 0 &&
                    Stopwatch.GetElapsedTime(lastControllerMessage) > TimeSpan.FromMilliseconds(Math.Clamp(Load(0x938), 1000u, 60000u)))
                    WriteRegister(Controller, 0);

                uint port = Load(DestinationPort) & 0xffff;
                if (port != 0 && Load(Controller) != 0 && Load(GigEFeatures.Acquisition) != 0 &&
                    (Load(GigEFeatures.TriggerMode) == 0 || pendingTriggers > 0) &&
                    memory.AsSpan(DestinationIp, 4).SequenceEqual(localIp.GetAddressBytes()))
                {
                    destination = new IPEndPoint(localIp, (int)port);
                    packetSize = (int)(Load(GigEFeatures.PacketSize) & 0xffff);
                    if (pendingTriggers > 0)
                        pendingTriggers--;
                }
            }

            if (destination is null)
            {
                await Task.Delay(25, token).ConfigureAwait(false);
                continue;
            }

            try
            {
                byte[] rgb = await captureRgb(token).ConfigureAwait(false);
                if (rgb.Length != width * height * 3)
                    throw new InvalidDataException("相机分辨率已变化，请重新发布虚拟相机。");
                lock (state)
                {
                    if (Load(Controller) == 0 || Load(GigEFeatures.Acquisition) == 0 ||
                        (Load(DestinationPort) & 0xffff) != destination.Port)
                        continue;
                }
                await SendFrameAsync(rgb, destination, packetSize, token).ConfigureAwait(false);
                frameSent?.Invoke();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException
                or SocketException or ArgumentException or UnauthorizedAccessException)
            {
                report(error);
                await Task.Delay(500, token).ConfigureAwait(false);
            }
        }
    }

    private async Task SendFrameAsync(byte[] rgb, IPEndPoint destination, int packetSize, CancellationToken token)
    {
        if (++frameId == 0)
            frameId = 1;
        byte[] leader = new byte[44];
        WriteStreamHeader(leader, 1, 0);
        Write16(leader, 10, 1);
        BinaryPrimitives.WriteUInt64BigEndian(leader.AsSpan(12), (ulong)(Stopwatch.GetElapsedTime(0).Ticks / 10));
        Write32(leader, 20, GigEFeatures.Rgb8);
        Write32(leader, 24, (uint)width);
        Write32(leader, 28, (uint)height);
        await stream.SendAsync(leader, destination, token).ConfigureAwait(false);

        byte[] packet = new byte[packetSize - IpUdpHeaderSize];
        int payloadSize = packet.Length - HeaderSize;
        int number = 1;
        for (int offset = 0; offset < rgb.Length; offset += payloadSize)
        {
            int count = Math.Min(payloadSize, rgb.Length - offset);
            WriteStreamHeader(packet, 3, number++);
            rgb.AsSpan(offset, count).CopyTo(packet.AsSpan(HeaderSize));
            await stream.SendAsync(packet.AsMemory(0, HeaderSize + count), destination, token).ConfigureAwait(false);
        }

        byte[] trailer = new byte[16];
        WriteStreamHeader(trailer, 2, number);
        Write32(trailer, 8, 1);
        Write32(trailer, 12, (uint)height);
        await stream.SendAsync(trailer, destination, token).ConfigureAwait(false);
    }

    private void WriteStreamHeader(byte[] packet, int type, int number)
    {
        Write16(packet, 2, frameId);
        Write32(packet, 4, (uint)((type << 24) | number));
    }

    private static byte[] Reply(int command, int id, ReadOnlySpan<byte> body, int status = 0)
    {
        byte[] response = new byte[HeaderSize + body.Length];
        Write16(response, 0, status);
        Write16(response, 2, command + 1);
        Write16(response, 4, body.Length);
        Write16(response, 6, id);
        body.CopyTo(response.AsSpan(HeaderSize));
        return response;
    }

    private void WriteText(int address, string text) => Encoding.ASCII.GetBytes(text).CopyTo(memory, address);
    private uint Load(int address) => Read32(memory, address);
    private void Store(int address, uint value) => Write32(memory, address, value);
    private static int Read16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
    private static uint Read32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
    private static void Write16(Span<byte> data, int offset, int value) => BinaryPrimitives.WriteUInt16BigEndian(data[offset..], (ushort)value);
    private static void Write32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(data[offset..], value);

    public void Dispose()
    {
        stream.Dispose();
        control.Dispose();
    }
}
