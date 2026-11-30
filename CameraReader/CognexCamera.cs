using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CameraReader;

internal static partial class CognexCamera
{
    private const int MaxBmpBytes = 16 * 1024 * 1024;
    public const int DefaultManualFrameDelayMs = 50;

    public static Task<decimal> ReadExposureAsync(
        string host, int port, string username, string password, CancellationToken cancellationToken) =>
        RunAsync(host, port, username, password, "读取曝光", TimeSpan.FromSeconds(5),
            (stream, reader, token) => ReadAcquisitionValueAsync(stream, reader, "EV GetExposure(A0)", "曝光", token),
            cancellationToken);

    public static async Task<byte[]> CaptureLiveFrameAsync(string host, int nativePort, int ftpPort,
        string username, string password, int exposureMs, CancellationToken token)
    {
        // MT can acknowledge before image.bmp is replaced. Retain settling time in addition to exposure.
        int manualWait = exposureMs < 0 ? DefaultManualFrameDelayMs : 25 + exposureMs;
        await TriggerAsync(host, nativePort, username, password, token, allowTemporaryOnline: false,
            manualFrameDelayMs: manualWait).ConfigureAwait(false);
        return await CognexFtp.ReadFrameAsync(host, ftpPort, username, password, token).ConfigureAwait(false);
    }

    public static Task<(decimal ExposureMs, decimal Gain)> ReadAcquisitionAsync(
        string host, int port, string username, string password, CancellationToken cancellationToken) =>
        RunAsync(host, port, username, password, "读取采集参数", TimeSpan.FromSeconds(5), async (stream, reader, token) =>
        {
            decimal exposure = await ReadAcquisitionValueAsync(stream, reader, "EV GetExposure(A0)", "曝光", token);
            decimal gain = await ReadAcquisitionValueAsync(stream, reader, "EV GetGain(A0)", "增益", token);
            return (exposure, gain);
        }, cancellationToken);

    private static async Task<decimal> ReadAcquisitionValueAsync(
        NetworkStream stream, StreamReader reader, string command, string label, CancellationToken token)
    {
        string status = await SendCommandAsync(stream, reader, command, $"读取{label}", token);
        if (status != "1")
            throw new IOException($"相机无法读取{label}（EV {status}）。");

        string size = await ReadLineAsync(reader, $"读取{label}响应长度", token);
        if (!int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out int length)
            || length is < 1 or > 512)
            throw new InvalidDataException($"相机返回的{label}响应长度无效。");

        char[] payload = new char[length];
        if (await reader.ReadBlockAsync(payload.AsMemory(), token) != length)
            throw new EndOfStreamException($"相机返回的{label}响应不完整。");
        try
        {
            XElement value = XElement.Parse(new string(payload));
            if (value.Name == "Float" && !value.HasElements &&
                decimal.TryParse(value.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal result))
                return result;
        }
        catch (XmlException error)
        {
            throw new InvalidDataException($"相机返回的{label}响应无法解析。", error);
        }
        throw new InvalidDataException($"相机返回的{label}读数无效。");
    }

    public static Task<byte[]> ReadFrameAsync(
        string host, int port, string username, string password, CancellationToken cancellationToken) =>
        RunAsync(host, port, username, password, "读取图像", TimeSpan.FromSeconds(90), async (stream, reader, token) =>
        {
            await SendLineAsync(stream, "RB", token);
            return await ReadBmpAsync(reader, token);
        }, cancellationToken);

    public static async Task TriggerAsync(string host, int port, string username, string password,
        CancellationToken cancellationToken, bool offlineAfterCapture = false, bool allowTemporaryOnline = true,
        int manualFrameDelayMs = DefaultManualFrameDelayMs)
    {
        bool restoreOffline = false;
        Exception? captureError = null;
        try
        {
            await RunAsync(host, port, username, password, "联机拍照", TimeSpan.FromSeconds(10), async (stream, reader, token) =>
            {
                string online = await SendCommandAsync(stream, reader, "GO", "查询在线状态", token);
                if (online is not ("0" or "1"))
                    throw new IOException($"相机返回了未知的在线状态 {online}。");

                if (online == "0")
                {
                    if (!allowTemporaryOnline)
                    {
                        await TriggerManualAsync(stream, reader, manualFrameDelayMs, token);
                        return true;
                    }
                    token.ThrowIfCancellationRequested();
                    // If the reply is lost, SO1 may still have switched the sensor online.
                    restoreOffline = true;
                    string result = await SendCommandAsync(stream, reader, "SO1", "等待相机联机", token);
                    if (result != "1")
                    {
                        restoreOffline = false;
                        if (result == "-5")
                        {
                            await TriggerManualAsync(stream, reader, manualFrameDelayMs, token);
                            return true;
                        }
                        throw new IOException(result switch
                        {
                            "-6" => "联机需要有完全访问（Full Access）权限的相机账户。",
                            _ => $"相机联机失败（SO1 {result}）。"
                        });
                    }
                }

                string status = await SendCommandAsync(stream, reader, "SW8", "等待拍照完成", token);
                if (status != "1")
                    throw new IOException(status switch
                    {
                        "-2" => "相机未完成触发。请检查相机是否在线，以及作业是否允许 Native Mode 软件触发。",
                        "-6" => "软件触发需要有完全访问（Full Access）权限的相机账户。",
                        _ => $"相机返回 SW8 状态 {status}，触发失败。"
                    });

                restoreOffline |= offlineAfterCapture;
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            captureError = error;
            throw;
        }
        finally
        {
            if (restoreOffline)
            {
                try
                {
                    // A fresh connection avoids consuming a delayed SW8 reply as an SO0 reply.
                    await RestoreOfflineAsync(host, port, username, password).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or TimeoutException)
                {
                    string prefix = captureError is null ? "已拍照。" : $"{captureError.Message} ";
                    throw new IOException($"{prefix}无法确认已恢复离线，请在 In-Sight Explorer 检查。{error.Message}",
                        captureError is null ? error : new AggregateException(captureError, error));
                }
            }
        }
    }

    private static async Task TriggerManualAsync(NetworkStream stream, StreamReader reader, int frameDelayMs, CancellationToken token)
    {
        string status = await SendCommandAsync(stream, reader, "MT", "等待离线手动触发", token);
        if (status != "1")
            throw new IOException($"相机离线，手动触发未执行（MT {status}）。请核对权限或联机后重试。");

        // The 2000-139C can acknowledge MT before its FTP image is updated.
        await Task.Delay(frameDelayMs, token);
    }

    private static Task RestoreOfflineAsync(string host, int port, string username, string password) =>
        RunAsync(host, port, username, password, "恢复离线", TimeSpan.FromSeconds(5), async (stream, reader, token) =>
        {
            string result = await SendCommandAsync(stream, reader, "SO0", "恢复离线", token);
            if (result != "1")
                throw new IOException($"相机返回 SO0 状态 {result}。");
            string online = await SendCommandAsync(stream, reader, "GO", "确认离线状态", token);
            if (online != "0")
                throw new IOException($"相机返回 GO 状态 {online}。");
            return true;
        }, CancellationToken.None);

    private static async Task<T> RunAsync<T>(string host, int port, string username, string password,
        string operationName, TimeSpan timeout, Func<NetworkStream, StreamReader, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
            throw new ArgumentException("请输入有效的相机地址和端口。");
        if (string.IsNullOrWhiteSpace(username) || !username.All(IsPrintableAscii) || !password.All(IsPrintableAscii))
            throw new ArgumentException("请输入有效的用户名。用户名和密码须使用可打印的 ASCII 字符。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        CancellationToken token = deadline.Token;
        using var client = new TcpClient { NoDelay = true };
        string stage = "连接相机";
        try
        {
            await client.ConnectAsync(host, port, token).ConfigureAwait(false);
            using NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);

            stage = "登录相机";
            await ReadPromptAsync(reader, "User:", token);
            await SendLineAsync(stream, username, token);
            await ReadPromptAsync(reader, "Password:", token);
            await SendLineAsync(stream, password, token);
            string login = await ReadNonEmptyLineAsync(reader, stage, token);
            if (!login.Equals("User Logged In", StringComparison.OrdinalIgnoreCase))
                throw new IOException("相机登录失败，请核对用户名和密码。");

            stage = operationName;
            return await operation(stream, reader, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"相机在{stage}时超时，请检查网络连接后重试。");
        }
        catch (SocketException error)
        {
            throw new IOException($"无法连接相机 {host}:{port}（{error.SocketErrorCode}）。", error);
        }
    }

    private static async Task<byte[]> ReadBmpAsync(StreamReader reader, CancellationToken token)
    {
        string status = await ReadNonEmptyLineAsync(reader, "读取 RB 状态", token);
        if (status != "1")
        {
            throw new IOException(status switch
            {
                "0" => "相机不识别 RB 取图命令。",
                "-4" => "相机内存不足，无法返回图像。",
                "-6" => "RB 取图需要有完全访问（Full Access）权限的相机账户。",
                _ => $"相机返回 RB 状态 {status}，读取图像失败。"
            });
        }

        string length = await ReadLineAsync(reader, "读取图像长度", token);
        if (!int.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out int declaredLength)
            || declaredLength is < 54 or > MaxBmpBytes * 2)
            throw new InvalidDataException("相机返回的图像长度无效。");

        byte[] firstLine = DecodeHex(await ReadLineAsync(reader, "读取图像头", token));
        if (firstLine.Length < 6 || !firstLine.AsSpan(0, 2).SequenceEqual("BM"u8))
            throw new InvalidDataException("相机返回的图像缺少有效的 BMP 文件头。");

        int bmpLength = BinaryPrimitives.ReadInt32LittleEndian(firstLine.AsSpan(2));
        // Cognex documents a byte count. The 2000-139C returns the number of hex characters.
        if (bmpLength is < 54 or > MaxBmpBytes
            || (declaredLength != bmpLength && declaredLength != bmpLength * 2))
            throw new InvalidDataException("RB 响应长度与 BMP 文件头不一致。");

        byte[] bmp = new byte[bmpLength];
        byte[] chunk = firstLine;
        int offset = 0;
        while (true)
        {
            if (chunk.Length > bmp.Length - offset)
                throw new InvalidDataException("收到的图像数据超出 BMP 文件头声明的长度。");

            chunk.CopyTo(bmp, offset);
            offset += chunk.Length;
            if (offset == bmp.Length)
                break;

            chunk = DecodeHex(await ReadLineAsync(reader, "读取图像数据", token));
        }

        string checksum = await ReadLineAsync(reader, "读取图像校验字段", token);
        if (checksum.Length != 4 || !checksum.All(Uri.IsHexDigit))
            throw new InvalidDataException("RB 响应缺少有效的校验字段。");
        return bmp;
    }

    private static byte[] DecodeHex(string line)
    {
        if (line.Length is 0 or > 80 || (line.Length & 1) != 0)
            throw new InvalidDataException("RB 返回了长度异常的十六进制图像数据。");
        try
        {
            return Convert.FromHexString(line);
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("RB 返回了无效的十六进制图像数据。", error);
        }
    }

    private static async Task ReadPromptAsync(StreamReader reader, string prompt, CancellationToken token)
    {
        char[] character = new char[1];
        var received = new StringBuilder();
        while (received.Length < 1024 && await reader.ReadAsync(character.AsMemory(), token) == 1)
        {
            received.Append(character[0]);
            if (character[0] == ':' && received.ToString().EndsWith(prompt, StringComparison.OrdinalIgnoreCase))
                return;
        }
        throw new IOException($"相机登录时未收到 {prompt} 提示。");
    }

    private static async Task<string> ReadLineAsync(StreamReader reader, string stage, CancellationToken token)
    {
        string? line = await reader.ReadLineAsync(token);
        return line?.Trim() ?? throw new EndOfStreamException($"相机在{stage}时提前断开。");
    }

    private static async Task<string> ReadNonEmptyLineAsync(
        StreamReader reader, string stage, CancellationToken token)
    {
        string line;
        do
        {
            line = await ReadLineAsync(reader, stage, token);
        } while (line.Length == 0);
        return line;
    }

    private static ValueTask SendLineAsync(NetworkStream stream, string line, CancellationToken token) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), token);

    private static async Task<string> SendCommandAsync(
        NetworkStream stream, StreamReader reader, string command, string stage, CancellationToken token)
    {
        await SendLineAsync(stream, command, token);
        return await ReadNonEmptyLineAsync(reader, stage, token);
    }

    private static bool IsPrintableAscii(char character) => character is >= ' ' and <= '~';
}
