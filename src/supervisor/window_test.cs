// Offline only. Exercise the real embedded views with a recording process,
// without starting the tray, a sender, or any of the radio components.
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static class WindowTest
{
    private sealed class Recorder : ISendEngine
    {
        public Dictionary<string, object> Last;
        public bool Disposed;
        public void Dispose() { Disposed = true; }
        public void Say(Dictionary<string, object> command) { Last = command; }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static string _output;

    // Pass a folder to save the off-screen renders for visual inspection.
    private static void Render(BridgeWindow window, string name, double scale = 1)
    {
        FrameworkElement view = window.View;
        var size = new Size(window.Width, window.Height);
        view.Measure(size);
        view.Arrange(new Rect(size));
        view.UpdateLayout();
        view.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate {}));
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)(scale * size.Width), (int)(scale * size.Height),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(view);
        if (_output == null) return;
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = File.Create(Path.Combine(_output, name + ".png"))) encoder.Save(file);
    }

    private static void Click(Button button)
    {
        Require(button.Visibility == Visibility.Visible && button.IsEnabled, "not clickable: " + button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length > 0) _output = Directory.CreateDirectory(args[0]).FullName;
            SendView();
            NameView();
            ReceiveView();
            MenuView();
            if (Array.IndexOf(args, "--host") >= 0) HostView();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void ReceiveView()
    {
        var ask = SendEngine.Parse("{\"id\":\"abc\",\"sender\":\"小林的 iPhone\",\"model\":\"iPhone18,1\"," +
            "\"summary\":\"2 个文件 · 4.25 MB\",\"names\":[\"海边.HEIC\",\"海边.MOV\"],\"canTrust\":true}");
        foreach (string choice in new[] { "reject", "accept", "trust", "close", "anonymous" })
        {
            ask["canTrust"] = choice != "anonymous";
            var dialog = new ReceiveDialog(ask);
            var box = (CheckBox)dialog.View.FindName("Trust");
            Require(box.IsChecked == false && box.IsEnabled == (choice != "anonymous"), "trust defaults");
            Require(((StackPanel)dialog.View.FindName("Names")).Children.Count == 2, "file list");
            if (choice == "reject" || choice == "anonymous")
            {
                dialog.ApplyTheme(choice == "anonymous");
                Render(dialog, "receive-" + choice, 1.5);
            }
            box.IsChecked = choice != "accept";
            Click((Button)dialog.View.FindName(choice == "close" ? "CloseWindow" :
                choice == "reject" ? "Reject" : "Accept"));
            string expected = choice == "anonymous" ? "accept" : choice == "close" ? "reject" : choice;
            Require(dialog.Decision == expected && dialog.RequestId == "abc", "decision " + choice);
        }
        Console.WriteLine("PASS: receive dialog, default deny, optional trust, anonymous sender");
    }

    private static void NameView()
    {
        var window = new DeviceNameDialog("DropBridge");
        var name = (TextBox)window.View.FindName("DeviceName");
        var save = (Button)window.View.FindName("Save");
        window.ApplyTheme(false);
        name.Text = "客厅的电脑";
        Require(save.IsEnabled && window.Value == name.Text, "valid device name");
        Render(window, "rename", 1.5);
        window.ApplyTheme(true);
        foreach (string invalid in new[] { " ", "...", "bad/name", new string('a', 64), "a\u200bb" })
        {
            name.Text = invalid;
            Require(!save.IsEnabled && window.Value == null, "invalid device name");
        }
        Render(window, "invalid", 1.5);
        name.Text = "  一台电脑.  ";
        Require(save.IsEnabled && window.Value == "一台电脑", "normalised device name");
        window.Close();
        Console.WriteLine("PASS: device name dialog validation and themes");
    }

    private static void CaptureMenu(System.Windows.Forms.ToolStrip menu, string name)
    {
        menu.PerformLayout();
        menu.Size = menu.GetPreferredSize(System.Drawing.Size.Empty);
        Require(menu.Width > 100 && menu.Height > 60, "menu size: " + menu.Size);
        using (var bitmap = new System.Drawing.Bitmap(menu.Width, menu.Height))
        {
            menu.DrawToBitmap(bitmap, new System.Drawing.Rectangle(System.Drawing.Point.Empty, menu.Size));
            if (_output != null) bitmap.Save(Path.Combine(_output, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    private static void MenuView()
    {
        using (var tray = new TrayMenu(false))
        {
            Require(!tray.Items.Contains(tray.Send) && !tray.Preferences.DropDownItems.Contains(tray.SendTo),
                "receive-only mode");
        }
        using (var tray = new TrayMenu(true))
        {
            Require(tray.Items.Contains(tray.Send) && tray.Preferences.DropDownItems.Contains(tray.SendTo) &&
                    tray.Maintenance.DropDownItems.Contains(tray.Driver), "menu groups");
            tray.Startup.Checked = tray.Beacon.Checked = true;
            tray.Status.Text = "状态：运行中（80 MHz）";
            TrayMenu.SetValue(tray.NameItem, "设备名称", "A&B 的电脑");
            string path = @"D:\Documents\DropBridge\received";
            TrayMenu.SetValue(tray.Folder, "接收文件夹", path);
            Require(tray.Folder.ToolTipText == path && tray.Folder.Text.EndsWith("received") &&
                    tray.NameItem.Text.Contains("&&"), "menu label escaping");
            tray.SetAppearance(false);
            CaptureMenu(tray, "tray");
            tray.SetAppearance(true);
            CaptureMenu(tray.Preferences.DropDown, "preferences");
            CaptureMenu(tray.Maintenance.DropDown, "maintenance");
        }
        Console.WriteLine("PASS: tray menu layout, settings, maintenance and receive-only mode");
    }

    // Optional integration check with an actual HWND and the tray's message
    // loop. No visible window, tray icon, backend or system registration.
    private static void HostView()
    {
        var engine = new Recorder();
        using (var context = new System.Windows.Forms.ApplicationContext())
        using (var timeout = new System.Windows.Forms.Timer { Interval = 5000 })
        {
            var window = new SendWindow(delegate { return engine; }, delegate { return null; }, delegate {}) {
                ShowActivated = false, ShowInTaskbar = false, Opacity = 0
            };
            timeout.Tick += delegate { context.ExitThread(); };
            timeout.Start();
            window.Closed += delegate { context.ExitThread(); };
            window.ContentRendered += delegate {
                Console.WriteLine("window: {0} x {1}, DPI {2}", window.ActualWidth, window.ActualHeight,
                    PresentationSource.FromVisual(window).CompositionTarget.TransformToDevice.M11 * 96);
                window.Close();
            };
            window.Show();
            System.Windows.Forms.Application.Run(context);
            Require(engine.Last != null && engine.Disposed, "host lifecycle");
            Console.WriteLine("PASS: WinForms loop and WPF window lifetime");
        }
        var dialog = new DeviceNameDialog("DropBridge") { ShowInTaskbar = false, Opacity = 0 };
        dialog.ContentRendered += delegate {
            ((TextBox)dialog.View.FindName("DeviceName")).Text = "书房的电脑";
            Click((Button)dialog.View.FindName("Save"));
        };
        Require(dialog.ShowDialog() == true && dialog.Value == "书房的电脑", "modal save");
        Console.WriteLine("PASS: modal name dialog result (no settings written)");
    }

    private static void SendView()
    {
        var engine = new Recorder();
        string problem = null;
        var window = new SendWindow(delegate { return engine; }, delegate { return problem; }, delegate {});
        window.ApplyTheme(false);
        window.StartDiscovery();
        var view = window.View;
        var send = (Button)view.FindName("Send");
        var cancel = (Button)view.FindName("Cancel");
        var peers = (ListBox)view.FindName("Devices");
        var files = (ListBox)view.FindName("Files");
        var status = (TextBlock)view.FindName("Status");
        Action<string> say = json => window.Heard(SendEngine.Parse(json.Replace('\'', '"')));
        Require((string)engine.Last["do"] == "look" && !send.IsEnabled, "discovery");
        window.UpdateDeviceName("新的电脑");
        Require((string)engine.Last["do"] == "name" && (string)engine.Last["name"] == "新的电脑",
            "rename must reach the running sender");
        Render(window, "search");
        Click((Button)view.FindName("Instructions"));
        Render(window, "help");
        Click((Button)view.FindName("Instructions"));
        say("{'event':'unwilling','count':2}");
        Require(((TextBlock)view.FindName("SearchTitle")).Text.Contains("2 台"), "hidden peers");
        say("{'event':'peer','name':'小雨的 iPhone','model':'iPhone18,1','id':'a'}");
        say("{'event':'peer','name':'MacBook Air','model':'MacBookAir10,1','id':'b'}");
        say("{'event':'peer','name':'书房的 iPad','model':'iPad14,3','id':'c'}");
        Require(peers.SelectedIndex == 0 && !send.IsEnabled, "first receiver");
        peers.SelectedIndex = 1;
        say("{'event':'peer','name':'小雨的 Mac','model':'MacBookPro18,1','id':'b'}");
        Require(peers.SelectedIndex == 1 && peers.Items.Count == 3, "selection after peer update");
        string fixtures = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "view-fixtures");
        Directory.CreateDirectory(fixtures);
        string photo = Path.Combine(fixtures, "海边的日落.heic");
        string video = Path.Combine(fixtures, "IMG_0216.MOV");
        string doc = Path.Combine(fixtures, "旅行计划.pdf");
        using (var f = File.Create(photo)) f.SetLength(3400000);
        using (var f = File.Create(video)) f.SetLength(15900000);
        using (var f = File.Create(doc)) f.SetLength(285000);
        window.AddFiles(new[] { fixtures });
        Require(files.Items.Count == 0 && status.Text.Contains("ZIP"), "folders");
        window.AddFiles(new[] { photo, video, photo, doc });
        Require(files.Items.Count == 3 && send.IsEnabled, "files and deduplication");
        problem = "后端没有运行";
        say("{'event':'unwilling','count':0}");
        Render(window, "offline");
        Require(!send.IsEnabled, "stale peers while offline");
        problem = null;
        say("{'event':'unwilling','count':0}");
        Render(window, "ready", 1.5);
        Require(peers.ActualHeight > 100 && files.ActualHeight > 80, "layout");
        window.ApplyTheme(true);
        Render(window, "dark", 1.5);
        Click(send);
        Require(window.Busy && (string)engine.Last["peer"] == "b" &&
            ((string[])engine.Last["files"]).Length == 3, "send request");
        say("{'event':'send','id':'1','state':'asking'}");
        say("{'event':'peer_gone','id':'b'}");
        say("{'event':'send','id':'1','state':'sending','done':12300000,'total':19585000}");
        Require(((ProgressBar)view.FindName("Progress")).Value > 620 && !files.IsEnabled, "busy");
        Render(window, "sending", 1.5);
        Click(cancel);
        Require((string)engine.Last["do"] == "cancel" && !cancel.IsEnabled, "cancel");
        say("{'event':'send','id':'1','state':'cancelled'}");
        Require(!window.Busy && !send.IsEnabled && files.Items.Count == 3, "cancel keeps files");
        peers.SelectedIndex = 0;
        Click(send);
        say("{'event':'send','id':'1','state':'sent'}");
        Require(window.Busy, "stale completion");
        say("{'event':'send','id':'2','state':'failed','reason':'broken'}");
        Require(!window.Busy && status.Text.Contains("中断") && send.IsEnabled, "retry after failure");
        Click(send);
        say("{'event':'send','id':'3','state':'finishing'}");
        say("{'event':'send','id':'3','state':'sent','total':19585000}");
        Require(!window.Busy && status.Text.Contains("已发送"), "success");
        window.ApplyTheme(false);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        Render(window, "compact");
        window.AddFiles(new[] { doc });
        Require(files.Items.Count == 1 && status.Text.Length == 0, "start a new batch");
        window.AddFiles(new[] { photo, video });
        files.SelectAll();
        ApplicationCommands.Delete.Execute(files.Items[0], files);
        Require(files.Items.Count == 2, "single remove");
        ApplicationCommands.Delete.Execute(null, files);
        Require(!files.HasItems && !send.IsEnabled, "multiple remove");
        say("{'event':'peer','name':'这是一个很长的设备名称用于测试省略和换行','model':'iPhone18,1','id':'d'}");
        say("{'event':'peer','name':'另一台 Mac','model':'MacBookPro18,1','id':'e'}");
        peers.SelectedIndex = 2;
        string longName = Path.Combine(fixtures, "很长的文件名，包含空格 和中文 以及 & 符号，测试缩放和省略.jpg");
        using (var f = File.Create(longName)) f.SetLength(700000);
        window.AddFiles(new[] { longName, photo, video, doc });
        Render(window, "overflow", 1.75);
        Require(peers.ActualWidth <= window.Width && files.ActualWidth <= window.Width, "overflow");
        window.Heard(null);
        Require(!send.IsEnabled && !peers.HasItems, "no stale receiver after restart");
        window.Close();
        Require(engine.Disposed, "sender cleanup");
        Console.WriteLine("PASS: send window offline layout, discovery, queue, send, cancel, retry, cleanup");
    }
}
