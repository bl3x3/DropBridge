// PC -> iPhone/iPad/Mac: the tray's send window and the process behind it.
//
// backend\airdrop\sending.py finds receivers and sends; it reads one JSON
// command a line and writes one JSON event a line (see its docstring). It runs
// only while the window is open: looking for receivers keeps Apple devices
// nearby awake.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

/* The sending process. Events arrive on a reader thread. */
internal sealed class SendEngine : IDisposable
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

    public static string Progress(string device, long done, long total, double seconds)
    {
        string text = "正在发送到 " + device + "：" + Size(done) + " / " + Size(total);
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

    public const string HowTo =
        "正在查找附近的设备…\r\n\r\n" +
        "iPhone / iPad：控制中心 → 隔空投送 → 所有人（10 分钟），并保持亮屏。\r\n" +
        "Mac：访达 → 隔空投送 → 允许这些人发现我 → 所有人。";

    public static string Shy(int count)
    {
        return "附近有 " + count + " 台设备没有接受这台电脑，所以没有列出。\r\n\r\n" +
               "多半是它的隔空投送只对联系人开放：请在它上面改成「所有人」（iPhone 10 分钟后会自动改回去），" +
               "保持亮屏，等十几秒。";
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

internal sealed class SendWindow : Form
{
    private sealed class Device
    {
        public string Id;
        public string Name;
        public string Kind;

        public override string ToString()
        {
            return Kind.Length == 0 || Name.IndexOf(Kind, StringComparison.OrdinalIgnoreCase) >= 0
                ? Name : Name + "（" + Kind + "）";
        }
    }

    private readonly Func<SendEngine> _start;
    private readonly Func<string> _linkProblem;
    private readonly Action<string> _log;
    private readonly ListBox _files;
    private readonly ListBox _devices;
    private readonly Label _filesLabel;
    private readonly Label _howTo;
    private readonly Label _status;
    private readonly ProgressBar _progress;
    private readonly Button _send;
    private readonly Button _cancel;
    private readonly Button _add;
    private readonly Button _remove;
    private readonly System.Windows.Forms.Timer _tick;
    private readonly List<string> _paths = new List<string>();
    private SendEngine _engine;
    private int _engineStarts;
    private int _sends;
    private string _sending; // id of the send in progress
    private Device _target;
    private Stopwatch _accepted;
    private bool _filesSent; // the next file added starts a new list
    private int _shy;

    /// <summary>A send is in progress: the link must not be replaced under it.</summary>
    public bool Busy { get { return _sending != null; } }

    /// <param name="start">Starts the sending process and connects it to Heard().</param>
    /// <param name="linkProblem">Why sending cannot work now, or null.</param>
    public SendWindow(Func<SendWindow, SendEngine> start, Func<string> linkProblem, Action<string> log, Icon icon)
    {
        _start = delegate { return start(this); };
        _linkProblem = linkProblem;
        _log = log;
        Text = "DropBridge 发送文件";
        Font = SystemFonts.MessageBoxFont;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        if (icon != null) Icon = icon;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(480, 424);
        AllowDrop = true;

        _filesLabel = new Label { Location = new Point(12, 10), AutoSize = true };
        _files = new ListBox
        {
            IntegralHeight = false, SelectionMode = SelectionMode.MultiExtended, HorizontalScrollbar = true,
        };
        _add = new Button { Text = "添加…", Location = new Point(388, 32), Size = new Size(80, 28) };
        _remove = new Button { Text = "移除", Location = new Point(388, 66), Size = new Size(80, 28) };
        var devicesLabel = new Label { Text = "发给谁", Location = new Point(12, 140), AutoSize = true };
        _devices = new ListBox { IntegralHeight = false };
        _howTo = new Label
        {
            Text = SendText.HowTo, Dock = DockStyle.Fill, Padding = new Padding(8), BorderStyle = BorderStyle.FixedSingle,
            BackColor = SystemColors.Window, ForeColor = SystemColors.GrayText,
        };
        _status = new Label { Location = new Point(12, 300), Size = new Size(456, 42) };
        _progress = new ProgressBar { Location = new Point(12, 346), Size = new Size(456, 18), Maximum = 1000 };
        _send = new Button { Text = "发送", Location = new Point(292, 380), Size = new Size(84, 32) };
        _cancel = new Button { Text = "关闭", Location = new Point(384, 380), Size = new Size(84, 32) };

        _add.Click += delegate { ChooseFiles(); };
        _remove.Click += delegate { RemoveSelected(); };
        _send.Click += delegate { Send(); };
        _cancel.Click += delegate { CancelOrClose(); };
        _devices.SelectedIndexChanged += delegate { ShowState(); };
        _devices.DoubleClick += delegate { Send(); };
        _files.KeyDown += delegate(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete) RemoveSelected();
        };
        DragEnter += delegate(object sender, DragEventArgs e)
        {
            e.Effect = !Busy && e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy : DragDropEffects.None;
        };
        DragDrop += delegate(object sender, DragEventArgs e)
        {
            AddFiles(e.Data.GetData(DataFormats.FileDrop) as string[]);
        };
        // The help text takes the place of the device list while that is empty.
        Controls.AddRange(new Control[]
        {
            _filesLabel, InPanel(new Rectangle(12, 32, 366, 96), _files), _add, _remove, devicesLabel,
            InPanel(new Rectangle(12, 162, 456, 128), _howTo, _devices), _status, _progress, _send, _cancel,
        });
        AcceptButton = _send;
        ResumeLayout(false);
        PerformLayout();

        _tick = new System.Windows.Forms.Timer { Interval = 1000 };
        _tick.Tick += delegate { ShowState(); };
        FormClosed += delegate
        {
            _tick.Dispose();
            if (_engine != null) _engine.Dispose();
            _engine = null;
        };
        Shown += delegate
        {
            StartEngine();
            _tick.Start();
        };
        ShowState();
    }

    /* A list box scales its own height once more on a high-DPI screen and then
     * covers what is below it; inside a panel it can only fill it. */
    private static Panel InPanel(Rectangle bounds, params Control[] controls)
    {
        var panel = new Panel { Bounds = bounds };
        foreach (Control control in controls) control.Dock = DockStyle.Fill;
        panel.Controls.AddRange(controls);
        return panel;
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keys)
    {
        if (keys == (Keys.Control | Keys.V) && Clipboard.ContainsFileDropList())
        {
            var paths = new List<string>();
            foreach (string path in Clipboard.GetFileDropList()) paths.Add(path);
            AddFiles(paths);
            return true;
        }
        return base.ProcessCmdKey(ref message, keys);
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
            _engine = null;
            _log("send: cannot start the sending process: " + error.Message);
            _status.Text = "发送程序启动不了，请看日志。";
        }
    }

    private void ChooseFiles()
    {
        using (var dialog = new OpenFileDialog { Title = "选择要发送的文件", Multiselect = true })
        {
            if (dialog.ShowDialog(this) == DialogResult.OK) AddFiles(dialog.FileNames);
        }
    }

    public void AddFiles(IEnumerable<string> paths)
    {
        if (paths == null || Busy) return;
        bool folder = false;
        foreach (string path in paths)
        {
            if (Directory.Exists(path))
            {
                folder = true;
                continue;
            }
            if (!File.Exists(path)) continue;
            if (_filesSent)
            {
                _filesSent = false;
                _paths.Clear();
                _progress.Value = 0;
                _status.Text = "";
            }
            if (!_paths.Contains(path)) _paths.Add(path);
        }
        ShowFiles();
        if (folder) _status.Text = "文件夹不能直接发送，请先压缩成 zip。";
        ShowState();
    }

    private void RemoveSelected()
    {
        if (Busy) return;
        for (int index = _files.SelectedIndices.Count - 1; index >= 0; index--)
            _paths.RemoveAt(_files.SelectedIndices[index]);
        ShowFiles();
        ShowState();
    }

    private void ShowFiles()
    {
        long total = 0;
        _files.BeginUpdate();
        _files.Items.Clear();
        foreach (string path in _paths)
        {
            long size = 0;
            try { size = new FileInfo(path).Length; }
            catch (Exception) { }
            total += size;
            _files.Items.Add(Path.GetFileName(path) + "   " + SendText.Size(size));
        }
        _files.EndUpdate();
        _filesLabel.Text = _paths.Count == 0
            ? "要发送的文件（可以拖进来，或按 Ctrl+V 粘贴）"
            : "要发送的文件：" + _paths.Count + " 个，共 " + SendText.Size(total);
    }

    private void ShowState()
    {
        if (_files.Items.Count == 0) ShowFiles();
        string problem = Busy ? null : _linkProblem();
        _howTo.Visible = _devices.Items.Count == 0;
        _howTo.Text = problem ?? (_shy > 0 ? SendText.Shy(_shy) : SendText.HowTo);
        _send.Enabled = !Busy && _engine != null && _paths.Count > 0 && _devices.SelectedItem != null;
        _add.Enabled = _remove.Enabled = _devices.Enabled = !Busy;
        _cancel.Text = Busy ? "取消" : "关闭";
    }

    private void Send()
    {
        if (!_send.Enabled) return;
        _target = (Device)_devices.SelectedItem;
        _sending = (++_sends).ToString();
        _accepted = null;
        _progress.Value = 0;
        _status.Text = "正在连接 " + _target.Name + "…";
        _engine.Say(new Dictionary<string, object>
        {
            { "do", "send" }, { "id", _sending }, { "peer", _target.Id }, { "files", _paths.ToArray() },
        });
        _log("send: " + _paths.Count + " file(s) to a " + (_target.Kind.Length > 0 ? _target.Kind : "device"));
        ShowState();
    }

    private void CancelOrClose()
    {
        if (!Busy)
        {
            Close();
            return;
        }
        _status.Text = "正在取消…";
        _engine.Say(new Dictionary<string, object> { { "do", "cancel" }, { "id", _sending } });
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (Busy && e.CloseReason == CloseReason.UserClosing &&
            MessageBox.Show(this, "文件还没有发完，确定要停止发送吗？", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            e.Cancel = true;
        }
        base.OnFormClosing(e);
    }

    /* Called on the UI thread with what the sending process said. */
    public void Heard(Dictionary<string, object> said)
    {
        if (IsDisposed || Disposing) return;
        if (said == null)
        {
            EngineEnded();
            return;
        }
        switch (SendText.Text(said, "event"))
        {
            case "peer":
                AddDevice(SendText.Text(said, "id"), SendText.Text(said, "name"), SendText.Text(said, "model"));
                break;
            case "peer_gone":
                RemoveDevice(SendText.Text(said, "id"));
                break;
            case "unwilling":
                _shy = (int)SendText.Number(said, "count");
                break;
            case "send":
                if (SendText.Text(said, "id") == _sending) Sent(said);
                break;
            case "fatal":
                _log("send: " + SendText.Text(said, "detail"));
                _status.Text = "发送程序出错，请看日志。";
                break;
        }
        ShowState();
    }

    private void EngineEnded()
    {
        _log("send: the sending process ended");
        if (_engine != null) _engine.Dispose();
        _engine = null;
        _devices.Items.Clear();
        if (Busy) Finish(SendText.Failure("failed", "broken", _target.Name));
        // One that keeps ending is not helped by starting it forever.
        if (_engineStarts < 3) StartEngine();
        else _status.Text = "发送程序出错，请关闭这个窗口后重试。";
        ShowState();
    }

    private void AddDevice(string id, string name, string model)
    {
        RemoveDevice(id);
        _devices.Items.Add(new Device { Id = id, Name = name ?? "未命名设备", Kind = SendText.Kind(model) });
        if (_devices.Items.Count == 1 && !Busy) _devices.SelectedIndex = 0;
    }

    private void RemoveDevice(string id)
    {
        for (int index = _devices.Items.Count - 1; index >= 0; index--)
        {
            if (((Device)_devices.Items[index]).Id == id) _devices.Items.RemoveAt(index);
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
                _status.Text = "请在 " + _target.Name + " 上点「接受」…";
                return;
            case "sending":
                if (_accepted == null) _accepted = Stopwatch.StartNew();
                _progress.Value = total > 0 ? (int)Math.Min(1000, done * 1000 / total) : 0;
                _status.Text = SendText.Progress(_target.Name, done, total, _accepted.Elapsed.TotalSeconds);
                return;
            case "finishing":
                _status.Text = "已经发完，正在等 " + _target.Name + " 存好…";
                return;
            case "sent":
                _filesSent = true;
                _progress.Value = 1000;
                double seconds = _accepted == null ? 0 : _accepted.Elapsed.TotalSeconds;
                _log("send: done, " + total + " bytes in " + seconds.ToString("0.0") + " s");
                Finish("已发送到 " + _target.Name + "：" + SendText.Size(total) + "，用时 " +
                       SendText.Duration(seconds) + "。");
                return;
            default:
                string reason = SendText.Text(said, "reason");
                _log("send: " + state + " " + reason + " " + SendText.Text(said, "detail"));
                _progress.Value = 0;
                Finish(SendText.Failure(state, reason, _target.Name));
                return;
        }
    }

    private void Finish(string text)
    {
        _sending = null;
        _accepted = null;
        _status.Text = text;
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
