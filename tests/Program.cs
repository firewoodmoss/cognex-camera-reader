using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Diagnostics;
using CameraReader;

if (args is ["--network", var networkHost])
{
    var network = await CognexCamera.ReadNetworkAsync(networkHost, 23, "admin", "", CancellationToken.None);
    Console.WriteLine($"Camera network {network.Current.Address} / {network.Current.Mask}, gateway {network.Current.Gateway}, DHCP {network.Dhcp}");
    return;
}

if (args is ["--acquisition", var acquisitionHost])
{
    var values = await CognexCamera.ReadAcquisitionAsync(acquisitionHost, 23, "admin", "", CancellationToken.None);
    Console.WriteLine(FormattableString.Invariant($"Camera exposure {values.ExposureMs} ms, gain {values.Gain}."));
    return;
}

if (args is ["--camera", var host])
{
    var stopwatch = Stopwatch.StartNew();
    byte[] image = await CognexFtp.ReadFrameAsync(host, 21, "admin", "", CancellationToken.None);
    Console.WriteLine($"FTP {image.Length} bytes in {stopwatch.Elapsed.TotalSeconds:F3} seconds");
    return;
}

if (args is ["--capture-preview", var captureHost])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    byte[] before = await CognexFtp.ReadFrameAsync(captureHost, 21, "admin", "", timeout.Token);
    int exposureMs = (int)Math.Ceiling(await CognexCamera.ReadExposureAsync(captureHost, 23, "admin", "", timeout.Token));
    int frames = 0;
    int changedFrames = 0;
    var stopwatch = Stopwatch.StartNew();
    await LivePreview.RunAsync(token =>
        CognexCamera.CaptureLiveFrameAsync(captureHost, 23, 21, "admin", "", exposureMs, token), (frame, _) =>
    {
        if (!frame.AsSpan().SequenceEqual(before))
            changedFrames++;
        before = frame;
        if (++frames == 25)
            timeout.Cancel();
    }, error => throw error, retry: false, TimeSpan.Zero, TimeSpan.Zero, timeout.Token);
    Require(frames == 25 && changedFrames > 20, "Expected 25 trigger responses and mostly distinct hardware frames.");
    Console.WriteLine($"Real camera: {changedFrames}/{frames} changed frames in {stopwatch.Elapsed.TotalSeconds:F2} seconds ({frames / stopwatch.Elapsed.TotalSeconds:F2} fps).");
    return;
}

if (args is ["--verify-live-freshness", var freshnessHost])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    int exposureMs = (int)Math.Ceiling(await CognexCamera.ReadExposureAsync(freshnessHost, 23, "admin", "", timeout.Token));
    byte[] previous = await CognexFtp.ReadFrameAsync(freshnessHost, 21, "admin", "", timeout.Token);
    for (int index = 0; index < 16; index++)
    {
        byte[] frame = await CognexCamera.CaptureLiveFrameAsync(freshnessHost, 23, 21, "admin", "", exposureMs, timeout.Token);
        byte[] confirmed = await CognexFtp.ReadFrameAsync(freshnessHost, 21, "admin", "", timeout.Token);
        Require(frame.AsSpan().SequenceEqual(confirmed) && !frame.AsSpan().SequenceEqual(previous),
            $"Capture {index + 1} must match the newly triggered camera frame.");
        previous = confirmed;
    }
    Console.WriteLine("PASS: 16/16 fast captures matched the current hardware frame on a second read.");
    return;
}

string settingsFile = Path.Combine(Path.GetTempPath(), $"CameraReader-address-{Guid.NewGuid():N}.txt");
try
{
    var settings = new CameraAddressStore(settingsFile);
    Require(settings.Load() == "192.168.0.40", "A fresh install must use the default camera address.");
    settings.Save(" 169.254.125.56 ");
    Require(new CameraAddressStore(settingsFile).Load() == "169.254.125.56",
        "A later launch must restore the last address.");
    settings.Save("192.168.0.40:23");
    Require(settings.Load() == "169.254.125.56", "Invalid text must not replace the saved address.");
    settings.Save("192.168.0.41");
    Require(settings.Load() == "192.168.0.41", "Closing with another address must update the preference.");
    File.WriteAllText(settingsFile, "ftp://invalid");
    Require(settings.Load() == "192.168.0.40", "An invalid settings file must fall back to the default address.");
}
finally
{
    File.Delete(settingsFile);
}
Console.WriteLine("PASS: camera address persists between launches and rejects invalid settings.");

Require(CameraIpSettings.TryCreate("127.0.0.2", "255.0.0.0", "0.0.0.0", out var newIp), "Valid static settings rejected.");
Require(!CameraIpSettings.TryCreate("192.168.0.255", "255.255.255.0", "", out _), "Broadcast address accepted.");
Require(!CameraIpSettings.TryCreate("192.168.0.41", "255.0.255.0", "", out _), "Noncontiguous mask accepted.");
Require(!CameraIpSettings.TryCreate("192.168.0.41", "255.255.255.0", "192.168.1.1", out _), "Off-subnet gateway accepted.");
Require(!CameraIpSettings.TryCreate("192.168.41", "255.255.255.0", "", out _), "Abbreviated IP accepted.");
await TestNetworkChangeAsync(newIp!, rejectChange: false);
await TestNetworkChangeAsync(newIp!, rejectChange: true);
Console.WriteLine("PASS: validates static IPv4, saves and verifies the new address, and restores the lock on rejection.");

byte[] bmp = new byte[58];
"BM"u8.CopyTo(bmp);
BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), 1);
BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), 1);
BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26), 1);
BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28), 24);
bmp[56] = 255;
string hex = Convert.ToHexString(bmp);
string payload = $"{hex[..80]}\r\n{hex[80..]}\r\nA123\r\n";

bmp[54] = 10;
bmp[55] = 120;
CameraFrame cameraFrame = CameraFrame.FromBmp(bmp);
Require(cameraFrame.GetRgb(2m).SequenceEqual(new byte[] { 255, 240, 20 }),
    "Digital gain must scale RGB, clamp highlights, and convert BMP channel order.");
Require(cameraFrame.GetBmp(2m)[54] == 20 && bmp[54] == 10 && cameraFrame.GetBmp(1m).SequenceEqual(bmp),
    "Digital gain must retain the unmodified capture.");
bmp[54] = 0;
bmp[55] = 0;
Console.WriteLine("PASS: digital gain adjusts the preview and RGB output without modifying the capture.");

foreach (int length in new[] { bmp.Length, hex.Length })
{
    byte[] frame = await ReadFromFakeCameraAsync($"1\r\n{length.ToString(CultureInfo.InvariantCulture)}\r\n{payload}");
    Require(frame.SequenceEqual(bmp), "RB must preserve every BMP byte.");
}
Console.WriteLine("PASS: RB accepts BMP byte counts and hex character counts.");

await ExpectFailureAsync<EndOfStreamException>($"1\r\n{hex.Length}\r\n{hex[..80]}\r\n", "图像");
await ExpectFailureAsync<InvalidDataException>($"1\r\n{hex.Length + 2}\r\n{payload}", "长度");
await ExpectFailureAsync<InvalidDataException>($"1\r\n{hex.Length}\r\n{payload.Replace("A123", "ZZZZ")}", "校验");
await ExpectFailureAsync<IOException>("-6\r\n", "完全访问");
Console.WriteLine("PASS: RB rejects truncated, inconsistent, and unauthorized responses.");

await WithFakeFtpAsync(bmp, async port =>
{
    byte[] frame = await CognexFtp.ReadFrameAsync("127.0.0.1", port, "operator", "", CancellationToken.None);
    Require(frame.SequenceEqual(bmp), "FTP must preserve every BMP byte.");
});
await WithFakeFtpAsync(bmp[..^1], async port =>
{
    try
    {
        await CognexFtp.ReadFrameAsync("127.0.0.1", port, "operator", "", CancellationToken.None);
        throw new Exception("FTP must reject a truncated BMP.");
    }
    catch (InvalidDataException)
    {
    }
});
Console.WriteLine("PASS: FTP reads a binary BMP and rejects truncated images.");

await ExpectTriggerAsync([("GO", "0"), ("SO1", "-5"), ("MT", "0")], [], "离线");
await ExpectTriggerAsync([("GO", "0"), ("SO1", "-5"), ("MT", "1")], [], null);
await ExpectTriggerAsync([("GO", "0"), ("MT", "1")], [], null, allowTemporaryOnline: false);
await ExpectTriggerAsync([("GO", "0"), ("MT", "0")], [], "离线", allowTemporaryOnline: false);
await ExpectTriggerAsync([("GO", "1"), ("SW8", "-2")], [], "触发");
await ExpectTriggerAsync([("GO", "1"), ("SW8", "1")], [], null);
await ExpectTriggerAsync([("GO", "0"), ("SO1", "1"), ("SW8", "1")], [("SO0", "1"), ("GO", "0")], null);
await ExpectTriggerAsync([("GO", "0"), ("SO1", "1"), ("SW8", "-2")], [("SO0", "1"), ("GO", "0")], "触发");
await ExpectTriggerAsync([("GO", "0"), ("SO1", null)], [("SO0", "1"), ("GO", "0")], "断开");
await ExpectTriggerAsync([("GO", "1"), ("SW8", "1")], [("SO0", "1"), ("GO", "0")], null, offlineAfterCapture: true);
await ExpectTriggerAsync([("GO", "0"), ("SO1", "1"), ("SW8", "1")], [("SO0", "-2")], "无法确认已恢复离线");
Console.WriteLine("PASS: SW8 preserves online state, and MT handles offline acquisition.");

await WithFakeFtpAsync(bmp, async ftpPort =>
{
    await ExpectNativeAsync([("GO", "0"), ("MT", "1")], [], null, async (port, token) =>
    {
        byte[] frame = await CognexCamera.CaptureLiveFrameAsync("127.0.0.1", port, ftpPort, "operator", "", 1, token);
        Require(frame.AsSpan().SequenceEqual(bmp), "Fast capture must trigger the camera and read the original BMP.");
    });
});

await ExpectNativeAsync(
    [("EV GetExposure(A0)", "1\r\n25\r\n<Float>0.253846</Float>"),
     ("EV GetGain(A0)", "1\r\n18\r\n<Float>0</Float>")], [], null, async (port, token) =>
    {
        var values = await CognexCamera.ReadAcquisitionAsync("127.0.0.1", port, "operator", "", token);
        Require(values == (0.253846m, 0m), "Acquisition readout must preserve the hardware values.");
    });
await ExpectNativeAsync([("EV GetExposure(A0)", "-2")], [], "曝光", async (port, token) =>
{
    await CognexCamera.ReadAcquisitionAsync("127.0.0.1", port, "operator", "", token);
});
Console.WriteLine("PASS: acquisition readout parses the hardware values and reports rejected requests.");

const string originalFormula = "AcquireImage(0,1,0.250000,1,1000,50,0,0,480,640,0,480,0,70,0,0,0,0,0,0,0,\"cam,1\",\"\",0,0,80,100,320,440,0,0,0,0,480,640,1,40,0,0,0,1,0,0,1)";
string changedFormula = CognexHmi.WithManualExposure(originalFormula, 0.5m);
Require(changedFormula == originalFormula.Replace("0.250000,1,1000", "0.500000,0,1000", StringComparison.Ordinal),
    "Only exposure and auto-exposure mode may change, even when another argument contains a comma.");
try
{
    CognexHmi.WithManualExposure(originalFormula.Replace("0.250000", "B2"), 0.5m);
    throw new Exception("A linked exposure parameter must not be overwritten.");
}
catch (InvalidDataException)
{
}
Console.WriteLine("PASS: exposure update preserves all unrelated acquisition settings.");

using (var preview = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
{
    var events = new List<string>();
    int reads = 0;
    await LivePreview.RunAsync(async token =>
    {
        await Task.Delay(5, token);
        return ++reads switch
        {
            1 => [1],
            2 => throw new IOException("temporary error"),
            3 => [1],
            4 => [2],
            _ => throw new Exception("Reads continued after cancellation.")
        };
    }, (frame, changed) =>
    {
        events.Add($"{frame[0]}:{changed}");
        if (frame[0] == 2)
            preview.Cancel();
    }, error => events.Add(error.Message), retry: true, TimeSpan.Zero, TimeSpan.Zero, preview.Token);
    Require(events.SequenceEqual(["1:True", "temporary error", "1:False", "2:True"]),
        "Preview must retry, report repeated frames, display changes and stop on cancellation.");
}

int failedReads = 0;
await LivePreview.RunAsync(_ =>
{
    failedReads++;
    return Task.FromException<byte[]>(new IOException("trigger failed"));
}, (_, _) => throw new Exception("Failed acquisition must not display a frame."), _ => { },
    retry: false, TimeSpan.Zero, TimeSpan.Zero, CancellationToken.None);
Require(failedReads == 1, "Active preview must stop after an acquisition error.");
Console.WriteLine("PASS: live preview refreshes sequentially, recovers from read failures and stops safely.");

static async Task WithFakeFtpAsync(byte[] payload, Func<int, Task> read)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    CancellationToken token = deadline.Token;
    using var control = new TcpListener(IPAddress.Loopback, 0);
    using var data = new TcpListener(IPAddress.Loopback, 0);
    control.Start();
    data.Start();
    int dataPort = ((IPEndPoint)data.LocalEndpoint).Port;
    await Task.WhenAll(read(((IPEndPoint)control.LocalEndpoint).Port), ServeAsync());

    async Task ServeAsync()
    {
        using TcpClient client = await control.AcceptTcpClientAsync(token);
        using NetworkStream stream = client.GetStream();
        using var input = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        using var output = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };
        await output.WriteLineAsync("220 Cognex test FTP");
        while (await input.ReadLineAsync(token) is string command)
        {
            string response = command switch
            {
                "USER operator" => "331 Password required",
                "PASS" or "PASS " => "230 Logged in",
                "OPTS utf8 on" => "200 OK",
                "PWD" => "257 \"/\"",
                "TYPE I" => "200 Binary",
                "PASV" => $"227 Entering Passive Mode (127,0,0,1,{dataPort / 256},{dataPort % 256})",
                "QUIT" => "221 Goodbye",
                _ => ""
            };
            if (response.Length != 0)
            {
                await output.WriteLineAsync(response);
                if (command == "QUIT")
                    return;
                continue;
            }

            Require(command is "RETR image.bmp" or "RETR /image.bmp", $"Unexpected FTP command {command}.");
            await output.WriteLineAsync("150 Opening binary data connection");
            using (TcpClient transfer = await data.AcceptTcpClientAsync(token))
                await transfer.GetStream().WriteAsync(payload, token);
            await output.WriteLineAsync("226 Transfer complete");
        }
    }
}

static Task ExpectTriggerAsync(
    (string Command, string? Reply)[] captureCommands,
    (string Command, string? Reply)[] cleanupCommands,
    string? errorText,
    bool offlineAfterCapture = false, bool allowTemporaryOnline = true) =>
    ExpectNativeAsync(captureCommands, cleanupCommands, errorText, (port, token) =>
        CognexCamera.TriggerAsync("127.0.0.1", port, "operator", "", token, offlineAfterCapture, allowTemporaryOnline));

static async Task ExpectNativeAsync(
    (string Command, string? Reply)[] captureCommands,
    (string Command, string? Reply)[] cleanupCommands,
    string? errorText,
    Func<int, CancellationToken, Task> run)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    Task server = ServeAllAsync();
    try
    {
        await run(((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
        Require(errorText is null, "Native Mode operation should have failed.");
    }
    catch (IOException error) when (errorText is not null && error.Message.Contains(errorText))
    {
    }
    finally
    {
        await server;
        Require(!listener.Pending(), "Unexpected additional Native Mode connection.");
    }

    async Task ServeAllAsync()
    {
        await ServeAsync(captureCommands);
        if (cleanupCommands.Length > 0)
            await ServeAsync(cleanupCommands);
    }

    async Task ServeAsync((string Command, string? Reply)[] commands)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(timeout.Token);
        using NetworkStream stream = client.GetStream();
        using var input = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        using var output = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };
        await output.WriteAsync("User: ");
        Require(await input.ReadLineAsync(timeout.Token) == "operator", "SW8 must authenticate.");
        await output.WriteAsync("Password: ");
        Require(await input.ReadLineAsync(timeout.Token) == "", "SW8 must send the empty password.");
        await output.WriteLineAsync("User Logged In");
        foreach ((string command, string? reply) in commands)
        {
            Require(await input.ReadLineAsync(timeout.Token) == command, $"Expected Native Mode command {command}.");
            if (reply is null)
                return;
            await output.WriteLineAsync(reply);
        }
        Require(await input.ReadLineAsync(timeout.Token) is null, "Unexpected additional Native Mode command.");
    }
}

static async Task<byte[]> ReadFromFakeCameraAsync(string reply)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    Task server = ServeAsync();
    try
    {
        return await CognexCamera.ReadFrameAsync("127.0.0.1", port, "operator", "", timeout.Token);
    }
    finally
    {
        await server;
    }

    async Task ServeAsync()
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(timeout.Token);
        using NetworkStream stream = client.GetStream();
        using var input = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        await stream.WriteAsync("Welcome to In-Sight(tm)  2000-139C Session 0\r\nUs"u8.ToArray(), timeout.Token);
        await stream.WriteAsync("er: "u8.ToArray(), timeout.Token);
        Require(await input.ReadLineAsync(timeout.Token) == "operator", "Username must follow the prompt.");
        await stream.WriteAsync("Password: "u8.ToArray(), timeout.Token);
        Require(await input.ReadLineAsync(timeout.Token) == "", "An empty password must send a line terminator.");
        await stream.WriteAsync("User Logged In\r\n"u8.ToArray(), timeout.Token);
        Require(await input.ReadLineAsync(timeout.Token) == "RB", "The client must only request RB.");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), timeout.Token);
    }
}

static async Task ExpectFailureAsync<T>(string response, string messagePart) where T : Exception
{
    try
    {
        await ReadFromFakeCameraAsync(response);
    }
    catch (T error) when (error.Message.Contains(messagePart, StringComparison.Ordinal))
    {
        return;
    }
    throw new Exception($"Expected {typeof(T).Name} mentioning {messagePart}.");
}

static async Task TestNetworkChangeAsync(CameraIpSettings settings, bool rejectChange)
{
    const string Identity = "1\r\nSerial Number: TEST-01\r\nApplication Version: 6.02.01\r\n"
        + "Monitor Version: 4.06\r\nMAC Address: 00-d0-24-84-61-0c\r\nDate of Build: test\r\n";
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    using var original = new TcpListener(IPAddress.Loopback, 0);
    original.Start();
    int port = ((IPEndPoint)original.LocalEndpoint).Port;
    using var updated = new TcpListener(settings.Address, port);
    updated.Start();
    Task server = ServeAsync();
    try
    {
        await CognexCamera.SetStaticIpAsync("127.0.0.1", port, "admin", "", settings, timeout.Token);
        Require(!rejectChange, "A rejected write must fail.");
    }
    catch (IOException error) when (rejectChange && error.Message.Contains("EV SetNetwork -2"))
    {
    }
    finally
    {
        await server;
    }

    async Task ServeAsync()
    {
        await using (var camera = await LoginAsync(original))
        {
            await camera.ExchangeAsync("EV GetNetwork", Network("127.0.0.1", "127.0.0.1"));
            await camera.ExchangeAsync("GI", Identity);
            await camera.ExchangeAsync("GL", "1\r\n");
            await camera.ExchangeAsync("SL0", "1\r\n");
            await camera.ExchangeAsync(
                "EV SetNetwork(0,\"insight\",\"127.0.0.2\",\"255.0.0.0\",\"0.0.0.0\",\"127.0.0.53\",\"example.test\")",
                rejectChange ? "-2\r\n" : Xml("<Result>1</Result>\r\n"));
            if (!rejectChange)
            {
                await camera.ExchangeAsync("EV GetNetwork", Network("127.0.0.1", "127.0.0.2"));
                await camera.ExchangeAsync("SL1", "1\r\n");
                await camera.ExchangeAsync("TS", "1\r\n");
                await camera.ExchangeAsync("RT", "");
            }
        }

        if (rejectChange)
        {
            await using var camera = await LoginAsync(original);
            await camera.ExchangeAsync("SL1", "1\r\n");
            return;
        }

        await using var reconnected = await LoginAsync(updated);
        await reconnected.ExchangeAsync("GI", Identity);
        await reconnected.ExchangeAsync("EV GetNetwork", Network("127.0.0.2", "127.0.0.2"));
        await reconnected.ExchangeAsync("GL", "1\r\n");
    }

    async Task<NativeTestSession> LoginAsync(TcpListener listener)
    {
        TcpClient client = await listener.AcceptTcpClientAsync(timeout.Token);
        var camera = new NativeTestSession(client, timeout.Token);
        await camera.ReplyAsync("User:");
        await camera.ExchangeAsync("admin", "Password:");
        await camera.ExchangeAsync("", "User Logged In\r\n");
        return camera;
    }

    static string Xml(string payload) => $"1\r\n{payload.Length}\r\n{payload}";
    static string Network(string current, string stored) =>
        Xml($"<Network><UseDHCP>0</UseDHCP><HostName>insight</HostName>{Fields("Current", current)}{Fields("Static", stored)}</Network>\r\n");
    static string Fields(string tag, string address) => $"<{tag}><IPAddress>{address}</IPAddress><SubnetMask>255.0.0.0</SubnetMask>"
        + $"<DefaultGateway>0.0.0.0</DefaultGateway><DNSServer>127.0.0.53</DNSServer><DomainName>example.test</DomainName></{tag}>";
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

sealed class NativeTestSession(TcpClient client, CancellationToken token) : IAsyncDisposable
{
    private readonly StreamReader reader = new(client.GetStream(), Encoding.ASCII, leaveOpen: true);

    public async Task ExchangeAsync(string expected, string reply)
    {
        string? received = await reader.ReadLineAsync(token);
        if (received != expected)
            throw new InvalidOperationException($"Expected '{expected}', received '{received}'.");
        await ReplyAsync(reply);
    }

    public ValueTask ReplyAsync(string reply) => client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(reply), token);

    public ValueTask DisposeAsync()
    {
        reader.Dispose();
        client.Dispose();
        return ValueTask.CompletedTask;
    }
}
