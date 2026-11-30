using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CameraReader;

internal sealed class ReaderWindow : Form
{
    private readonly TextBox address = new() { Width = 125 };
    private readonly CameraAddressStore addressStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CameraReader", "camera-ip.txt"));
    private string savedAddress;
    private readonly Button setIp = new() { Text = "设定相机 IP", AutoSize = true };
    private readonly NumericUpDown ftpPort = new() { Minimum = 1, Maximum = 65535, Value = 21, Width = 62 };
    private readonly NumericUpDown nativePort = new() { Minimum = 1, Maximum = 65535, Value = 23, Width = 62 };
    private readonly TextBox username = new() { Text = "admin", Width = 90 };
    private readonly TextBox password = new() { UseSystemPasswordChar = true, Width = 100 };
    private readonly CheckBox useRb = new() { Text = "RB 兼容", AutoSize = true, Margin = new Padding(6, 5, 3, 0) };
    private readonly CheckBox offlineAfterCapture = new() { Text = "拍照后离线", AutoSize = true, Margin = new Padding(6, 5, 3, 0) };
    private readonly Button read = new() { Text = "读取当前画面", AutoSize = true };
    private readonly Button capture = new() { Text = "拍照并读取", AutoSize = true };
    private readonly Button fullScreen = new() { Text = "全屏预览 (F11)", AutoSize = true };
    private readonly Button live = new() { Text = "开始实时拍摄", AutoSize = true };
    private readonly CheckBox followCamera = new() { Text = "跟随相机采集", AutoSize = true, Margin = new Padding(6, 5, 3, 0) };
    private readonly Button readAcquisition = new() { Text = "读取采集参数", AutoSize = true };
    private readonly NumericUpDown exposure = new()
    {
        Minimum = 0, Maximum = 1000, DecimalPlaces = 3, Value = 0.250m, Increment = 0.050m, Width = 80
    };
    private readonly Button applyExposure = new() { Text = "应用手动曝光", AutoSize = true };
    private readonly NumericUpDown gain = new()
    {
        Minimum = 0.25m, Maximum = 8, DecimalPlaces = 2, Value = 1, Increment = 0.10m, Width = 65
    };
    private readonly TextBox bridgeAddress = new() { Width = 120 };
    private readonly Button publishCamera = new() { Text = "发布虚拟相机", AutoSize = true };
    private readonly Label acquisitionStatus = new() { AutoSize = true, Margin = new Padding(6, 6, 3, 0) };
    private readonly PictureBox preview = new()
    {
        Dock = DockStyle.Fill,
        SizeMode = PictureBoxSizeMode.Zoom,
        BackColor = Color.FromArgb(29, 32, 37),
        Margin = new Padding(0, 10, 0, 8),
        AccessibleName = "相机画面"
    };
    private readonly Label status = new() { Text = "就绪", AutoSize = true };
    private readonly FlowLayoutPanel controls = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly FlowLayoutPanel actions = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly FlowLayoutPanel acquisition = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly TableLayoutPanel layout;
    private readonly Control[] previewToolbars;
    private readonly CancellationTokenSource closing = new();
    private readonly SemaphoreSlim cameraOperations = new(1, 1);
    private CancellationTokenSource? liveSession;
    private CancellationTokenSource? bridgeSession;
    private int exposureDelayMs = -1;
    private int gainHundredths = 100;
    private bool applyingExposure;
    private byte[]? lastBmp;
    private string? lastFrame;
    private bool takingPhoto;
    private bool settingNetwork;
    private bool closeAfterRead;
    private bool fullScreenPreview;
    private Rectangle windowedBounds;
    private FormWindowState windowedState;

    public ReaderWindow(bool publishOnStartup = false)
    {
        savedAddress = addressStore.Load();
        address.Text = savedAddress;
        Text = "康耐视相机画面读取";
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1020, 680);
        MinimumSize = new Size(680, 430);
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Maximized;

        AddField("相机地址", address);
        controls.Controls.Add(setIp);
        AddField("FTP 端口", ftpPort);
        AddField("触发/RB 端口", nativePort);
        AddField("用户名", username);
        AddField("密码", password);
        controls.Controls.Add(useRb);
        actions.Controls.Add(live);
        actions.Controls.Add(followCamera);
        actions.Controls.Add(read);
        actions.Controls.Add(capture);
        actions.Controls.Add(offlineAfterCapture);
        actions.Controls.Add(fullScreen);
        exposure.AccessibleName = "曝光设定（ms）";
        acquisition.Controls.Add(new Label
            { Text = exposure.AccessibleName, AutoSize = true, Margin = new Padding(3, 6, 2, 0) });
        acquisition.Controls.Add(exposure);
        acquisition.Controls.Add(applyExposure);
        acquisition.Controls.Add(readAcquisition);
        gain.AccessibleName = "数字增益（倍）";
        acquisition.Controls.Add(new Label
            { Text = gain.AccessibleName, AutoSize = true, Margin = new Padding(6, 6, 2, 0) });
        acquisition.Controls.Add(gain);
        acquisition.Controls.Add(acquisitionStatus);

        var bridgeControls = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        bridgeAddress.AccessibleName = "虚拟相机发布 IP";
        bridgeAddress.Text = DefaultBridgeAddress();
        bridgeControls.Controls.Add(new Label
            { Text = bridgeAddress.AccessibleName, AutoSize = true, Margin = new Padding(3, 6, 2, 0) });
        bridgeControls.Controls.Add(bridgeAddress);
        bridgeControls.Controls.Add(publishCamera);

        previewToolbars = [controls, actions, acquisition, bridgeControls];
        layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 1,
            RowCount = 6
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(controls, 0, 0);
        layout.Controls.Add(actions, 0, 1);
        layout.Controls.Add(acquisition, 0, 2);
        layout.Controls.Add(bridgeControls, 0, 3);
        layout.Controls.Add(preview, 0, 4);
        layout.Controls.Add(status, 0, 5);
        Controls.Add(layout);

        read.Click += ReadFrame;
        capture.Click += ReadFrame;
        setIp.Click += SetCameraIp;
        readAcquisition.Click += ReadAcquisition;
        applyExposure.Click += ApplyExposure;
        address.TextChanged += (_, _) => Volatile.Write(ref exposureDelayMs, -1);
        fullScreen.Click += (_, _) => ToggleFullScreen();
        preview.DoubleClick += (_, _) => ToggleFullScreen();
        publishCamera.Click += ToggleBridge;
        gain.ValueChanged += (_, _) =>
        {
            Volatile.Write(ref gainHundredths, (int)(gain.Value * 100));
            if (lastBmp is not null)
                RenderPreview(lastBmp);
        };
        live.Click += ToggleLivePreview;
        followCamera.CheckedChanged += (_, _) => UpdateLiveButton();
        if (publishOnStartup)
            Shown += ToggleBridge;
        else
            Shown += ReadFrame;
    }

    private async void SetCameraIp(object? sender, EventArgs e)
    {
        settingNetwork = true;
        SetBusy(true, allowStop: false);
        string previousStatus = status.Text;
        string host = address.Text.Trim();
        int port = (int)nativePort.Value;
        string user = username.Text.Trim();
        string secret = password.Text;
        CancellationToken token = closing.Token;
        try
        {
            status.Text = "正在读取相机网络设置…";
            await cameraOperations.WaitAsync(token);
            try
            {
                CameraNetwork network = await CognexCamera.ReadNetworkAsync(host, port, user, secret, token);
                using var dialog = new CameraIpDialog(network, LocalAddresses().Select(entry => entry.Address));
                if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Settings is not { } settings)
                {
                    status.Text = previousStatus;
                    return;
                }

                status.Text = $"正在保存 {settings.Address} 并验证连接，请稍候…";
                await CognexCamera.SetStaticIpAsync(host, port, user, secret, settings, token);
                address.Text = settings.Address.ToString();
                status.Text = $"相机固定 IP {address.Text} 已确认，IP 锁已启用。";
                try
                {
                    addressStore.Save(address.Text);
                    savedAddress = address.Text;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    status.Text += " CameraReader 无法写入本机地址记录。";
                }
            }
            finally
            {
                cameraOperations.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException
            or ArgumentException or InvalidOperationException or NetworkInformationException)
        {
            if (!IsDisposed)
                status.Text = error.Message;
        }
        finally
        {
            settingNetwork = false;
            if (!IsDisposed)
            {
                SetBusy(false, allowStop: false);
                readAcquisition.Enabled = true;
            }
        }
    }

    private async void ReadAcquisition(object? sender, EventArgs e)
    {
        readAcquisition.Enabled = false;
        acquisitionStatus.Text = "正在读取相机参数…";
        CancellationToken token = closing.Token;
        try
        {
            string host = address.Text.Trim();
            int port = (int)nativePort.Value;
            string user = username.Text.Trim();
            string secret = password.Text;
            await cameraOperations.WaitAsync(token);
            try
            {
                var (exposureMs, gain) = await CognexCamera.ReadAcquisitionAsync(host, port, user, secret, token);
                if (!IsDisposed)
                    acquisitionStatus.Text = $"实拍曝光 {exposureMs:0.######} ms　增益 {gain:0.######}";
            }
            finally
            {
                cameraOperations.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or ArgumentException)
        {
            if (!IsDisposed)
                acquisitionStatus.Text = error.Message;
        }
        finally
        {
            if (!IsDisposed)
                readAcquisition.Enabled = !settingNetwork;
        }
    }

    private async void ApplyExposure(object? sender, EventArgs e)
    {
        applyingExposure = true;
        SetBusy(true, allowStop: liveSession is not null && !liveSession.IsCancellationRequested);
        acquisitionStatus.Text = "正在应用手动曝光…";
        string host = address.Text.Trim();
        string user = username.Text.Trim();
        string secret = password.Text;
        int commandPort = (int)nativePort.Value;
        int imagePort = (int)ftpPort.Value;
        decimal requested = exposure.Value;
        bool applied = false;
        CancellationToken token = closing.Token;
        try
        {
            await cameraOperations.WaitAsync(token);
            try
            {
                await CognexHmi.SetManualExposureAsync(host, user, secret, requested, token);
                applied = true;
                Volatile.Write(ref exposureDelayMs, (int)Math.Ceiling(requested));
                await CognexCamera.TriggerAsync(host, commandPort, user, secret, token, allowTemporaryOnline: false);
                await Task.Delay(TimeSpan.FromMilliseconds((double)requested + 100), token);
                var (actual, gain) = await CognexCamera.ReadAcquisitionAsync(host, commandPort, user, secret, token);
                Volatile.Write(ref exposureDelayMs, (int)Math.Ceiling(Math.Max(requested, actual)));
                if (!IsDisposed)
                    acquisitionStatus.Text = $"设定 {requested:0.000} ms　实拍 {actual:0.######} ms　增益 {gain:0.######}";

                if (liveSession is null)
                {
                    byte[] bmp = await CognexFtp.ReadFrameAsync(host, imagePort, user, secret, token);
                    if (!IsDisposed)
                    {
                        DisplayFrame(bmp, "FTP");
                        status.Text = $"已拍照　{lastFrame}";
                    }
                }
            }
            finally
            {
                cameraOperations.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException
            or ArgumentException or UnauthorizedAccessException)
        {
            if (!IsDisposed)
                acquisitionStatus.Text = applied ? $"曝光已写入，验证或取图失败。{error.Message}" : error.Message;
        }
        finally
        {
            applyingExposure = false;
            if (!IsDisposed)
                SetBusy(liveSession is not null || bridgeSession is not null,
                    allowStop: liveSession is { IsCancellationRequested: false });
        }
    }

    private async void ToggleBridge(object? sender, EventArgs e)
    {
        if (bridgeSession is not null)
        {
            publishCamera.Enabled = false;
            bridgeSession.Cancel();
            return;
        }

        if (!IPAddress.TryParse(bridgeAddress.Text.Trim(), out IPAddress? ip) ||
            ip.AddressFamily != AddressFamily.InterNetwork ||
            LocalAddresses().FirstOrDefault(entry => entry.Address.Equals(ip)) is not { } adapter)
        {
            status.Text = "请输入本机已启用网卡的 IPv4 地址。";
            return;
        }

        using var session = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        bridgeSession = session;
        SetBusy(true, allowStop: false);
        publishCamera.Text = "停止发布";
        status.Text = "正在读取相机分辨率…";
        string host = address.Text.Trim();
        string user = username.Text.Trim();
        string secret = password.Text;
        int imagePort = (int)ftpPort.Value;
        int triggerPort = (int)nativePort.Value;
        int count = 0;
        bool firstCapture = true;
        try
        {
            byte[] initial = await CognexFtp.ReadFrameAsync(host, imagePort, user, secret, session.Token);
            CameraFrame format = CameraFrame.FromBmp(initial);
            using var bridge = new GigEVisionCamera(adapter.Address, adapter.IPv4Mask, format);
            status.Text = $"已发布 CameraReader（{ip}），等待 VisionMaster 连接。";
            IProgress<byte[]> progress = new Progress<byte[]>(bmp =>
            {
                if (session.IsCancellationRequested || IsDisposed)
                    return;
                DisplayFrame(bmp, "GigE Vision");
                status.Text = $"虚拟相机已发送 {++count} 帧　{lastFrame}";
            });
            IProgress<Exception> errors = new Progress<Exception>(error =>
            {
                if (!session.IsCancellationRequested && !IsDisposed)
                    status.Text = $"虚拟相机取图失败。{error.Message}";
            });
            byte[]? pendingPreview = null;
            await bridge.RunAsync(async token =>
            {
                await cameraOperations.WaitAsync(token);
                try
                {
                    if (firstCapture)
                    {
                        await RefreshExposureDelayAsync(host, triggerPort, user, secret, token);
                        firstCapture = false;
                    }
                    byte[] bmp = await CognexCamera.CaptureLiveFrameAsync(host, triggerPort, imagePort, user, secret,
                        Volatile.Read(ref exposureDelayMs), token);
                    CameraFrame frame = CameraFrame.FromBmp(bmp);
                    if (frame.Width != format.Width || frame.Height != format.Height)
                        throw new InvalidDataException("分辨率已改变，请停止发布后重新发布。");
                    pendingPreview = bmp;
                    return frame.GetRgb(Volatile.Read(ref gainHundredths) / 100m);
                }
                finally
                {
                    cameraOperations.Release();
                }
            }, errors.Report, session.Token, () => progress.Report(pendingPreview!));
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException
            or SocketException or ArgumentException or UnauthorizedAccessException)
        {
            if (!IsDisposed)
                status.Text = $"虚拟相机发布失败。{error.Message}";
        }
        finally
        {
            bridgeSession = null;
            if (!IsDisposed)
            {
                if (session.IsCancellationRequested)
                    status.Text = "虚拟相机已停止发布。";
                publishCamera.Text = "发布虚拟相机";
                SetBusy(applyingExposure, allowStop: false);
            }
        }
    }

    private static IEnumerable<UnicastIPAddressInformation> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Where(entry => entry.Address.AddressFamily == AddressFamily.InterNetwork);

    private static string DefaultBridgeAddress()
    {
        NetworkInterface? virtualAdapter = NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.Name.Contains("VMnet8", StringComparison.OrdinalIgnoreCase));
        return virtualAdapter?.GetIPProperties().UnicastAddresses
            .FirstOrDefault(entry => entry.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "";
    }

    private void AddField(string label, Control input)
    {
        input.AccessibleName = label;
        controls.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(3, 6, 2, 0) });
        controls.Controls.Add(input);
    }

    private async void ReadFrame(object? sender, EventArgs e)
    {
        SetBusy(true, allowStop: false);
        bool takePhoto = ReferenceEquals(sender, capture);
        takingPhoto = takePhoto;
        bool captured = false;
        string host = address.Text.Trim();
        string user = username.Text.Trim();
        string secret = password.Text;
        CancellationToken token = closing.Token;
        var total = Stopwatch.StartNew();
        try
        {
            if (takePhoto)
            {
                status.Text = "正在联机拍照…";
                await CognexCamera.TriggerAsync(host, (int)nativePort.Value, user, secret, token, offlineAfterCapture.Checked);
                await WaitForExposureAsync(token);
                captured = true;
            }

            token.ThrowIfCancellationRequested();
            bool useNative = useRb.Checked;
            string mode = useNative ? "RB" : "FTP";
            status.Text = $"正在通过 {mode} 读取画面…";
            byte[] bmp = useNative
                ? await CognexCamera.ReadFrameAsync(host, (int)nativePort.Value, user, secret, token)
                : await CognexFtp.ReadFrameAsync(host, (int)ftpPort.Value, user, secret, token);
            if (IsDisposed)
                return;

            DisplayFrame(bmp, $"{mode}　{total.Elapsed.TotalSeconds:F2} 秒");
            status.Text = $"{(captured ? "已拍照" : "最近一帧")}　{lastFrame}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or InvalidDataException
            or TimeoutException or ArgumentException or UnauthorizedAccessException)
        {
            if (!IsDisposed)
            {
                string message = captured ? $"已拍照，取图失败。{error.Message}" : error.Message;
                status.Text = lastFrame is null ? message : $"{message}　上次画面 {lastFrame}";
                closeAfterRead = false;
            }
        }
        finally
        {
            takingPhoto = false;
            if (closeAfterRead)
                Close();
            else if (!IsDisposed)
                SetBusy(false, allowStop: false);
        }
    }

    private async void ToggleLivePreview(object? sender, EventArgs e)
    {
        if (liveSession is not null)
        {
            live.Enabled = false;
            liveSession.Cancel();
            return;
        }

        using var session = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        liveSession = session;
        SetBusy(true, allowStop: true);
        bool trigger = !followCamera.Checked;
        live.Text = trigger ? "停止拍摄" : "停止刷新";
        status.Text = trigger ? "正在等待相机拍摄…" : "正在读取相机当前画面…";
        string host = address.Text.Trim();
        string user = username.Text.Trim();
        string secret = password.Text;
        int imagePort = (int)ftpPort.Value;
        int triggerPort = (int)nativePort.Value;
        int acquiredFrames = 0;
        int samples = 0;
        double framesPerSecond = 0;
        bool firstCapture = trigger;
        var rateWindow = Stopwatch.StartNew();
        var sinceChange = Stopwatch.StartNew();
        try
        {
            await LivePreview.RunAsync(async token =>
            {
                await cameraOperations.WaitAsync(token);
                try
                {
                    if (trigger)
                    {
                        if (firstCapture)
                        {
                            await RefreshExposureDelayAsync(host, triggerPort, user, secret, token);
                            firstCapture = false;
                            rateWindow.Restart();
                        }
                        return await CognexCamera.CaptureLiveFrameAsync(host, triggerPort, imagePort, user, secret,
                            Volatile.Read(ref exposureDelayMs), token);
                    }
                    return await CognexFtp.ReadFrameAsync(host, imagePort, user, secret, token);
                }
                finally
                {
                    cameraOperations.Release();
                }
            }, (bmp, changed) =>
            {
                samples++;
                if (rateWindow.Elapsed.TotalSeconds >= 1)
                {
                    framesPerSecond = samples / rateWindow.Elapsed.TotalSeconds;
                    samples = 0;
                    rateWindow.Restart();
                }
                string rate = framesPerSecond > 0 ? $"　{framesPerSecond:0.0} 帧/秒" : "";
                if (changed)
                {
                    DisplayFrame(bmp, "FTP");
                    sinceChange.Restart();
                }
                if (trigger)
                    status.Text = changed
                        ? $"实时拍摄中，已更新 {++acquiredFrames} 帧{rate}　{lastFrame}"
                        : $"实时拍摄中，图像内容未变，已更新 {acquiredFrames} 帧{rate}　{lastFrame}";
                else
                    status.Text = sinceChange.Elapsed >= TimeSpan.FromSeconds(2)
                        ? $"跟随刷新中，图像内容未变{rate}　最近一帧 {lastFrame}"
                        : $"跟随刷新中{rate}　{lastFrame}";
            }, error =>
            {
                string message = $"{(trigger ? "实时拍摄已停止。" : "跟随取图失败。")}{error.Message}";
                status.Text = lastFrame is null ? message : $"{message}　最近一帧 {lastFrame}";
            }, retry: !trigger, TimeSpan.Zero, TimeSpan.FromSeconds(1), session.Token);
        }
        finally
        {
            liveSession = null;
            if (!IsDisposed)
            {
                if (session.IsCancellationRequested)
                    status.Text = lastFrame is null ? "已停止。" : $"已停止　最近一帧 {lastFrame}";
                UpdateLiveButton();
                SetBusy(applyingExposure, allowStop: false);
            }
        }
    }

    private void SetBusy(bool busy, bool allowStop)
    {
        controls.Enabled = !busy;
        if (settingNetwork)
            readAcquisition.Enabled = false;
        followCamera.Enabled = !busy;
        read.Enabled = !busy;
        capture.Enabled = !busy;
        offlineAfterCapture.Enabled = !busy;
        live.Enabled = !busy || allowStop;
        exposure.Enabled = applyExposure.Enabled = !applyingExposure && (!busy || allowStop || bridgeSession is not null);
        bridgeAddress.Enabled = !busy;
        publishCamera.Enabled = !busy || bridgeSession is { IsCancellationRequested: false };
    }

    private Task WaitForExposureAsync(CancellationToken token) =>
        Task.Delay(Math.Max(0, Volatile.Read(ref exposureDelayMs) - CognexCamera.DefaultManualFrameDelayMs), token);

    private async Task RefreshExposureDelayAsync(string host, int port, string user, string secret, CancellationToken token)
    {
        try
        {
            decimal exposureMs = await CognexCamera.ReadExposureAsync(host, port, user, secret, token);
            Volatile.Write(ref exposureDelayMs, exposureMs is >= 0 and <= 1000 ? (int)Math.Ceiling(exposureMs) : -1);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException)
        {
            // Keep the last known setting, or the default delay when readout is unavailable.
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F11 || (fullScreenPreview && keyData == Keys.Escape))
        {
            ToggleFullScreen();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void ToggleFullScreen()
    {
        SuspendLayout();
        layout.SuspendLayout();
        try
        {
            fullScreenPreview = !fullScreenPreview;
            if (fullScreenPreview)
            {
                Rectangle screenBounds = Screen.FromControl(this).Bounds;
                windowedState = WindowState;
                windowedBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                WindowState = FormWindowState.Normal;
                FormBorderStyle = FormBorderStyle.None;
                Bounds = screenBounds;
            }
            else
            {
                FormBorderStyle = FormBorderStyle.Sizable;
                Bounds = windowedBounds;
                WindowState = windowedState;
            }

            foreach (Control toolbar in previewToolbars)
                toolbar.Visible = !fullScreenPreview;
            layout.Padding = fullScreenPreview ? Padding.Empty : new Padding(12);
            preview.Margin = fullScreenPreview ? Padding.Empty : new Padding(0, 10, 0, 8);
        }
        finally
        {
            layout.ResumeLayout();
            ResumeLayout();
        }
    }

    private void UpdateLiveButton() => live.Text = followCamera.Checked ? "开始跟随刷新" : "开始实时拍摄";

    private void DisplayFrame(byte[] bmp, string detail)
    {
        RenderPreview(bmp);
        lastBmp = bmp;
        Image frame = preview.Image!;
        lastFrame = $"{frame.Width} × {frame.Height}　{detail}　{DateTime.Now:HH:mm:ss}";
    }

    private void RenderPreview(byte[] bmp)
    {
        decimal multiplier = gain.Value;
        Bitmap frame = DecodeFrame(multiplier == 1 ? bmp : CameraFrame.FromBmp(bmp).GetBmp(multiplier));
        Image? oldFrame = preview.Image;
        preview.Image = frame;
        oldFrame?.Dispose();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel)
            return;
        if (settingNetwork && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            return;
        }
        if (takingPhoto && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            closeAfterRead = true;
            status.Text = "正在完成拍照，请稍候…";
            return;
        }

        if (address.Text.Trim().Equals(savedAddress, StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            addressStore.Save(address.Text);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (e.CloseReason == CloseReason.UserClosing)
                MessageBox.Show(this, "无法保存相机地址。请检查当前用户配置目录的写入权限。",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static Bitmap DecodeFrame(byte[] bmp)
    {
        using var stream = new MemoryStream(bmp, writable: false);
        try
        {
            using var decoded = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            return new Bitmap(decoded);
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("相机返回的 BMP 无法解码。", error);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        closing.Cancel();
        closing.Dispose();
        Image? frame = preview.Image;
        preview.Image = null;
        frame?.Dispose();
        base.OnFormClosed(e);
    }
}
