using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Xml;
using System.Xml.Linq;

namespace CameraReader;

internal sealed class CameraIpSettings
{
    private CameraIpSettings(IPAddress address, IPAddress mask, IPAddress gateway)
    {
        Address = address;
        Mask = mask;
        Gateway = gateway;
    }

    public IPAddress Address { get; }
    public IPAddress Mask { get; }
    public IPAddress Gateway { get; }

    public static bool TryCreate(string address, string mask, string gateway, out CameraIpSettings? settings)
    {
        settings = null;
        if (!TryParseIPv4(address, out var ip) || !TryParseIPv4(mask, out var netmask) ||
            !TryParseIPv4(string.IsNullOrWhiteSpace(gateway) ? "0.0.0.0" : gateway, out var router))
            return false;

        uint ipBits = Bits(ip), maskBits = Bits(netmask), gatewayBits = Bits(router);
        uint hostBits = ~maskBits;
        if (maskBits == 0 || hostBits < 3 || (hostBits & (hostBits + 1)) != 0 ||
            ipBits >> 24 is 0 or >= 224 || (ipBits & hostBits) == 0 || (ipBits & hostBits) == hostBits)
            return false;
        if (gatewayBits != 0 && (gatewayBits == ipBits || (gatewayBits & maskBits) != (ipBits & maskBits) ||
            (gatewayBits & hostBits) == 0 || (gatewayBits & hostBits) == hostBits))
            return false;

        settings = new CameraIpSettings(ip, netmask, router);
        return true;
    }

    private static uint Bits(IPAddress ip) => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());

    private static bool TryParseIPv4(string input, out IPAddress address)
    {
        address = IPAddress.None;
        string[] parts = input.Trim().Split('.');
        if (parts.Length != 4)
            return false;
        var bytes = new byte[4];
        for (int index = 0; index < bytes.Length; index++)
        {
            if (parts[index].Length is < 1 or > 3 ||
                !byte.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[index]))
                return false;
        }
        address = new IPAddress(bytes);
        return true;
    }
}

internal sealed record CameraNetwork(bool Dhcp, string HostName, CameraNetworkFields Current, CameraNetworkFields Static);

internal sealed record CameraNetworkFields(string Address, string Mask, string Gateway, string Dns, string Domain)
{
    public bool Matches(CameraIpSettings settings) =>
        Address == settings.Address.ToString() && Mask == settings.Mask.ToString() && Gateway == settings.Gateway.ToString();
}

internal static partial class CognexCamera
{
    public static Task<CameraNetwork> ReadNetworkAsync(string host, int port, string username, string password,
        CancellationToken cancellationToken) =>
        RunAsync(host, port, username, password, "读取相机网络设置", TimeSpan.FromSeconds(5),
            ReadNetworkAsync, cancellationToken);

    public static async Task SetStaticIpAsync(string host, int port, string username, string password,
        CameraIpSettings settings, CancellationToken cancellationToken)
    {
        string newHost = settings.Address.ToString();
        bool restoreLock = false;
        bool saved = false;
        bool staged = false;
        string serial;
        try
        {
            serial = await RunAsync(host, port, username, password, "写入相机网络设置", TimeSpan.FromSeconds(15),
                async (stream, reader, token) =>
                {
                    CameraNetwork network = await ReadNetworkAsync(stream, reader, token);
                    string identity = await ReadCameraSerialAsync(stream, reader, token);
                    bool locked = await ReadIpLockAsync(stream, reader, token);
                    if (!network.Dhcp && network.Current.Matches(settings) && network.Static.Matches(settings) && locked)
                        return identity;

                    string command = $"EV SetNetwork(0,{QuoteNetworkField(network.HostName)},\"{settings.Address}\","
                        + $"\"{settings.Mask}\",\"{settings.Gateway}\",{QuoteNetworkField(network.Static.Dns)},"
                        + $"{QuoteNetworkField(network.Static.Domain)})";

                    if (locked)
                    {
                        // If the reply is lost, the unlock may have succeeded.
                        restoreLock = true;
                        await RequireNetworkCommandAsync(stream, reader, "SL0", token);
                    }
                    staged = true;
                    await ReadNetworkPayloadAsync(stream, reader, command, "EV SetNetwork", token);
                    CameraNetwork updated = await ReadNetworkAsync(stream, reader, token);
                    if (updated.Dhcp || !updated.Static.Matches(settings))
                        throw new IOException("相机读回的静态网络参数与输入不一致。");
                    await RequireNetworkCommandAsync(stream, reader, "SL1", token);
                    restoreLock = false;
                    await RequireNetworkCommandAsync(stream, reader, "TS", token);
                    saved = true;

                    if (!updated.Current.Matches(settings))
                    {
                        await SendLineAsync(stream, "RT", token);
                        using var restartReply = CancellationTokenSource.CreateLinkedTokenSource(token);
                        restartReply.CancelAfter(TimeSpan.FromSeconds(2));
                        try
                        {
                            string? response = await reader.ReadLineAsync(restartReply.Token);
                            if (response?.Trim().StartsWith('-') == true)
                                throw new IOException($"相机拒绝重启（RT {response.Trim()}）。");
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        {
                            // A successful reset need not send a status. Verify at the new IP below.
                        }
                        catch (IOException error) when (error.InnerException is SocketException
                            { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted })
                        {
                            // Reboot can reset the TCP connection before the status arrives.
                        }
                    }
                    return identity;
                }, cancellationToken);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or OperationCanceledException)
        {
            if (restoreLock)
            {
                try
                {
                    await RunAsync(host, port, username, password, "恢复相机 IP 锁", TimeSpan.FromSeconds(5),
                        async (stream, reader, token) =>
                        {
                            await RequireNetworkCommandAsync(stream, reader, "SL1", token);
                            return true;
                        }, CancellationToken.None);
                }
                catch (Exception lockError) when (lockError is IOException or TimeoutException)
                {
                    throw new IOException($"相机设定中断，未能恢复原有 IP 锁。{error.Message} {lockError.Message}", error);
                }
            }
            if (saved)
                throw new IOException($"已保存 {newHost}，重启未确认。请重启相机后用新 IP 连接。{error.Message}", error);
            if (staged)
                throw new IOException($"未确认相机已保存 {newHost}。请检查当前地址和网络设置。{error.Message}", error);
            throw;
        }

        if (!saved)
            return;

        using var reconnect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reconnect.CancelAfter(TimeSpan.FromSeconds(45));
        string reason = "等待相机启动。";
        try
        {
            while (true)
            {
                try
                {
                    var result = await RunAsync(newHost, port, username, password, "验证新 IP", TimeSpan.FromSeconds(3),
                        async (stream, reader, token) =>
                        {
                            string connectedSerial = await ReadCameraSerialAsync(stream, reader, token);
                            if (connectedSerial != serial)
                                return (SameCamera: false, Verified: false);
                            CameraNetwork network = await ReadNetworkAsync(stream, reader, token);
                            bool locked = await ReadIpLockAsync(stream, reader, token);
                            return (SameCamera: true, Verified: locked && !network.Dhcp &&
                                network.Current.Matches(settings) && network.Static.Matches(settings));
                        }, reconnect.Token);
                    if (!result.SameCamera)
                        throw new InvalidOperationException($"已保存 {newHost}，但新地址连接到了其他相机。请检查 IP 冲突。");
                    if (result.Verified)
                        return;
                    reason = "设备返回的当前 IP、静态配置或 IP 锁未通过校验。";
                }
                catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException)
                {
                    reason = error.Message;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), reconnect.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"相机已保存 {newHost}，但尚未从新地址验证。请检查网段或重启后用新 IP 连接。{reason}");
        }
    }

    private static async Task<CameraNetwork> ReadNetworkAsync(NetworkStream stream, StreamReader reader, CancellationToken token)
    {
        string payload = await ReadNetworkPayloadAsync(stream, reader, "EV GetNetwork", "EV GetNetwork", token);
        try
        {
            XElement root = XElement.Parse(payload);
            string dhcp = Field(root, "UseDHCP");
            if (root.Name != "Network" || dhcp is not ("0" or "1"))
                throw new InvalidDataException("相机网络响应格式无效。");
            return new CameraNetwork(dhcp == "1", Field(root, "HostName"), ParseFields(root.Element("Current")),
                ParseFields(root.Element("Static")));
        }
        catch (XmlException error)
        {
            throw new InvalidDataException("相机网络响应无法解析。", error);
        }

        static string Field(XElement? parent, string name) =>
            parent?.Element(name)?.Value ?? throw new InvalidDataException($"相机网络响应缺少 {name}。");
        static CameraNetworkFields ParseFields(XElement? node) =>
            new(Field(node, "IPAddress"), Field(node, "SubnetMask"), Field(node, "DefaultGateway"),
                Field(node, "DNSServer"), Field(node, "DomainName"));
    }

    private static async Task<string> ReadNetworkPayloadAsync(NetworkStream stream, StreamReader reader, string command,
        string label, CancellationToken token)
    {
        string status = await SendCommandAsync(stream, reader, command, label, token);
        if (status != "1")
            throw NetworkCommandError(label, status);
        string size = await ReadLineAsync(reader, "读取网络响应长度", token);
        if (!int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out int length) || length is < 1 or > 4096)
            throw new InvalidDataException("相机返回的网络响应长度无效。");
        char[] payload = new char[length];
        if (await reader.ReadBlockAsync(payload.AsMemory(), token) != length)
            throw new EndOfStreamException("相机网络响应不完整。");
        return new string(payload);
    }

    private static async Task<string> ReadCameraSerialAsync(NetworkStream stream, StreamReader reader, CancellationToken token)
    {
        await RequireNetworkCommandAsync(stream, reader, "GI", token);
        const string serialLabel = "Serial Number:";
        string line = await ReadNonEmptyLineAsync(reader, "读取相机序列号", token);
        if (!line.StartsWith(serialLabel, StringComparison.OrdinalIgnoreCase) || line.Length <= serialLabel.Length)
            throw new InvalidDataException("相机未返回序列号。");
        string serial = line[serialLabel.Length..].Trim();
        // Consume the rest of the GI response before the next command.
        for (int i = 0; i < 8; i++)
        {
            line = await ReadNonEmptyLineAsync(reader, "读取相机信息", token);
            if (line.StartsWith("Date of Build:", StringComparison.OrdinalIgnoreCase))
                return serial;
        }
        throw new InvalidDataException("相机信息响应不完整。");
    }

    private static async Task<bool> ReadIpLockAsync(NetworkStream stream, StreamReader reader, CancellationToken token)
    {
        string status = await SendCommandAsync(stream, reader, "GL", "读取 IP 锁", token);
        return status switch { "0" => false, "1" => true, _ => throw NetworkCommandError("GL", status) };
    }

    private static async Task RequireNetworkCommandAsync(NetworkStream stream, StreamReader reader, string command, CancellationToken token)
    {
        string status = await SendCommandAsync(stream, reader, command, command, token);
        if (status != "1")
            throw NetworkCommandError(command, status);
    }

    private static IOException NetworkCommandError(string command, string status) =>
        new(status == "-6" ? $"相机账户需要完全访问权限（{command} {status}）。" : $"相机命令失败（{command} {status}）。");

    private static string QuoteNetworkField(string value)
    {
        if (value.Any(character => !IsPrintableAscii(character) || character is '"' or '\\'))
            throw new InvalidDataException("相机现有的主机名、DNS 或域名包含无法写回的字符。");
        return $"\"{value}\"";
    }
}
