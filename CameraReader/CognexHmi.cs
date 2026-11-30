using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;

namespace CameraReader;

internal static class CognexHmi
{
    private const string AcquisitionCell = "A0";
    private const string FormulaPrefix = "AcquireImage(";
    private const int ExposureArgument = 2;
    private const int AutoExposureArgument = 3;

    public static async Task SetManualExposureAsync(
        string host, string username, string password, decimal exposureMs, CancellationToken cancellationToken)
    {
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("请输入有效的相机地址和用户名。");
        ValidateExposure(exposureMs);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        CancellationToken token = deadline.Token;
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        int requestId = 0;
        string? session = null;
        bool writeStarted = false;
        try
        {
            var endpoint = new UriBuilder("ws", host, 8087, "WS").Uri;
            await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
            JsonElement info = await CallAsync("get", "system/info", null, token).ConfigureAwait(false);
            if (info.ValueKind != JsonValueKind.Object ||
                !info.TryGetProperty("model", out JsonElement model) || ReadString(model) != "2000-139C" ||
                !info.TryGetProperty("firmwareVersion", out JsonElement firmware) ||
                ReadString(firmware)?.StartsWith("6.02.01", StringComparison.Ordinal) != true)
                throw new IOException("当前相机型号或固件未验证支持此曝光写入方式。");

            JsonElement online = await CallAsync("get", "system/online", null, token).ConfigureAwait(false);
            if (online.ValueKind != JsonValueKind.False)
                throw new IOException("修改曝光需要相机处于离线状态。请先结束作业联机运行。");

            JsonElement editor = await CallAsync("get", "system/editorAttached", null, token).ConfigureAwait(false);
            if (editor.ValueKind != JsonValueKind.False)
                throw new IOException("相机正在由 In-Sight Explorer 等软件编辑。请先断开该编辑连接。");

            session = ReadString(await CallAsync("post", "system/openSession", null, token).ConfigureAwait(false));
            if (session?.StartsWith("hs/~", StringComparison.Ordinal) != true)
                throw new InvalidDataException("相机未返回有效的 HMI 会话。");

            await CallAsync("post", $"{session}/login", new object[] { username, password, false, false }, token)
                .ConfigureAwait(false);
            string original = ReadString(await CallAsync("post", $"{session}/getCellExpression", AcquisitionCell, token)
                .ConfigureAwait(false)) ?? throw new InvalidDataException("无法读取相机现有的采集配置。");
            string requested = WithManualExposure(original, exposureMs);
            if (requested == original)
                return;

            writeStarted = true;
            await CallAsync("post", $"{session}/setCellExpression", new[] { AcquisitionCell, requested }, token)
                .ConfigureAwait(false);
            string? stored = ReadString(await CallAsync("post", $"{session}/getCellExpression", AcquisitionCell, token)
                .ConfigureAwait(false));
            if (stored != requested)
                throw new IOException("曝光写入后，读回的采集配置与请求不一致。请重新读取相机参数。");
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(writeStarted ? "曝光写入后未能在时限内确认，请重新读取相机参数。"
                : "连接相机曝光设置接口超时。", error);
        }
        catch (WebSocketException error)
        {
            throw new IOException(writeStarted ? "曝光写入后连接中断，请重新读取相机参数。"
                : $"无法连接相机 HMI（{host}:8087）。", error);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("相机返回了无法解析的 HMI 响应。", error);
        }
        finally
        {
            if (session is not null && socket.State == WebSocketState.Open)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await CallAsync("post", $"{session}/dispose", null, cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or WebSocketException
                    or OperationCanceledException or JsonException)
                {
                    // The camera also expires sessions when their connection closes.
                }
            }
        }

        async Task<JsonElement> CallAsync(string verb, string path, object? body, CancellationToken callToken)
        {
            int id = ++requestId;
            var request = new Dictionary<string, object> { ["$type"] = verb, ["id"] = id, ["path"] = path };
            if (body is not null)
                request["body"] = body;
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(request).AsMemory(),
                WebSocketMessageType.Text, endOfMessage: true, callToken).ConfigureAwait(false);

            byte[] buffer = new byte[4096];
            while (true)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(), callToken).ConfigureAwait(false);
                    if (part.MessageType != WebSocketMessageType.Text || message.Length + part.Count > 65536)
                        throw new IOException("相机 HMI 连接已关闭或响应格式异常。");
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);

                using var json = JsonDocument.Parse(message.ToArray());
                JsonElement response = json.RootElement;
                if (response.ValueKind != JsonValueKind.Object ||
                    !response.TryGetProperty("id", out JsonElement responseId) ||
                    responseId.ValueKind != JsonValueKind.Number || !responseId.TryGetInt32(out int value) || value != id)
                    continue;

                if (response.TryGetProperty("error", out JsonElement error) &&
                    error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    throw new IOException($"相机拒绝 HMI 操作（{error}）。请检查相机权限与作业状态。");
                return response.TryGetProperty("body", out JsonElement result) ? result.Clone() : default;
            }
        }
    }

    internal static string WithManualExposure(string original, decimal exposureMs)
    {
        ValidateExposure(exposureMs);
        if (!original.StartsWith(FormulaPrefix, StringComparison.Ordinal) || !original.EndsWith(')'))
            throw new InvalidDataException("相机的采集配置格式未识别。");

        // Split only the outer arguments, preserving cell references and quoted names verbatim.
        var arguments = new List<string>();
        int start = FormulaPrefix.Length;
        int depth = 0;
        bool quoted = false;
        for (int index = start; index < original.Length - 1; index++)
        {
            char character = original[index];
            if (quoted && character == '\\')
                index++;
            else if (character == '"')
                quoted = !quoted;
            else if (!quoted && character == '(')
                depth++;
            else if (!quoted && character == ')')
                depth--;
            else if (!quoted && depth == 0 && character == ',')
            {
                arguments.Add(original[start..index]);
                start = index + 1;
            }
        }
        arguments.Add(original[start..^1]);

        if (quoted || depth != 0 || arguments.Count != 44 ||
            !decimal.TryParse(arguments[ExposureArgument], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
            !int.TryParse(arguments[AutoExposureArgument], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw new InvalidDataException("采集配置格式未验证，或曝光由作业中的表达式控制。");

        arguments[ExposureArgument] = exposureMs.ToString("0.000000", CultureInfo.InvariantCulture);
        arguments[AutoExposureArgument] = "0";
        return FormulaPrefix + string.Join(',', arguments) + ")";
    }

    private static string? ReadString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void ValidateExposure(decimal exposureMs)
    {
        if (exposureMs is < 0 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(exposureMs), "曝光时间应在 0 至 1000 ms 之间。");
    }
}
