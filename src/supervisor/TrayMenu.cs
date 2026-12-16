using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

// Keep Windows' menu activation, keyboard navigation and taskbar positioning.
// The tray owns the actions. Opening or painting this menu has no side effects.
internal sealed class TrayMenu : ContextMenuStrip
{
    internal readonly ToolStripMenuItem Status = new ToolStripMenuItem("状态：启动中…") { Enabled = false };
    internal readonly ToolStripMenuItem Send = new ToolStripMenuItem("发送文件…");
    internal readonly ToolStripMenuItem Received = new ToolStripMenuItem("打开接收文件夹");
    internal readonly ToolStripMenuItem Preferences = new ToolStripMenuItem("设置");
    internal readonly ToolStripMenuItem NameItem = new ToolStripMenuItem("设备名称…");
    internal readonly ToolStripMenuItem Folder = new ToolStripMenuItem("接收文件夹…");
    internal readonly ToolStripMenuItem ForgetTrusted = new ToolStripMenuItem("清空信任设备列表…");
    internal readonly ToolStripMenuItem Startup = new ToolStripMenuItem("开机自启");
    internal readonly ToolStripMenuItem SendTo = new ToolStripMenuItem("添加到右键「发送到」菜单");
    internal readonly ToolStripMenuItem Beacon = new ToolStripMenuItem("通过蓝牙辅助发现");
    internal readonly ToolStripMenuItem StillCopy = new ToolStripMenuItem("为实况照片生成静态副本");
    internal readonly ToolStripMenuItem AutoRefresh = new ToolStripMenuItem("传完后自动恢复连接");
    internal readonly ToolStripMenuItem RefreshLink = new ToolStripMenuItem("刷新连接");
    internal readonly ToolStripMenuItem Restart = new ToolStripMenuItem("重新启动后端");
    internal readonly ToolStripMenuItem Maintenance = new ToolStripMenuItem("诊断与维护");
    internal readonly ToolStripMenuItem Logs = new ToolStripMenuItem("打开日志");
    internal readonly ToolStripMenuItem Diagnostics = new ToolStripMenuItem("复制诊断信息");
    internal readonly ToolStripMenuItem Driver = new ToolStripMenuItem("安装驱动（首次使用）");
    internal readonly ToolStripMenuItem Unregister = new ToolStripMenuItem("清理通知注册信息");
    internal readonly ToolStripMenuItem Quit = new ToolStripMenuItem("退出 DropBridge");

    public TrayMenu(bool allowSend)
    {
        Send.Tag = "\uE724";
        Received.Tag = "\uED25";
        Preferences.Tag = "\uE713";
        RefreshLink.Tag = "\uE72C";
        Restart.Tag = "\uE777";
        Maintenance.Tag = "\uE90F";
        Quit.Tag = "\uE7E8";
        Items.Add(Status);
        Items.Add(new ToolStripSeparator());
        if (allowSend) Items.Add(Send);
        Items.Add(Received);
        Items.Add(new ToolStripSeparator());
        Items.Add(Preferences);
        Items.Add(RefreshLink);
        Items.Add(Restart);
        Items.Add(Maintenance);
        Items.Add(new ToolStripSeparator());
        Items.Add(Quit);

        ToolStripItemCollection prefs = Preferences.DropDownItems;
        prefs.Add(NameItem);
        prefs.Add(Folder);
        prefs.Add(ForgetTrusted);
        prefs.Add(new ToolStripSeparator());
        prefs.Add(Startup);
        if (allowSend) prefs.Add(SendTo);
        prefs.Add(Beacon);
        prefs.Add(StillCopy);
        prefs.Add(AutoRefresh);

        ToolStripItemCollection tools = Maintenance.DropDownItems;
        tools.Add(Diagnostics);
        tools.Add(Logs);
        tools.Add(new ToolStripSeparator());
        tools.Add(Driver);
        tools.Add(Unregister);

        Send.ToolTipText = "把文件发到附近的 iPhone、iPad 或 Mac";
        SendTo.ToolTipText = "在资源管理器中右键文件 → 发送到 → DropBridge。Windows 11 请先点「显示更多选项」。";
        Beacon.ToolTipText = "通过蓝牙广播帮助附近的 Apple 设备发现这台电脑";
        StillCopy.ToolTipText = "收到实况照片或 HEIC 时，额外保存一份方便查看的 JPG";
        AutoRefresh.ToolTipText = "接收完成后，等对方离开、不再响应或安静 1 分钟，在后台刷新一次连接";
        RefreshLink.ToolTipText = "约 1 秒。手机看不到这台电脑时可以先试试";
        Restart.ToolTipText = "连同网卡一起重新初始化，约 10 秒";
        Unregister.ToolTipText = "删除开始菜单快捷方式与 dropbridge:// 协议后，系统通知里的按钮将不可用";

        foreach (ToolStrip menu in new ToolStrip[] { this, Preferences.DropDown, Maintenance.DropDown })
        {
            foreach (ToolStripItem item in menu.Items)
            {
                if (item is ToolStripMenuItem)
                    item.Padding = new Padding(0, Math.Max(3, Font.Height / 3), 0, Math.Max(3, Font.Height / 3));
            }
        }
        Opening += delegate { SetAppearance(BridgeWindow.AppsAreDark()); };
    }

    // Keep the flyout narrow even when the device or folder name is very long.
    internal static void SetValue(ToolStripMenuItem item, string label, string value)
    {
        var text = new System.Globalization.StringInfo(value ?? "");
        string shortValue = text.String;
        if (text.LengthInTextElements > 18 && value.Contains("\\"))
        {
            string leaf = System.IO.Path.GetFileName(value.TrimEnd('\\'));
            text = new System.Globalization.StringInfo("…\\" + leaf);
            shortValue = text.String;
        }
        if (text.LengthInTextElements > 18) shortValue = text.SubstringByTextElements(0, 17) + "…";
        item.Text = label + "  ·  " + shortValue.Replace("&", "&&");
        item.ToolTipText = value;
    }

    internal void SetAppearance(bool dark)
    {
        ToolStripRenderer theme = SystemInformation.HighContrast
            ? (ToolStripRenderer)new ToolStripSystemRenderer() : new MenuRenderer(dark);
        Renderer = Preferences.DropDown.Renderer = Maintenance.DropDown.Renderer = theme;
    }

    private sealed class MenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly Color _panel, _ink, _muted, _line;

        public MenuRenderer(bool dark)
        {
            RoundedEdges = false;
            _panel = dark ? Color.FromArgb(40, 41, 46) : Color.FromArgb(250, 250, 252);
            _ink = dark ? Color.WhiteSmoke : Color.FromArgb(28, 29, 33);
            _muted = dark ? Color.FromArgb(189, 192, 201) : Color.FromArgb(91, 96, 106);
            _line = dark ? Color.FromArgb(76, 77, 84) : Color.FromArgb(220, 222, 228);
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(_panel);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var pen = new Pen(_line))
                e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(_line))
                e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            int d = Math.Max(6, e.Item.Height / 2);
            int x = e.Item.Width - d - 6, y = e.Item.Height - d - 1;
            using (var path = new GraphicsPath())
            using (var fill = new SolidBrush(Color.FromArgb(0, 113, 227)))
            {
                path.AddArc(5, 1, d, d, 180, 90);
                path.AddArc(x, 1, d, d, 270, 90);
                path.AddArc(x, y, d, d, 0, 90);
                path.AddArc(5, y, d, d, 90, 90);
                path.CloseFigure();
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.FillPath(fill, path);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Text)) return;
            var rect = new Rectangle(e.TextRectangle.Left, 0, e.TextRectangle.Width, e.Item.Height);
            e.TextColor = !e.Item.Enabled ? _muted : e.Item.Selected ? Color.White : _ink;
            if (!e.Item.Enabled)
            {
                float r = e.Item.Height * .11f;
                Color indicator = e.Item.Text.Contains("运行中") ? Color.FromArgb(40, 189, 99) : Color.FromArgb(244, 158, 31);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var dot = new SolidBrush(indicator))
                    e.Graphics.FillEllipse(dot, e.TextRectangle.Left / 2 - r, e.Item.Height / 2 - r, 2 * r, 2 * r);
            }
            else if (e.Item.Tag is string)
            {
                using (var icons = new Font("Segoe MDL2 Assets", e.TextFont.SizeInPoints))
                    TextRenderer.DrawText(e.Graphics, (string)e.Item.Tag, icons, new Rectangle(1, 0, rect.Left, rect.Height),
                        e.Item.Selected ? Color.White : _muted, TextFormatFlags.HorizontalCenter |
                        TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            }
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, rect, e.TextColor,
                e.TextFormat | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item.Selected ? Color.White : _muted;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var box = e.ImageRectangle;
            float d = Math.Min(box.Width, box.Height) * .36f;
            float x = box.Left + box.Width / 2f, y = e.Item.Height / 2f;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(e.Item.Selected ? Color.White : _ink, Math.Max(1.6f, d * .32f)))
                e.Graphics.DrawLines(pen, new[] { new PointF(x - d, y), new PointF(x - d / 4, y + d * .65f),
                                                  new PointF(x + d, y - d * .75f) });
        }
    }
}
