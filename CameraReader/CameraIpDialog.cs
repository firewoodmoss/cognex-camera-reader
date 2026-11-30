using System.Net;

namespace CameraReader;

internal sealed class CameraIpDialog : Form
{
    public CameraIpSettings? Settings { get; private set; }

    public CameraIpDialog(CameraNetwork network, IEnumerable<IPAddress> localAddresses)
    {
        Text = "设定相机 IP";
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;

        var layout = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, Padding = new Padding(14), Dock = DockStyle.Fill
        };
        Controls.Add(layout);

        AddWide(new Label
        {
            Text = $"当前设备地址  {network.Current.Address}",
            AutoSize = true, Margin = new Padding(3, 3, 3, 12)
        });
        TextBox ip = AddField("新的 IPv4 地址", network.Current.Address);
        TextBox mask = AddField("子网掩码", network.Current.Mask);
        TextBox gateway = AddField("默认网关", network.Current.Gateway);
        AddWide(new Label
        {
            Text = "请使用与电脑网卡可互通的空闲地址。设置会关闭 DHCP，必要时重启相机。"
                + "如有未保存的相机作业，请先保存。",
            AutoSize = true, MaximumSize = new Size(370, 0), Margin = new Padding(3, 10, 3, 6)
        });
        var error = new Label
        {
            AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(370, 0), Visible = false
        };
        AddWide(error);
        var apply = new Button { Text = "应用固定 IP", AutoSize = true };
        var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill,
            Margin = new Padding(0, 8, 0, 0)
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(apply);
        AddWide(buttons);
        AcceptButton = apply;
        CancelButton = cancel;
        Shown += (_, _) => ip.SelectAll();

        var adapterAddresses = localAddresses.ToHashSet();
        apply.Click += (_, _) =>
        {
            if (!CameraIpSettings.TryCreate(ip.Text, mask.Text, gateway.Text, out var candidate))
            {
                ShowError("请输入有效的 IPv4 和子网掩码。网关须在同一子网，可留空。");
                return;
            }
            if (IPAddress.IsLoopback(candidate!.Address) || adapterAddresses.Contains(candidate.Address))
            {
                ShowError("这个地址属于本机，请为相机使用其他地址。");
                return;
            }
            Settings = candidate;
            DialogResult = DialogResult.OK;
        };

        void ShowError(string message)
        {
            error.Text = message;
            error.Visible = true;
        }

        TextBox AddField(string label, string initialValue)
        {
            int row = layout.RowCount++;
            layout.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
            var input = new TextBox
            {
                Text = initialValue, AccessibleName = label, Width = 190, Anchor = AnchorStyles.Left
            };
            layout.Controls.Add(input, 1, row);
            return input;
        }

        void AddWide(Control control)
        {
            layout.Controls.Add(control, 0, layout.RowCount++);
            layout.SetColumnSpan(control, 2);
        }
    }
}
