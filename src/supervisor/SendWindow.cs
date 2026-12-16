// PC -> iPhone/iPad/Mac: the tray's send window and the process behind it.
//
// backend\airdrop\sending.py finds receivers and sends; it reads one JSON
// command a line and writes one JSON event a line (see its docstring). It runs
// only while the window is open: looking for receivers keeps Apple devices
// nearby awake.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

internal interface ISendEngine : IDisposable
{
    void Say(Dictionary<string, object> command);
}

/* The sending process. Events arrive on a reader thread. */
internal sealed class SendEngine : ISendEngine
{
    private readonly Process _process;
    private readonly object _writeGate = new object();
    private volatile bool _closing;

    /// <summary>One event of the process, or null when it ended unasked.</summary>
    public event Action<Dictionary<string, object>> Event;

    public SendEngine(string python, string script, string keys, string name, Action<string> log,
                      Action<Dictionary<string, object>> handler)
    {
        Event += handler;
        var start = new ProcessStartInfo(python,
            "-u \"" + script + "\" --keys \"" + keys.TrimEnd('\\') + "\" --name=" + Quote(name))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        _process = Process.Start(start);
        ChildJob.Add(_process);
        Read(_process.StandardOutput, delegate(string line)
        {
            Dictionary<string, object> said = Parse(line);
            if (said != null) Raise(said);
            else if (line != null) log(line);
            else if (!_closing) Raise(null);
        });
        Read(_process.StandardError, delegate(string line) { if (line != null) log(line); });
    }

    // A device name has no quotes (Settings.CleanName); the fallback does.
    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", "") + "\"";
    }

    private void Raise(Dictionary<string, object> said)
    {
        Action<Dictionary<string, object>> handler = Event;
        if (handler != null && !_closing) handler(said);
    }

    /* Every line, and null once at the end. */
    private static void Read(StreamReader reader, Action<string> handler)
    {
        var thread = new Thread(delegate()
        {
            string line = null;
            do
            {
                try { line = reader.ReadLine(); }
                catch (Exception) { line = null; }
                handler(line);
            }
            while (line != null);
        });
        thread.IsBackground = true;
        thread.Start();
    }

    public static Dictionary<string, object> Parse(string line)
    {
        if (string.IsNullOrEmpty(line) || line[0] != '{') return null;
        try
        {
            return new JavaScriptSerializer().DeserializeObject(line) as Dictionary<string, object>;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Say(Dictionary<string, object> command)
    {
        // JSON escapes everything beyond ASCII, so the pipe's code page (the
        // system's, for a redirected input) does not matter.
        string line = Ascii(new JavaScriptSerializer().Serialize(command));
        lock (_writeGate)
        {
            try
            {
                _process.StandardInput.WriteLine(line);
                _process.StandardInput.Flush();
            }
            catch (Exception)
            {
                // It ended; the reader reports that.
            }
        }
    }

    public static string Ascii(string json)
    {
        var text = new StringBuilder(json.Length);
        foreach (char c in json)
        {
            if (c < 0x7f) text.Append(c);
            else text.Append("\\u").Append(((int)c).ToString("x4"));
        }
        return text.ToString();
    }

    /* The end of its input ends the process; the job object is the safety net. */
    public void Dispose()
    {
        _closing = true;
        Event = null;
        var worker = new Thread(delegate()
        {
            try
            {
                lock (_writeGate) _process.StandardInput.Close();
                if (!_process.WaitForExit(3000)) _process.Kill();
            }
            catch (Exception)
            {
            }
            _process.Dispose();
        });
        worker.IsBackground = true;
        worker.Start();
    }
}

internal static class SendText
{
    public static string Text(Dictionary<string, object> said, string key)
    {
        object value;
        return said.TryGetValue(key, out value) ? value as string : null;
    }

    public static long Number(Dictionary<string, object> said, string key)
    {
        object value;
        if (!said.TryGetValue(key, out value) || value == null) return 0;
        try { return Convert.ToInt64(value); }
        catch (Exception) { return 0; }
    }

    /// <summary>"iPhone18,1" as a kind of device; empty when it says nothing.</summary>
    public static string Kind(string model)
    {
        if (string.IsNullOrEmpty(model)) return "";
        foreach (string kind in new[] { "iPhone", "iPad", "iPod" })
        {
            if (model.StartsWith(kind, StringComparison.OrdinalIgnoreCase)) return kind;
        }
        return model.IndexOf("Mac", StringComparison.OrdinalIgnoreCase) >= 0 ? "Mac" : "";
    }

    public static string Size(long bytes)
    {
        if (bytes >= 1000L * 1000 * 1000) return (bytes / 1e9).ToString("0.00") + " GB";
        if (bytes >= 1000 * 1000) return (bytes / 1e6).ToString("0.0") + " MB";
        return (bytes + 999) / 1000 + " KB";
    }

    public static string Progress(long done, long total, double seconds)
    {
        string text = Size(done) + " / " + Size(total);
        // The first second only fills buffers.
        if (seconds < 1 || done <= 0) return text;
        double rate = done / seconds;
        text += "，" + (rate / 1e6).ToString("0.0") + " MB/s";
        double left = (total - done) / rate;
        return left >= 1 ? text + "，剩余约 " + Duration(left) : text;
    }

    public static string Duration(double seconds)
    {
        int whole = (int)Math.Ceiling(seconds);
        return whole < 60 ? whole + " 秒" : whole / 60 + " 分 " + whole % 60 + " 秒";
    }

    /// <summary>What a send that ended without success tells the user.</summary>
    public static string Failure(string state, string reason, string device)
    {
        if (state == "declined") return device + " 没有接受。";
        if (state == "refused") return device + " 接受后没有存下文件，可能是存储空间不足。";
        if (state == "cancelled") return "已取消发送。";
        switch (reason)
        {
            case "gone": return device + " 已经不在附近，请等它重新出现在列表里。";
            case "not_a_file": return "有文件已被移走，或者选中了文件夹（文件夹请先压缩成 zip）。";
            case "same_name": return "有两个文件同名，请分两次发送。";
            case "unreadable": return "有文件读不出来，可能正被别的程序占用。";
            case "no_answer": return device + " 一直没有回应，请确认它亮着屏幕后重试。";
            case "unreachable": return "连不上 " + device + "，请让它保持亮屏后重试。";
            case "stalled":
            case "broken": return "发送中断了，请让 " + device + " 靠近一点后重试。";
            default: return "发送没有完成，请重试。";
        }
    }

    /// <summary>The paths in a command line or pipe request: each one escaped, joined by '|'.</summary>
    public static string Join(IEnumerable<string> paths)
    {
        var parts = new List<string>();
        foreach (string path in paths) parts.Add(Uri.EscapeDataString(path));
        return string.Join("|", parts.ToArray());
    }

    public static List<string> Split(string joined)
    {
        var paths = new List<string>();
        foreach (string part in (joined ?? "").Split('|'))
        {
            if (part.Length > 0) paths.Add(Uri.UnescapeDataString(part));
        }
        return paths;
    }
}

internal sealed class SendWindow : BridgeWindow
{
    private sealed class Device
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Kind { get; set; }
        public string Label
        {
            get { return Name.IndexOf(Kind, StringComparison.OrdinalIgnoreCase) >= 0 ? "" : Kind; }
        }
    }

    private sealed class Attachment
    {
        public string Path { get; private set; }
        public string Name { get; private set; }
        public long Length { get; private set; }
        public string Size { get { return SendText.Size(Length); } }
        public string Color { get; private set; }
        public string Glyph { get; private set; }

        public Attachment(string path)
        {
            Path = path;
            Name = System.IO.Path.GetFileName(path);
            try { Length = new FileInfo(path).Length; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            switch (System.IO.Path.GetExtension(path).ToLowerInvariant())
            {
                case ".jpg": case ".jpeg": case ".heic": case ".heif": case ".png": case ".webp": case ".gif":
                    Color = "#1AAB84";
                    Glyph = "M2 3 H18 V17 H2 Z M2 14 L7 9 L11 13 L14 10 L18 14 M12 7 A1.3 1.3 0 1 0 14.6 7 A1.3 1.3 0 1 0 12 7";
                    break;
                case ".mov": case ".mp4": case ".avi": case ".m4v":
                    Color = "#8265ED";
                    Glyph = "M2 5 H13 V15 H2 Z M13 9 L18 6 V14 L13 11";
                    break;
                default:
                    Color = System.IO.Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                        ? "#EE5653" : "#358FF6";
                    Glyph = "M4 2 H12 L16 6 V18 H4 Z M11 2 V7 H16 M7 11 H13 M7 14 H11";
                    break;
            }
        }
    }

    private readonly Func<ISendEngine> _start;
    private readonly Func<string> _linkProblem;
    private readonly Action<string> _log;
    private readonly ListBox _files;
    private readonly ListBox _devices;
    private readonly Button _send;
    private readonly Button _cancel;
    private readonly TextBlock _status;
    private readonly ProgressBar _progress;
    private readonly DispatcherTimer _tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
    private ISendEngine _engine;
    private int _engineStarts;
    private int _sends;
    private string _sending;
    private Device _target;
    private Stopwatch _accepted;
    private int _shy;
    private bool _filesSent;
    private bool _closed;
    private bool _exiting;
    private bool _help;
    private bool _cancelling;

    public bool Busy { get { return _sending != null; } }

    public void UpdateDeviceName(string name)
    {
        if (_engine != null && !_closed)
            _engine.Say(new Dictionary<string, object> { { "do", "name" }, { "name", name } });
    }

    public SendWindow(Func<SendWindow, ISendEngine> start, Func<string> linkProblem, Action<string> log)
        : base("SendWindow.xaml", "DropBridge · 隔空投送", 572, 590, true)
    {
        MinWidth = 456;
        MinHeight = 490;
        _start = delegate { return start(this); };
        _linkProblem = linkProblem;
        _log = log;
        _files = Part<ListBox>("Files");
        _devices = Part<ListBox>("Devices");
        _send = Part<Button>("Send");
        _cancel = Part<Button>("Cancel");
        _status = Part<TextBlock>("Status");
        _progress = Part<ProgressBar>("Progress");
        using (var logo = TrayIcons.ForTaskbar(false, new System.Drawing.Size(64, 64)))
        {
            if (logo != null)
                Part<Image>("Brand").Source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                    logo.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        }

        Part<Button>("Browse").Click += delegate { ChooseFiles(); };
        Part<Button>("Add").Click += delegate { ChooseFiles(); };
        Part<Button>("Instructions").Click += delegate { _help = !_help; ShowState(); };
        _send.Click += delegate { Send(); };
        _cancel.Click += delegate { CancelSend(); };
        _devices.SelectionChanged += delegate { ShowState(); };
        _devices.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left &&
                ItemsControl.ContainerFromElement(_devices, e.OriginalSource as DependencyObject) is ListBoxItem)
                Send();
        };
        _files.SelectionChanged += delegate {
            Part<Button>("Remove").Visibility = VisibleWhen(_files.SelectedItems.Count > 0);
        };
        _files.InputBindings.Add(new KeyBinding(ApplicationCommands.Delete, Key.Delete, ModifierKeys.None));
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Delete, RemoveFiles,
            delegate(object sender, CanExecuteRoutedEventArgs e) {
                e.CanExecute = !Busy && (e.Parameter is Attachment || _files.SelectedItems.Count > 0);
            }));

        AllowDrop = true;
        PreviewDragOver += DragFiles;
        PreviewDragEnter += DragFiles;
        PreviewDragLeave += delegate { Highlight(false); };
        PreviewDrop += delegate(object sender, DragEventArgs e) {
            Highlight(false);
            if (!Busy && e.Data.GetDataPresent(DataFormats.FileDrop))
                AddFiles(e.Data.GetData(DataFormats.FileDrop) as string[]);
            e.Handled = true;
        };
        _tick.Tick += delegate { ShowState(); };
        Loaded += delegate { StartDiscovery(); };
        Closed += delegate {
            _closed = true;
            _tick.Stop();
            if (_engine != null) _engine.Dispose();
            _engine = null;
        };
        System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(this);
        ShowState();
    }

    private void DragFiles(object sender, DragEventArgs e)
    {
        bool canDrop = !Busy && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        Highlight(canDrop);
        e.Handled = true;
    }

    private void Highlight(bool on)
    {
        var area = Part<Border>("DropArea");
        area.SetResourceReference(Border.BorderBrushProperty, on ? "Tint" : "Line");
        area.Background = on ? (System.Windows.Media.Brush)Resources["Selection"] : System.Windows.Media.Brushes.Transparent;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && !Busy)
        {
            try
            {
                if (Clipboard.ContainsFileDropList()) AddFiles(Clipboard.GetFileDropList().Cast<string>());
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Notice("剪贴板正在使用，请稍后再试。", "Warning");
                ShowState();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_help) { _help = false; ShowState(); }
            else Close();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    internal void StartDiscovery()
    {
        if (_closed || _tick.IsEnabled) return;
        StartEngine();
        _tick.Start();
        ShowState();
    }

    private void StartEngine()
    {
        _engineStarts++;
        try
        {
            _engine = _start();
            _engine.Say(new Dictionary<string, object> { { "do", "look" }, { "on", true } });
        }
        catch (Exception error)
        {
            if (_engine != null) _engine.Dispose();
            _engine = null;
            _log("send: cannot start the sending process: " + error.Message);
        }
    }

    private void ChooseFiles()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择要发送的文件", Multiselect = true };
        if (dialog.ShowDialog(this) == true) AddFiles(dialog.FileNames);
    }

    public void AddFiles(IEnumerable<string> paths)
    {
        if (paths == null || Busy || _closed) return;
        bool folder = false;
        var existing = new HashSet<string>(_files.Items.Cast<Attachment>().Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            if (Directory.Exists(path)) { folder = true; continue; }
            if (!File.Exists(path)) continue;
            if (_filesSent)
            {
                _filesSent = false;
                _files.Items.Clear();
                existing.Clear();
            }
            if (existing.Add(path))
            {
                _files.Items.Add(new Attachment(path));
                _status.Text = "";
            }
        }
        if (folder) Notice("请先把文件夹压缩成 ZIP 文件，再发送。", "Warning");
        ShowFiles();
    }

    private void RemoveFiles(object sender, ExecutedRoutedEventArgs e)
    {
        if (Busy) return;
        var single = e.Parameter as Attachment;
        if (single != null) _files.Items.Remove(single);
        else foreach (var file in _files.SelectedItems.Cast<Attachment>().ToArray()) _files.Items.Remove(file);
        _status.Text = "";
        _filesSent = false;
        ShowFiles();
    }

    private void ShowFiles()
    {
        long total = _files.Items.Cast<Attachment>().Sum(file => file.Length);
        Part<TextBlock>("Summary").Text = _files.Items.Count + " 个文件  ·  " + SendText.Size(total);
        ShowState();
    }

    private static Visibility VisibleWhen(bool visible)
    {
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Notice(string text, string brush)
    {
        _status.Text = text;
        _status.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    private void ShowState()
    {
        string problem = Busy ? null : _linkProblem();
        if (_engine == null && _engineStarts > 0)
            problem = "发送程序未运行，请关闭窗口后重试。若问题仍然存在，请查看日志。";
        bool available = _devices.HasItems && problem == null;
        bool hasStatus = !Busy && !_help && _status.Text.Length > 0;
        Part<StackPanel>("Search").Visibility = VisibleWhen(!Busy && !_help && !available);
        Part<StackPanel>("Recipients").Visibility = VisibleWhen(!Busy && !_help && available);
        Part<StackPanel>("Help").Visibility = VisibleWhen(_help);
        Part<StackPanel>("Transfer").Visibility = VisibleWhen(Busy);
        Part<TextBlock>("SearchTitle").Text = problem != null ? "暂时无法发送" :
            (_shy > 0 ? "有 " + _shy + " 台设备未开放接收" : "正在查找附近的设备");
        Part<TextBlock>("SearchTip").Text = problem ?? "请将隔空投送设为「所有人（10 分钟）」，并保持亮屏。";
        Part<Button>("Instructions").Visibility = VisibleWhen(!Busy);
        Part<TextBlock>("InstructionsLabel").Visibility = VisibleWhen(!hasStatus);
        Part<TextBlock>("InstructionsLabel").Text = _help ? "返回设备列表" : "看不到设备？";
        _status.Visibility = VisibleWhen(hasStatus);
        Part<Button>("Browse").Visibility = VisibleWhen(!_files.HasItems);
        Part<DockPanel>("Queue").Visibility = VisibleWhen(_files.HasItems);
        Part<DockPanel>("Queue").IsEnabled = !Busy;
        _send.Content = _filesSent ? "再次发送" : "发送";
        _send.Visibility = VisibleWhen(!Busy);
        _send.IsEnabled = !Busy && !_help && _engine != null && available && _files.HasItems && _devices.SelectedItem != null;
        _cancel.Visibility = VisibleWhen(Busy);
        _cancel.IsEnabled = !_cancelling;
    }

    private void Send()
    {
        ShowState();
        if (!_send.IsEnabled) return;
        _target = (Device)_devices.SelectedItem;
        _sending = (++_sends).ToString();
        _filesSent = false;
        _status.Text = "";
        _accepted = null;
        _progress.Value = 0;
        Part<DockPanel>("Meter").Visibility = Visibility.Collapsed;
        Part<ContentControl>("Target").Content = _target;
        TransferState("正在连接 " + _target.Name, "正在准备文件…");
        _engine.Say(new Dictionary<string, object>
        {
            { "do", "send" }, { "id", _sending }, { "peer", _target.Id },
            { "files", _files.Items.Cast<Attachment>().Select(file => file.Path).ToArray() },
        });
        _log("send: " + _files.Items.Count + " file(s) to a " + (_target.Kind.Length > 0 ? _target.Kind : "device"));
        ShowState();
    }

    private void TransferState(string title, string detail)
    {
        Part<TextBlock>("TransferTitle").Text = title;
        Part<TextBlock>("TransferDetail").Text = detail;
    }

    private void CancelSend()
    {
        if (!Busy || _cancelling) return;
        _cancelling = true;
        TransferState("正在取消发送", _target.Name);
        _engine.Say(new Dictionary<string, object> { { "do", "cancel" }, { "id", _sending } });
        ShowState();
    }

    public void CloseForExit()
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (Busy && !_exiting && MessageBox.Show(this, "文件还没有发完，确定要停止发送吗？", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            e.Cancel = true;
        base.OnClosing(e);
    }

    // Called on the UI thread with what the sending process said.
    public void Heard(Dictionary<string, object> said)
    {
        if (_closed) return;
        if (said == null)
        {
            _log("send: the sending process ended");
            if (_engine != null) _engine.Dispose();
            _engine = null;
            _devices.Items.Clear();
            _shy = 0;
            if (Busy) Finish(SendText.Failure("failed", "broken", _target.Name), "Warning");
            if (_engineStarts < 3) StartEngine();
            ShowState();
            return;
        }
        switch (SendText.Text(said, "event"))
        {
            case "peer":
            case "peer_gone":
                UpdateDevice(said);
                break;
            case "unwilling":
                _shy = (int)SendText.Number(said, "count");
                break;
            case "send":
                if (Busy && SendText.Text(said, "id") == _sending) Sent(said);
                break;
            case "fatal":
                _log("send: " + SendText.Text(said, "detail"));
                Notice("发送程序出错，请查看日志。", "Warning");
                break;
        }
        ShowState();
    }

    private void UpdateDevice(Dictionary<string, object> said)
    {
        string id = SendText.Text(said, "id");
        if (string.IsNullOrEmpty(id)) return;
        Device old = _devices.Items.Cast<Device>().FirstOrDefault(d => d.Id == id);
        if (SendText.Text(said, "event") == "peer_gone")
        {
            if (old != null) _devices.Items.Remove(old);
            return;
        }
        var device = new Device {
            Id = id, Name = SendText.Text(said, "name") ?? "未命名设备",
            Kind = SendText.Kind(SendText.Text(said, "model"))
        };
        if (old != null)
        {
            if (old.Name == device.Name && old.Kind == device.Kind) return;
            int index = _devices.Items.IndexOf(old);
            bool selected = old == _devices.SelectedItem;
            _devices.Items[index] = device;
            if (selected) _devices.SelectedItem = device;
        }
        else
        {
            _devices.Items.Add(device);
            if (_devices.Items.Count == 1 && !Busy) _devices.SelectedIndex = 0;
        }
    }

    private void Sent(Dictionary<string, object> said)
    {
        string state = SendText.Text(said, "state");
        long done = SendText.Number(said, "done");
        long total = SendText.Number(said, "total");
        switch (state)
        {
            case "asking":
                if (!_cancelling) TransferState("等待对方接受", "请在 " + _target.Name + " 上点「接受」。");
                return;
            case "sending":
                if (_cancelling) return;
                if (_accepted == null) _accepted = Stopwatch.StartNew();
                _progress.Value = total > 0 ? Math.Min(1000, Math.Max(0, done * 1000.0 / total)) : 0;
                Part<TextBlock>("Percent").Text = (int)(_progress.Value / 10) + "%";
                Part<DockPanel>("Meter").Visibility = Visibility.Visible;
                TransferState("正在发送到 " + _target.Name, SendText.Progress(done, total, _accepted.Elapsed.TotalSeconds));
                return;
            case "finishing":
                if (!_cancelling) TransferState("等待对方保存", _target.Name);
                return;
            case "sent":
                _filesSent = true;
                double seconds = _accepted == null ? 0 : _accepted.Elapsed.TotalSeconds;
                _log("send: done, " + total + " bytes in " + seconds.ToString("0.0") + " s");
                Finish("已发送到 " + _target.Name + "  ·  " + SendText.Size(total) +
                    (seconds > 0 ? "  ·  " + SendText.Duration(seconds) : ""), "Success");
                return;
            default:
                string reason = SendText.Text(said, "reason");
                _log("send: " + state + " " + reason + " " + SendText.Text(said, "detail"));
                Finish(SendText.Failure(state, reason, _target.Name), state == "cancelled" ? "Muted" : "Warning");
                return;
        }
    }

    private void Finish(string text, string brush)
    {
        _sending = null;
        _accepted = null;
        _cancelling = false;
        Part<DockPanel>("Meter").Visibility = Visibility.Collapsed;
        Notice(text, brush);
    }
}

/* DropBridge in Explorer's "Send to" menu. Off until the user asks for it. */
internal static class SendToShortcut
{
    private static string FilePath()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "DropBridge.lnk");
    }

    public static bool Exists()
    {
        return File.Exists(FilePath());
    }

    public static bool Set(bool wanted, out string error)
    {
        error = null;
        try
        {
            if (!wanted)
            {
                File.Delete(FilePath());
                return true;
            }
            string program = TrayApp.AutostartValue().Trim('"');
            Type type = Type.GetTypeFromProgID("WScript.Shell", true);
            object shell = Activator.CreateInstance(type);
            object link = type.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod,
                null, shell, new object[] { FilePath() });
            SetProperty(link, "TargetPath", program);
            SetProperty(link, "Arguments", "--send");
            SetProperty(link, "WorkingDirectory", Path.GetDirectoryName(program));
            SetProperty(link, "Description", "用隔空投送发到 iPhone、iPad 或 Mac");
            link.GetType().InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, link, null);
            return true;
        }
        catch (Exception problem)
        {
            error = (problem.InnerException ?? problem).Message;
            return false;
        }
    }

    private static void SetProperty(object target, string name, object value)
    {
        target.GetType().InvokeMember(name, System.Reflection.BindingFlags.SetProperty, null, target,
            new[] { value });
    }
}
