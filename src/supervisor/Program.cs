// Q5: the user-facing supervisor and tray. One program starts the backend
// processes in order, keeps them alive, reports what happened, and stops them
// cleanly.
//
// Built with the in-box C# compiler (.NET Framework 4.8), so Windows 10/11
// needs no extra runtime. Compiled as winexe: no console window.
//
// Command line (all optional; double-click starts the tray):
//   --root <dir>       package root that contains backend\ (default: parent of backend\)
//   --check [--out f]  validate paths and print the plan, start nothing
//   --smoke <seconds>  start, wait, stop, write data\logs\<session>\smoke.txt
//   --auto-exit <s>    tray test hook: quit cleanly after <s> seconds
//   --autostart-on | --autostart-off
//   --chanseq social|fixed  diagnostic A/B; default remains social
//   --no-tcp-merge       pass -j 0 to awdld; default remains -j 400
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Management;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// Q55: every backend lives in a Windows job object with KILL_ON_JOB_CLOSE, so
// when this process dies - including Stop-Process/TerminateProcess, which run no
// cleanup at all - the OS tears the whole chain down with it. That is what used
// to leave airbridge_radio/awdl_netd/python holding 47900/47901/8771 and made
// the next start fail with "port already in use".
internal static class ChildJob
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct BasicLimit
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public BasicLimit BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string name);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimit info, int length);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    private static IntPtr _job = IntPtr.Zero;

    public static void Ensure()
    {
        if (_job != IntPtr.Zero) return;
        try
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return;
            var info = new ExtendedLimit();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info,
                    System.Runtime.InteropServices.Marshal.SizeOf(typeof(ExtendedLimit))))
            {
                return;
            }
            _job = job;
        }
        catch
        {
        }
    }

    /// <summary>Put a freshly started child under the kill-on-close job.</summary>
    public static void Add(Process process)
    {
        try
        {
            Ensure();
            if (_job != IntPtr.Zero && process != null)
                AssignProcessToJobObject(_job, process.Handle);
        }
        catch
        {
        }
    }
}

/* Milliseconds this process has actually been running. Modern standby suspends
 * desktop programs while DateTime, Stopwatch and even the "unbiased" interrupt
 * time keep counting (checked 2026-12-15: 1.4 h of standby, no difference), so
 * a start that fell asleep half-way looked hours late and a healthy radio
 * looked silent. A long gap between two ticks is also how the tray notices that
 * the PC slept: Windows does not reliably tell desktop programs. */
internal static class AwakeClock
{
    private const int TickMilliseconds = 100;
    // A tick this late was a suspension, not a busy machine.
    private const long GapMilliseconds = 15000;
    private static long _total;
    private static int _gaps;

    static AwakeClock()
    {
        var ticker = new Thread(delegate()
        {
            Stopwatch watch = Stopwatch.StartNew();
            long last = 0;
            while (true)
            {
                Thread.Sleep(TickMilliseconds);
                long now = watch.ElapsedMilliseconds;
                bool slept;
                long credit = Credit(now - last, out slept);
                last = now;
                Interlocked.Add(ref _total, credit);
                if (slept) Interlocked.Increment(ref _gaps);
            }
        });
        ticker.IsBackground = true;
        ticker.Priority = ThreadPriority.AboveNormal;
        ticker.Start();
    }

    /// <summary>How much of the time between two ticks counts as running.</summary>
    public static long Credit(long elapsed, out bool slept)
    {
        slept = elapsed >= GapMilliseconds;
        return slept ? TickMilliseconds : elapsed;
    }

    public static long Milliseconds
    {
        get { return Interlocked.Read(ref _total); }
    }

    /// <summary>Grows by one each time this process was suspended.</summary>
    public static int Gaps
    {
        get { return Thread.VolatileRead(ref _gaps); }
    }
}

internal sealed class LogSink
{
    private readonly object _gate = new object();
    private readonly string _dir;
    private readonly bool _enabled;

    public LogSink(string dir, bool enabled)
    {
        _dir = dir;
        _enabled = enabled;
        if (_enabled) Directory.CreateDirectory(dir);
    }

    public string DirectoryPath { get { return _dir; } }

    public void Write(string name, string line)
    {
        if (!_enabled) return;
        lock (_gate)
        {
            try
            {
                string path = Path.Combine(_dir, name + ".log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 5 * 1024 * 1024)
                {
                    string rotated = path + ".1";
                    if (File.Exists(rotated)) File.Delete(rotated);
                    File.Move(path, rotated);
                }
                File.AppendAllText(path,
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch (IOException)
            {
                // A full disk must not take the supervisor down.
            }
            catch (UnauthorizedAccessException)
            {
                // Nor a read-only or locked log file: this runs on the
                // children's output callbacks (thread pool), where an escaping
                // exception would end the whole tray.
            }
        }
    }
}

internal sealed class Child
{
    public readonly string Name;
    public readonly ManualResetEventSlim Ready = new ManualResetEventSlim(false);
    private readonly string _exe;
    private readonly string _arguments;
    private readonly Dictionary<string, string> _environment;
    private readonly string _workdir;
    private readonly string _needle;
    private readonly LogSink _log;
    private readonly Action<string> _lineSeen;
    public Action<string> ProtocolOutput;
    private Process _process;
    private readonly object _inputLock = new object();
    private long _lastOutputAwake = AwakeClock.Milliseconds;
    private volatile bool _sawOutput;

    /// <summary>
    /// When this child last printed anything. The radio prints a stats line every
    /// ~5 s even when idle, so silence is the only reliable sign that it is stuck
    /// inside a USB call while still looking alive to the process table.
    /// </summary>
    public double SilentSeconds
    {
        get { return (AwakeClock.Milliseconds - Interlocked.Read(ref _lastOutputAwake)) / 1000.0; }
    }

    public Child(string name, string exe, string arguments,
                 Dictionary<string, string> environment, string workdir,
                 string needle, LogSink log, Action<string> lineSeen = null)
    {
        Name = name;
        _exe = exe;
        _arguments = arguments;
        _environment = environment ?? new Dictionary<string, string>();
        _workdir = workdir;
        _needle = needle;
        _log = log;
        _lineSeen = lineSeen;
    }

    public bool HasExited
    {
        get { return _process == null || _process.HasExited; }
    }

    public bool Start(out string error)
    {
        error = null;
        if (!File.Exists(_exe))
        {
            error = "missing " + _exe;
            return false;
        }
        var start = new ProcessStartInfo(_exe, _arguments)
        {
            WorkingDirectory = _workdir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (KeyValuePair<string, string> pair in _environment)
        {
            // OWL's opt-ins test getenv != NULL, so empty/"0" is not off.
            if (pair.Value == null) start.EnvironmentVariables.Remove(pair.Key);
            else start.EnvironmentVariables[pair.Key] = pair.Value;
        }
        try
        {
            _process = Process.Start(start);
        }
        catch (Exception problem)
        {
            error = problem.Message;
            return false;
        }
        // The radio is NOT put in the kill-on-close job: that would TerminateProcess
        // it mid-transfer and wedge the chip. It watches our process handle
        // instead (AIRBRIDGE_PARENT_PID) and unwinds by itself; if it ever hangs,
        // ReclaimLeftovers() on the next start clears it.
        if (Name != "radio") ChildJob.Add(_process);
        _process.OutputDataReceived += (sender, line) =>
        {
            if (ProtocolOutput == null) OnLine(line.Data);
            else ProtocolOutput(line.Data);
        };
        _process.ErrorDataReceived += (sender, line) => OnLine(line.Data);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        _log.Write(Name, "started pid " + _process.Id + " (" + _exe + " " + _arguments + ")");
        return true;
    }

    private void OnLine(string line)
    {
        if (line == null) return;
        Interlocked.Exchange(ref _lastOutputAwake, AwakeClock.Milliseconds);
        _sawOutput = true;
        _log.Write(Name, line);
        if (_lineSeen != null) _lineSeen(line);
        if (_needle != null && line.IndexOf(_needle, StringComparison.Ordinal) >= 0)
        {
            Ready.Set();
        }
    }

    /// <summary>
    /// Send one ASCII decision or maintenance command to the receiver.
    /// </summary>
    public bool SendLine(string line)
    {
        try
        {
            if (_process == null || _process.HasExited) return false;
            lock (_inputLock)
            {
                _process.StandardInput.WriteLine(line);
                _process.StandardInput.Flush();
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Silence that means the child is stuck before its first line.</summary>
    public const string SilentStartMarker = "printed nothing";

    public bool WaitReady(int timeoutMilliseconds, out string error)
    {
        return WaitReady(timeoutMilliseconds, 0, out error);
    }

    /// <param name="firstOutputMilliseconds">
    /// When non-zero, give up early if the child has not printed a single line by
    /// then. The radio logs "FW ready" (or the boot-retry error) within a second of
    /// starting; a radio that says nothing for 30 s is stuck in a USB call and
    /// would otherwise hold the start for the full 300 s.
    /// </param>
    public bool WaitReady(int timeoutMilliseconds, int firstOutputMilliseconds, out string error)
    {
        error = null;
        // Poll instead of one long wait: a child that dies (or that StopAll
        // kills during an exit) never prints its ready line, and waiting the
        // full timeout for it held the start for up to 300 s.
        long started = AwakeClock.Milliseconds;
        while (!Ready.Wait(100))
        {
            long waited = AwakeClock.Milliseconds - started;
            if (HasExited || waited >= timeoutMilliseconds) break;
            if (firstOutputMilliseconds > 0 && !_sawOutput && waited >= firstOutputMilliseconds)
            {
                error = Name + " " + SilentStartMarker + " for " + (firstOutputMilliseconds / 1000) +
                        " s after starting (USB stuck?)";
                return false;
            }
        }
        if (Ready.IsSet) return true;
        error = HasExited
            ? Name + " exited before it was ready"
            : Name + " not ready after " + (timeoutMilliseconds / 1000) + " s";
        return false;
    }

    public void Stop(int waitMilliseconds)
    {
        if (_process == null) return;
        try
        {
            if (!_process.HasExited)
            {
                // Ask the radio to unwind first (see the radio's stop event):
                // killing it mid-transfer wedges the chip until a replug.
                if (Name == "radio") Supervisor.SignalRadioStop();
                if (Name == "radio") _process.WaitForExit(15000);
                if (!_process.HasExited)
                {
                    _process.Kill();
                    _process.WaitForExit(waitMilliseconds);
                }
            }
            _log.Write(Name, "stopped (exit " + _process.ExitCode + ")");
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}

// One instance per receiver. Old pipe callbacks can never reset the state
// of a replacement process. The receiver reports absolute counts in order.
internal sealed class ReceiveActivity
{
    private readonly object _gate = new object();
    private int _active, _waiting;
    private string _pauseId;
    private bool _paused;
    private bool _stalled;
    private volatile bool _discoveryDegraded;
    private DateTime _last, _ended;

    public bool Busy { get { lock (_gate) return _active > 0; } }
    public bool Protected { get { lock (_gate) return _active > 0 || _waiting > 0; } }
    public bool DiscoveryDegraded { get { return _discoveryDegraded; } }

    public void Touch(DateTime now)
    {
        lock (_gate) if (now > _last) _last = now;
    }

    // Called only on a worker. The receiver checks for new requests and
    // closes admission under the same lock before acknowledging a restart.
    public Action Pause(Func<string, bool> send)
    {
        string id = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            if (Protected || _pauseId != null) return null;
            _pauseId = id;
            _paused = false;
        }
        bool sent = send("pause " + id);
        Action resume = delegate { send("resume " + id); };
        lock (_gate)
        {
            if (sent && _pauseId == id) Monitor.Wait(_gate, 2000);
            _pauseId = null;
            if (_paused && !Protected) return resume;
        }
        if (sent) resume(); // Also undo an acknowledgement that arrived late.
        return null;
    }

    public bool Read(string line, DateTime now)
    {
        if (line == null)
        {
            lock (_gate)
            {
                _active = _waiting = 0;
                _pauseId = null;
                _paused = false;
                Monitor.PulseAll(_gate);
                _stalled = false;
                _discoveryDegraded = false;
                _last = _ended = DateTime.MinValue;
            }
            return false; // EOF also closes any pending approval dialog.
        }
        var message = SendEngine.Parse(line);
        if (message == null) return false;
        string kind = SendText.Text(message, "event");
        object value;
        if (kind == "paused")
        {
            lock (_gate)
            {
                if (_pauseId != null && SendText.Text(message, "id") == _pauseId)
                {
                    _paused = message.TryGetValue("idle", out value) && object.Equals(value, true);
                    _pauseId = null;
                    Monitor.PulseAll(_gate);
                }
            }
            return true;
        }
        if (kind == "waiting")
        {
            lock (_gate)
            {
                if (message.TryGetValue("count", out value) && value is int && (int)value >= 0)
                    _waiting = (int)value;
                if (now > _last) _last = now;
            }
            return true;
        }
        if (kind == "mdns")
        {
            if (message.TryGetValue("degraded", out value) && value is bool)
                _discoveryDegraded = (bool)value;
            return true;
        }
        if (kind != "uploads") return false;
        if (!message.TryGetValue("active", out value) || !(value is int) || (int)value < 0) return true;
        lock (_gate)
        {
            if (_active > 0 && (int)value == 0) _ended = now;
            _active = (int)value;
            if (message.TryGetValue("stalled", out value) && object.Equals(value, true)) _stalled = true;
            if (now > _last) _last = now;
        }
        return true;
    }

    public bool TakeStalled()
    {
        lock (_gate)
        {
            bool result = _stalled;
            _stalled = false;
            return result;
        }
    }

    public double QuietSeconds(DateTime ready, DateTime now)
    {
        lock (_gate)
        {
            if (Protected || ready == DateTime.MinValue || _ended <= ready) return -1;
            return (now - _last).TotalSeconds;
        }
    }
}

internal sealed class Supervisor
{
    // Shared with airbridge_radio.exe: signalling it closes the radio's listener,
    // which makes it take the normal teardown path instead of being killed.
    private static EventWaitHandle _radioStop;

    public static void EnsureRadioStopEvent()
    {
        if (_radioStop == null)
        {
            _radioStop = new EventWaitHandle(false, EventResetMode.ManualReset,
                @"Local\DropBridgeRadioStop");
        }
    }

    public static void SignalRadioStop()
    {
        try
        {
            EnsureRadioStopEvent();
            // Manual-reset: Set alone leaves it signalled; StartAll resets it.
            _radioStop.Set();
        }
        catch
        {
        }
    }

    private readonly int _channel;
    private int _width;
    public readonly string ChannelSequence;
    public readonly bool TcpMerge;
    // PC -> Apple devices: netd also listens on 127.0.0.1:8772 (--no-send: not).
    public static bool AllowSend = true;
    // Receive spatial streams advertised by awdld. The RTL8821CU is 1T1R, so 1
    // is the honest value; --streams 2 exists only to A/B whether the extra
    // advertisement changes what the phone transmits (it is not a fix).
    public static int AwdldStreams = 1;
    public string RadioArguments { get { return _channel + " " + _width; } }
    // RTL8821CU is 1T1R; announcing a second receive stream exceeds the hardware.
    public string AwdldArguments { get { return "-c " + _channel + " -s " + AwdldStreams + " -j " + (TcpMerge ? "400" : "0") + " -v"; } }
    // With a Mac: 80 MHz 20-24 MB/s, 40 MHz 8-10, 20 MHz 4.5-4.9.
    /// <summary>This width ran slowly here: use the next narrower one from the
    /// next radio start until the tray ends. False when it is 20 MHz already.</summary>
    public bool NarrowBand()
    {
        if (_width <= 20) return false;
        _width = _width > 40 ? 40 : 20;
        return true;
    }
    public int Width { get { return _width; } }

    public string BandText { get { return "ch" + _channel + " / " + _width + " MHz"; } }
    private readonly string _root;
    private readonly string _backend;
    private readonly string _data;
    private readonly LogSink _log;
    private readonly List<Child> _children = new List<Child>();
    // _children is changed by start/restart workers and read by the UI-thread
    // watchdog; every access goes through this lock (or a Snapshot()).
    private readonly object _childrenLock = new object();
    // Set once by Shutdown(): a StartAll still running on a worker must not
    // launch further children after the tray has begun to exit.
    private bool _shutdown;
    public readonly Settings Prefs;
    private volatile string _received;
    private volatile string _pendingFolder;
    private volatile string _activeName;
    public bool SettingsPending { get { return _pendingFolder != null || _activeName != Prefs.DeviceName; } }
    public string ActiveName { get { return _activeName; } }
    public string RequestedFolder { get { return _pendingFolder ?? _received; } }
    public volatile bool Running;
    public string LastError = "";

    public Supervisor(string root, string sessionStamp, bool prepareDirectories,
                      int channel = 149, int width = 80, string dataDirectory = null,
                      string channelSequence = "social", bool tcpMerge = true)
    {
        if (channelSequence != "social" && channelSequence != "fixed")
            throw new ArgumentException("chanseq must be social or fixed");
        _root = root;
        ChannelSequence = channelSequence;
        TcpMerge = tcpMerge;
        _channel = channel;
        _width = width;
        _backend = Path.Combine(root, "backend");
        // Portable layout: the payload lives in <folder>\app\<build>, but the
        // data belongs to the folder itself (<folder>\data) so upgrades and
        // restarts keep the keys, the AirDrop instance id and received files.
        _data = string.IsNullOrEmpty(dataDirectory)
            ? Path.Combine(root, "data")
            : Path.GetFullPath(dataDirectory);
        _log = new LogSink(Path.Combine(_data, "logs", sessionStamp), prepareDirectories);
        Prefs = Settings.Load(_data);
        _activeName = Prefs.DeviceName;
        // Q65: the user may point the received files somewhere else; empty means
        // the portable default inside the package.
        _received = string.IsNullOrWhiteSpace(Prefs.ReceivedFolder)
            ? Path.Combine(_data, "received")
            : Prefs.ReceivedFolder;
        if (prepareDirectories)
        {
            TryCreateDirectory(ReceivedDirectory);
            if (!string.IsNullOrWhiteSpace(Prefs.ReceivedFolder) && !Directory.Exists(_received))
            {
                // A saved folder on a drive that is not there now (removable
                // disk, unmapped share) would make the receiver fail with no
                // hint. Use the default for this session only; the saved
                // choice stays in settings.ini for the next start.
                UnavailableReceivedFolder = _received;
                _received = Path.Combine(_data, "received");
                TryCreateDirectory(_received);
                Log("received folder " + UnavailableReceivedFolder + " unavailable; using " + _received + " for this session");
            }
            Directory.CreateDirectory(Path.Combine(_data, "keys"));
            PruneOldSessions(Path.Combine(_data, "logs"), 10);
        }
    }

    public string ReceivedDirectory { get { return _received; } }
    // Set when the saved received folder could not be used at startup.
    public string UnavailableReceivedFolder { get; private set; }
    public string LogDirectory { get { return _log.DirectoryPath; } }
    public string Root { get { return _root; } }
    // Per-user state (markers, logs) belongs here, not under Root: in the
    // single-exe layout Root is app\<build>, which changes on every upgrade.
    public string DataDirectory { get { return _data; } }

    private Child[] Snapshot()
    {
        lock (_childrenLock) return _children.ToArray();
    }

    private bool HasChild(string name)
    {
        foreach (Child child in Snapshot())
        {
            if (child.Name == name) return true;
        }
        return false;
    }

    /* Q65/Q66: change the folder by restarting only the receiver with a new
     * --outdir. An empty value restores the default.
     * Returns false only when nothing was changed. Once the folder is saved it
     * returns true; a failed receiver restart is then reported in `error` as a
     * warning, because the new folder is already in effect for the next start. */
    public bool SetReceivedFolder(string folder, out string error)
    {
        error = null;
        string clean = Settings.CleanFolder(folder);
        if (clean == null)
        {
            error = "路径无效";
            return false;
        }
        string target = clean.Length == 0 ? Path.Combine(_data, "received") : clean;
        try
        {
            TryCreateDirectory(target);
            // Never truncate a user's file, even if another writer wins the race.
            string probe = Path.Combine(target, Path.GetRandomFileName());
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.DeleteOnClose))
            {
                stream.WriteByte(1);
            }
        }
        catch (Exception problem)
        {
            error = "无法写入：" + problem.Message;
            return false;
        }
        Prefs.SetReceivedFolder(clean);
        _pendingFolder = target;
        ApplyReceiverSettings(out error);
        return true;
    }

    private static void TryCreateDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception)
        {
        }
    }

    public Dictionary<string, string> AwdldEnvironment()
    {
        return new Dictionary<string, string>
        {
            // Apple compares the metric first. An iPhone or Mac runs with
            // 510-541 while AirDrop is in use (65-115 when idle); above that
            // range they follow this PC. The counter is only the starting
            // value: awdld raises it every 3.1 s, which Apple takes as the
            // root's heartbeat (patches/owl-airbridge.patch).
            { "AWDL_ELECTION_METRIC", "1000" },
            { "AWDL_ELECTION_COUNTER", "100000" },
            { "AWDL_CHANSEQ", ChannelSequence == "social" ? "social" : null },
            { "AWDL_FOLLOW_MASTER_SEQ", null },
        };
    }

    /* Latest peer frame rate, parsed from the radio's 5 s "peer frames=N"
     * sample. A transfer at ~800 frames/s is the ~1 MB/s case; the 250-360
     * KB/s runs sit near 200. */
    public double Fps { get; private set; }
    public long FpsSamples { get; private set; }

    /* AWDL mastership: as the sync master the phone uses our all-149 MHz
     * sequence and transfers are ~3x faster. "sync master is now X" is our own
     * election; whether the peers agree is what Followers says. */
    public string SelfAddress { get; private set; }
    public string SyncMaster { get; private set; }

    /* What the peers themselves say, from awdld's 2 s status line ("peers 2 |
     * ... | followers 1 | ..."). Peers that are there but do not follow us
     * listen in other slots than we send in: that is what made an iPhone stop
     * listing this PC after a transfer. */
    public int Peers { get; private set; }
    public int Followers { get; private set; }
    private long _ignoredSince = -1;

    /// <summary>Awake seconds during which peers were around and none followed us.</summary>
    public double IgnoredSeconds
    {
        get
        {
            long since = Interlocked.Read(ref _ignoredSince);
            return since < 0 ? 0 : (AwakeClock.Milliseconds - since) / 1000.0;
        }
    }

    /// <summary>A new address would disturb nobody: either there is no peer, or
    /// the peers have not followed this PC for 15 seconds.</summary>
    public bool NobodyUsesTheLink { get { return Peers == 0 || IgnoredSeconds >= 15; } }

    private static int NumberAfter(string line, string marker)
    {
        int at = line.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return -1;
        int value = 0, digits = 0;
        for (int i = at + marker.Length; i < line.Length && char.IsDigit(line[i]) && digits < 6; i++, digits++)
            value = value * 10 + (line[i] - '0');
        return digits == 0 ? -1 : value;
    }

    internal void OnPeerStatus(string line)
    {
        int peers = NumberAfter(line, "peers "), followers = NumberAfter(line, "| followers ");
        if (peers < 0 || followers < 0) return;
        Peers = peers;
        Followers = followers;
        if (peers == 0 || followers > 0) Interlocked.Exchange(ref _ignoredSince, -1);
        else Interlocked.CompareExchange(ref _ignoredSince, AwakeClock.Milliseconds, -1);
    }

    private void ForgetPeers()
    {
        Peers = 0;
        Followers = 0;
        SelfAddress = null;
        SyncMaster = null;
        Interlocked.Exchange(ref _ignoredSince, -1);
    }

    public bool LostMastership
    {
        get
        {
            return !string.IsNullOrEmpty(SelfAddress) && !string.IsNullOrEmpty(SyncMaster) &&
                   !string.Equals(SelfAddress, SyncMaster, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void OnChildLine(string line)
    {
        const string peerMarker = "peer frames=";
        int at = line.IndexOf(peerMarker, StringComparison.Ordinal);
        if (at >= 0)
        {
            int start = at + peerMarker.Length;
            int end = line.IndexOf(' ', start);
            string value = end < 0 ? line.Substring(start) : line.Substring(start, end - start);
            int frames;
            if (int.TryParse(value, out frames))
            {
                Fps = frames / 5.0; // Compatibility with old radio builds.
                const string fpsMarker = " fps=";
                int fpsAt = line.IndexOf(fpsMarker, StringComparison.Ordinal);
                if (fpsAt >= 0)
                {
                    int fpsStart = fpsAt + fpsMarker.Length;
                    int fpsEnd = line.IndexOf(' ', fpsStart);
                    string fpsValue = fpsEnd < 0 ? line.Substring(fpsStart)
                        : line.Substring(fpsStart, fpsEnd - fpsStart);
                    double measured;
                    if (double.TryParse(fpsValue, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out measured)) Fps = measured;
                }
                FpsSamples++;
            }
            return;
        }
        const string selfMarker = "AWDL address ";
        at = line.IndexOf(selfMarker, StringComparison.Ordinal);
        if (at >= 0)
        {
            SelfAddress = AddressAfter(line, at + selfMarker.Length);
            return;
        }
        const string masterMarker = "sync master is now ";
        at = line.IndexOf(masterMarker, StringComparison.Ordinal);
        if (at >= 0)
        {
            SyncMaster = AddressAfter(line, at + masterMarker.Length);
            return;
        }
        OnPeerStatus(line);
    }

    private static string AddressAfter(string line, int start)
    {
        if (start >= line.Length) return null;
        int end = line.IndexOf(' ', start);
        string value = end < 0 ? line.Substring(start) : line.Substring(start, end - start);
        value = value.Trim().TrimEnd(',');
        return value.Length == 17 ? value : null;
    }

    public void Log(string message)
    {
        _log.Write("supervisor", message);
    }

    public bool AllAlive
    {
        get
        {
            Child[] children = Snapshot();
            if (children.Length == 0) return false;
            foreach (Child child in children)
            {
                if (child.HasExited) return false;
            }
            return true;
        }
    }

    private static void PruneOldSessions(string logsRoot, int keep)
    {
        try
        {
            var directories = new List<DirectoryInfo>(new DirectoryInfo(logsRoot).GetDirectories());
            if (directories.Count <= keep) return;
            directories.Sort((left, right) => right.CreationTimeUtc.CompareTo(left.CreationTimeUtc));
            for (int index = keep; index < directories.Count; index++)
            {
                try { directories[index].Delete(true); } catch (IOException) { }
            }
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private string RadioPath() { return Path.Combine(_backend, "airbridge_radio.exe"); }
    private string BridgePath() { return Path.Combine(_backend, "radio_pipe_bridge.exe"); }
    private string NetdPath() { return Path.Combine(_backend, "awdl_netd.exe"); }
    private string AwdldPath() { return Path.Combine(_backend, "awdld.exe"); }
    private string PythonPath() { return Path.Combine(_backend, "python", "python.exe"); }
    private string ReceiverPath() { return Path.Combine(_backend, "airdrop", "receiving.py"); }
    private string AddressFile() { return Path.Combine(_data, "awdl_netd.addr"); }

    public List<string> Validate()
    {
        var missing = new List<string>();
        foreach (string path in new[]
                 {
                     RadioPath(), BridgePath(), NetdPath(), AwdldPath(),
                     ReceiverPath(), Path.Combine(_backend, "airdrop", "receiver.py"),
                     Path.Combine(_backend, "airdrop", "dropbridge_identity.py"),
                     Path.Combine(_backend, "python", "Lib", "site-packages", "OpenSSL", "SSL.py"),
                     Path.Combine(_backend, "python", "Lib", "site-packages", "typing_extensions.py"),
                     SendScriptPath(), PythonPath(),
                 })
        {
            if (!File.Exists(path)) missing.Add(path);
        }
        return missing;
    }

    public string Plan()
    {
        var text = new StringBuilder();
        text.AppendLine("root: " + _root);
        text.AppendLine("logs: " + LogDirectory);
        text.AppendLine("radio: " + RadioPath() + " " + RadioArguments);
        text.AppendLine("bridge: " + BridgePath());
        text.AppendLine("netd: " + NetdPath() + "  [AWDL_NETD_MDNS_PROXY=1]" +
                        (AllowSend ? "  [AWDL_NETD_OUTBOUND=8772: PC -> phone]" : ""));
        text.AppendLine("awdld: " + AwdldPath() + " " + AwdldArguments);
        text.AppendLine("tcp_merge: " + (TcpMerge ? "on (join_us=400)" : "off (join_us=0)"));
        text.AppendLine("streams: " + AwdldStreams + (AwdldStreams == 1 ? " (honest for 1T1R)" : " (A/B only)"));
        text.AppendLine("chanseq: " + ChannelSequence + " [slot 8=" +
            (ChannelSequence == "social" ? "6" : _channel.ToString()) + "]");
        foreach (var pair in AwdldEnvironment())
            text.AppendLine("  " + pair.Key + "=" + (pair.Value ?? "<unset>"));
        text.AppendLine("receiver: " + PythonPath() + " -u " + ReceiverPath());
        text.AppendLine("device: " + Prefs.DeviceName + " (beacon " + (Prefs.Beacon ? "on" : "off") + ")");
        foreach (string problem in Validate()) text.AppendLine("MISSING: " + problem);
        return text.ToString();
    }

    /* Quote one argument for the MSVC/CommandLineToArgvW rules. A plain
     * "\"" + path + "\"" breaks on a trailing backslash (a drive root such as
     * D:\ turns the closing quote into \"), and on embedded quotes. */
    internal static string QuoteArgument(string value)
    {
        value = value ?? "";
        var text = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }
            if (c == '"')
            {
                text.Append('\\', slashes * 2 + 1);
                text.Append('"');
            }
            else
            {
                text.Append('\\', slashes);
                text.Append(c);
            }
            slashes = 0;
        }
        text.Append('\\', slashes * 2);
        text.Append('"');
        return text.ToString();
    }

    /// <summary>Another program holds the sending proxy's port.</summary>
    public volatile bool SendBlocked;

    /// <summary>Starts the sending process of the send window.</summary>
    public SendEngine NewSendEngine(Action<Dictionary<string, object>> handler)
    {
        return new SendEngine(PythonPath(), SendScriptPath(), Path.Combine(_data, "keys"),
            ActiveName, delegate(string line) { _log.Write("send", line); }, handler);
    }

    private string SendScriptPath() { return Path.Combine(_backend, "airdrop", "sending.py"); }

    public event Action<Child, string> ReceiverEvent;

    public bool ForgetTrusted()
    {
        foreach (Child child in Snapshot())
            if (child.Name == "receiver") return child.SendLine("forget");
        return false;
    }

    private Child NewReceiver()
    {
        ActivateSettings();
        string folder = ReceivedDirectory;
        var activity = new ReceiveActivity();
        _activity = activity;
        var child = new Child("receiver", PythonPath(),
            // "--name=value": a name that starts with "-" (e.g. "-PC") would
            // otherwise be read by argparse as an option and stop the receiver.
            "-u " + QuoteArgument(ReceiverPath()) + " --name=" + QuoteArgument(ActiveName) +
            " --listen 127.0.0.1" +
            " --mdns-address-file " + QuoteArgument(AddressFile()) +
            " --outdir " + QuoteArgument(folder) +
            " --keys " + QuoteArgument(Path.Combine(_data, "keys")),
            new Dictionary<string, string> { { "PYTHONUNBUFFERED", "1" } },
            _root, "receiving as", _log, delegate(string line) { OnReceiverLine(activity, folder, line); });
        // Incoming names may span log lines. Only the dedicated JSON stream
        // can ask the user for a decision. Replies go to the originating process.
        child.ProtocolOutput = delegate(string line)
        {
            if (activity.Read(line, DateTime.UtcNow)) return;
            Action<Child, string> handler = ReceiverEvent;
            if (handler != null) handler(child, line);
        };
        return child;
    }

    private volatile ReceiveActivity _activity = new ReceiveActivity();
    public Action PauseReceiver()
    {
        foreach (Child child in Snapshot())
            if (child.Name == "receiver" && !child.HasExited)
                return _activity.Pause(child.SendLine);
        return delegate { };
    }
    public bool ReceiveProtected { get { return _activity.Protected; } }
    public bool Uploading { get { return _activity.Busy; } }
    public bool DiscoveryDegraded { get { return _activity.DiscoveryDegraded; } }
    public bool TakeStalled() { return _activity.TakeStalled(); }
    public double QuietSeconds(DateTime ready) { return _activity.QuietSeconds(ready, DateTime.UtcNow); }

    /// <summary>Raised on the receiver's reader thread with the stored file's path.</summary>
    public event Action<string> FileStored;

    /* The receiver names each file it has finished writing, percent-encoded:
     *     2026-12-15 22:00:00,123 INFO @stored IMG_0001.HEIC
     * Watching the folder instead announced every download and temporary file of
     * whoever else writes to it. Part of the name comes from the sender, so only
     * a plain name that exists in the received folder counts. */
    private const string StoredMarker = " INFO @stored ";

    public static string StoredName(string line)
    {
        int at = line.IndexOf(StoredMarker, StringComparison.Ordinal);
        // The marker follows the time stamp; further in it is part of a name.
        if (at < 0 || at > 30) return null;
        string name = Uri.UnescapeDataString(line.Substring(at + StoredMarker.Length).Trim());
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return name;
    }

    private void OnReceiverLine(ReceiveActivity activity, string folder, string line)
    {
        string stored = StoredName(line);
        if (stored != null)
        {
            string path = Path.Combine(folder, stored);
            Action<string> handler = FileStored;
            if (handler != null && File.Exists(path)) handler(path);
            return;
        }
        if (line.IndexOf("connection from", StringComparison.Ordinal) >= 0 ||
            line.IndexOf("\"POST /Ask ", StringComparison.Ordinal) >= 0 ||
            line.IndexOf("\"POST /Discover ", StringComparison.Ordinal) >= 0)
        {
            activity.Touch(DateTime.UtcNow);
        }
    }

    public List<string> DeadNames()
    {
        var names = new List<string>();
        foreach (Child child in Snapshot())
        {
            if (child.HasExited) names.Add(child.Name);
        }
        return names;
    }

    /// <summary>Seconds since the named child last wrote a line, or -1 if unknown.</summary>
    public double SilentSeconds(string name)
    {
        foreach (Child child in Snapshot())
        {
            if (child.Name != name) continue;
            if (child.HasExited) return -1;
            return child.SilentSeconds;
        }
        return -1;
    }

    /// <summary>
    /// Apply a name change by restarting only the receiver. Its stdin handles
    /// approval and trust commands, not configuration changes.
    /// </summary>
    public bool RenameReceiver(string name, out string error)
    {
        Prefs.SetDeviceName(name);
        return ApplyReceiverSettings(out error);
    }

    private void ActivateSettings()
    {
        if (_pendingFolder != null)
        {
            _received = _pendingFolder;
            UnavailableReceivedFolder = null;
            _pendingFolder = null;
        }
        _activeName = Prefs.DeviceName;
    }

    // All callers are serialized by the tray's start gate. Keep the old
    // destination and sender name in use until admission is closed.
    public bool ApplyReceiverSettings(out string error)
    {
        error = null;
        if (!SettingsPending) return true;
        if (ReceiveProtected) return false;
        if (!HasChild("receiver"))
        {
            ActivateSettings();
            return true;
        }
        Action resume = PauseReceiver();
        if (resume == null) return false;
        if (!RestartReceiver(out error))
        {
            resume();
            error = "设置已保存，但接收端重启失败：" + error;
            return false;
        }
        Log("receiver settings applied: " + ActiveName + " -> " + ReceivedDirectory);
        return true;
    }

    // The receiver is the only backend that can be replaced without touching the
    // radio (which needs ~6 s to re-initialise). Any other death still means a
    // full restart.
    public bool RestartReceiver(out string error)
    {
        // Rename / folder changes call this while the old receiver is alive; it
        // holds the listen and mDNS ports, so it must be gone before the new one
        // starts. (A dead receiver makes Stop a no-op.)
        var old = new List<Child>();
        lock (_childrenLock)
        {
            for (int index = _children.Count - 1; index >= 0; index--)
            {
                if (_children[index].Name != "receiver") continue;
                old.Add(_children[index]);
                _children.RemoveAt(index);
            }
        }
        foreach (Child child in old) child.Stop(5000);
        Child receiver = NewReceiver();
        lock (_childrenLock)
        {
            if (_shutdown)
            {
                error = "shutting down";
                return false;
            }
            _children.Add(receiver);
            if (!receiver.Start(out error)) return false;
        }
        if (!receiver.WaitReady(60000, out error)) return false;
        Running = true;
        return true;
    }

    // A stale instance holding a port is the most common start failure; report
    // it before the radio is touched instead of after its init.
    private static string PortProblem()
    {
        var ports = new List<int> { 47900, 47901, 8771, 15353 };
        // 8772, the sending proxy, is left out: without it only sending fails,
        // and the send window says so. Receiving must not wait for it.
        foreach (int port in ports)
        {
            try
            {
                if (port == 15353)
                {
                    // netd binds the local mDNS proxy as UDP 127.0.0.1:15353;
                    // a TCP probe would miss a stale UDP holder.
                    var udp = new System.Net.Sockets.UdpClient(
                        new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, port));
                    udp.Close();
                    continue;
                }
                var listener = new System.Net.Sockets.TcpListener(
                    System.Net.IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
            }
            catch (System.Net.Sockets.SocketException problem)
            {
                // Nothing listens on a port WinNAT has reserved; bind just gets
                // WSAEACCES. Retrying never helps, reserving the ports does.
                if (problem.SocketErrorCode == System.Net.Sockets.SocketError.AccessDenied &&
                    PortReservation.Covers(port))
                {
                    return "port " + port + " is " + PortReservation.ReservedMarker +
                           " (Hyper-V/WSL/Docker WinNAT)";
                }
                return "port " + port + " is already in use (another DropBridge instance?)";
            }
        }
        return null;
    }

    /// <summary>
    /// Kill leftover backends from a previous run that died abruptly. Only
    /// processes whose executable sits under our own package root qualify, so a
    /// user's unrelated program on the same port can never be touched.
    /// Returns how many were reclaimed.
    /// </summary>
    public int ReclaimLeftovers()
    {
        int killed = 0;
        try
        {
            using (var searcher = new ManagementObjectSearcher(
                       "SELECT ProcessId, ExecutablePath FROM Win32_Process WHERE Name IN " +
                       "('airbridge_radio.exe','radio_pipe_bridge.exe','awdl_netd.exe','awdld.exe','python.exe')"))
            {
                string root = Path.GetFullPath(_root).TrimEnd('\\') + "\\";
                foreach (ManagementObject item in searcher.Get())
                {
                    string path = item["ExecutablePath"] as string;
                    if (string.IsNullOrEmpty(path)) continue;
                    if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    int pid = Convert.ToInt32(item["ProcessId"], CultureInfo.InvariantCulture);
                    try
                    {
                        Process leftover = Process.GetProcessById(pid);
                        leftover.Kill();
                        leftover.WaitForExit(3000);
                        killed++;
                        Log("reclaimed leftover " + Path.GetFileName(path) + " pid " + pid);
                    }
                    catch
                    {
                    }
                }
            }
            if (killed > 0) Thread.Sleep(1500);
        }
        catch
        {
        }
        return killed;
    }

    public bool StartAll(int readyTimeoutSeconds, out string error)
    {
        error = null;
        EnsureRadioStopEvent();
        ChildJob.Ensure();
        string busy = PortProblem();
        if (busy != null)
        {
            // A previous run that was killed outright leaves backends holding
            // 47900/47901/8771/15353. Reclaim only our own package's processes,
            // then look again before declaring failure.
            int reclaimed = ReclaimLeftovers();
            if (reclaimed > 0) busy = PortProblem();
        }
        if (busy != null)
        {
            error = busy;
            return false;
        }
        List<string> missing = Validate();
        if (missing.Count > 0)
        {
            error = "missing files: " + string.Join(", ", missing.ToArray());
            return false;
        }
        if (File.Exists(AddressFile())) File.Delete(AddressFile());
        _log.Write("supervisor", "start chain root=" + _root + " args=" + RadioArguments +
            " chanseq=" + ChannelSequence + " join_us=" + (TcpMerge ? "400" : "0"));

        // warn keeps the radio log quiet; AIRBRIDGE_RADIO_LOG=info turns on the
        // per-5-s link counters (rx cb/crc) used when diagnosing a transfer.
        string radioLevel = Environment.GetEnvironmentVariable("AIRBRIDGE_RADIO_LOG");
        if (string.IsNullOrEmpty(radioLevel)) radioLevel = "warn";
        var radio = new Child("radio", RadioPath(), RadioArguments,
            new Dictionary<string, string>
            {
                { "AIRBRIDGE_LOG_LEVEL", radioLevel },
                // Keep the 5 s link counters at warn level so the rate watchdog
                // works without the per-frame noise info level produces.
                { "AIRBRIDGE_LINK_STATS", "1" },
                // The advertised sequence keeps the social channel (6) in slot
                // 8 so an iPhone accepts it; the firmware fast path makes that
                // cross-band hop ~2 ms instead of ~90 ms.
                { "AIRBRIDGE_FASTRETUNE_FW", "2" },
                // The radio watches this process and stops cleanly when it dies,
                // even when that death is a force kill (Q55).
                { "AIRBRIDGE_PARENT_PID",
                  System.Diagnostics.Process.GetCurrentProcess().Id.ToString() },
            },
            _root, "listening on 127.0.0.1:47900", _log, OnChildLine);
        var chain = new List<Child> { radio };
        chain.AddRange(NewLink());
        lock (_childrenLock)
        {
            if (_shutdown)
            {
                error = "shutting down";
                return false;
            }
            // The event is manual-reset and the previous StopAll left it
            // signalled; a new radio would see it at once and close its
            // listener. Reset under the lock so an exit that has already
            // signalled it is never undone.
            _radioStop.Reset();
            _children.Clear();
            _children.AddRange(chain);
        }
        if (!StartInOrder(chain, readyTimeoutSeconds, out error))
        {
            StopAll();
            return false;
        }
        Running = true;
        return true;
    }

    // Everything but the radio, in start order.
    private List<Child> NewLink()
    {
        ForgetPeers();
        var bridge = new Child("bridge", BridgePath(), "",
            null, _root, "waiting for awdld", _log);
        var netd = new Child("netd", NetdPath(), "",
            new Dictionary<string, string>
            {
                { "AWDL_NETD_MDNS_PROXY", "1" },
                { "AWDL_NETD_ADDR_FILE", AddressFile() },
                { "AWDL_NETD_OUTBOUND", AllowSend ? "8772" : null },
            }, _root, "waiting for awdld", _log, delegate(string line)
            {
                if (line.Contains("outbound proxy cannot listen")) SendBlocked = true;
                else if (line.Contains("outbound proxy on ")) SendBlocked = false;
            });
        // As the AWDL sync master the phone keeps its data in our 149 MHz slots
        // and throughput roughly doubles; as a slave it only uses ~2/16 slots.
        var awdld = new Child("awdld", AwdldPath(), AwdldArguments, AwdldEnvironment(),
            _root, "host interface", _log, OnChildLine);
        return new List<Child> { bridge, netd, awdld, NewReceiver() };
    }

    private bool StartInOrder(List<Child> chain, int readyTimeoutSeconds, out string error)
    {
        error = null;
        int timeout = readyTimeoutSeconds * 1000;
        foreach (Child child in chain)
        {
            lock (_childrenLock)
            {
                // StopAll (exit, or another restart) may have taken the chain
                // away while we waited for the previous child; do not start
                // the rest behind its back.
                if (_shutdown || !_children.Contains(child))
                {
                    error = "start cancelled";
                    return false;
                }
                if (!child.Start(out error)) return false;
            }
            if (child.Name == "receiver" && !WaitAddressFile(chain, child, timeout, out error)) return false;
            int childTimeout = child.Name == "awdld" ? Math.Max(timeout, 90000) : timeout;
            int firstOutput = 0;
            if (child.Name == "radio")
            {
                // A firmware boot failure retries for ~80 s before the next
                // attempt; 180 s ran out mid-retry once.
                childTimeout = Math.Max(childTimeout, 300000);
                // ...but that retry path logs within seconds. Total silence is
                // a radio stuck before its first USB transfer completes.
                firstOutput = 30000;
            }
            if (!child.WaitReady(childTimeout, firstOutput, out error)) return false;
        }
        return true;
    }

    private bool WaitAddressFile(List<Child> chain, Child receiver, int timeoutMilliseconds, out string error)
    {
        error = null;
        Child netd = chain.Find(delegate(Child child) { return child.Name == "netd"; });
        long started = AwakeClock.Milliseconds;
        while (!File.Exists(AddressFile()))
        {
            // Same as WaitReady: a dead netd/receiver or an exit must not hold
            // the start for the full timeout.
            if (netd != null && netd.HasExited) error = "netd exited before writing its address file";
            else if (receiver.HasExited) error = "receiver exited before it was ready";
            else if (AwakeClock.Milliseconds - started >= timeoutMilliseconds) error = "awdl_netd address file never appeared";
            else
            {
                lock (_childrenLock)
                {
                    if (_shutdown || !_children.Contains(receiver)) error = "start cancelled";
                }
            }
            if (error != null) return false;
            Thread.Sleep(50);
        }
        return true;
    }

    /// <summary>The radio process is up, so RestartLink can keep it.</summary>
    public bool RadioAlive
    {
        get
        {
            foreach (Child child in Snapshot())
            {
                if (child.Name == "radio") return child.Ready.IsSet && !child.HasExited;
            }
            return false;
        }
    }

    /* Restart everything except the radio: measured 0.3-0.5 s, against 6 s (42 s
     * before the timer fix) for the whole chain. The radio accepts a new client
     * without another bring-up. awdld takes a new random address, so a peer that
     * had stopped listening to the old one starts over; a Mac was connected to
     * the new address 0.4 s later. */
    public bool RestartLink(out string error)
    {
        error = null;
        if (!RadioAlive)
        {
            error = "the radio is not running";
            return false;
        }
        var old = new List<Child>();
        lock (_childrenLock)
        {
            if (_shutdown)
            {
                error = "shutting down";
                return false;
            }
            for (int index = _children.Count - 1; index >= 0; index--)
            {
                if (_children[index].Name == "radio") continue;
                old.Add(_children[index]);
                _children.RemoveAt(index);
            }
        }
        foreach (Child child in old) child.Stop(5000);
        if (File.Exists(AddressFile())) File.Delete(AddressFile());
        List<Child> link = NewLink();
        lock (_childrenLock)
        {
            if (_shutdown)
            {
                error = "shutting down";
                return false;
            }
            _children.AddRange(link);
        }
        // 20 s: a healthy restart takes well under one, and the caller falls
        // back to a full restart.
        if (!StartInOrder(link, 20, out error)) return false;
        Running = true;
        return true;
    }

    public void StopAll()
    {
        Child[] children;
        lock (_childrenLock)
        {
            children = _children.ToArray();
            _children.Clear();
            Running = false;
        }
        for (int index = children.Length - 1; index >= 0; index--)
        {
            children[index].Stop(5000);
        }
    }

    /// <summary>Stop everything and refuse any later start (tray exit).</summary>
    public void Shutdown()
    {
        lock (_childrenLock) _shutdown = true;
        StopAll();
    }
}

internal static class RadioBinding
{
    // One interface only: the Wi-Fi half of the RTL8821CU. MI_00 (Bluetooth) and
    // the composite parent are never named here. WQL treats a backslash as an
    // escape, so the runtime string needs doubled backslashes.
    private const string Pattern = "USB\\\\VID_0BDA&PID_C820&MI_02";

    internal static bool IsAdmin()
    {
        try
        {
            var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Service of the MI_02 interface, "" when present without one, null when absent.</summary>
    internal static string Service()
    {
        try
        {
            using (var searcher = new ManagementObjectSearcher(
                       "SELECT DeviceID, Service FROM Win32_PnPEntity WHERE DeviceID LIKE '" + Pattern + "%'"))
            {
                foreach (ManagementObject item in searcher.Get())
                {
                    string service = item["Service"] as string;
                    return service ?? string.Empty;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    internal static bool Bound(string service)
    {
        return string.Equals(service, "WinUSB", StringComparison.OrdinalIgnoreCase);
    }

    internal static string DriverDirectory(string root)
    {
        string[] candidates =
        {
            Path.Combine(root, "setup", "driver"),
            Path.Combine(root, "driver"),
            Path.Combine(root, "backend", "driver"),
        };
        foreach (string candidate in candidates)
        {
            if (File.Exists(Path.Combine(candidate, "airbridge-winusb.inf"))) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Bind MI_02 to WinUSB, elevating once if needed. Idempotent: when the
    /// interface is already on WinUSB this returns 0 without touching anything.
    /// </summary>
    internal static int Install(string root, bool quiet, string logPath)
    {
        string service = Service();
        if (service == null)
        {
            Log(logPath, "install: MI_02 not present; plug the card in first");
            return 3;
        }
        if (Bound(service))
        {
            Log(logPath, "install: already bound to WinUSB; nothing to do");
            return 0;
        }
        if (!IsAdmin())
        {
            try
            {
                var start = new ProcessStartInfo(Application.ExecutablePath)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    // QuoteArgument, not "\"" + root + "\"": a drive root (E:\)
                    // would turn the closing quote into \" and lose the path.
                    Arguments = "--install-driver" + (quiet ? " --quiet" : string.Empty) +
                                " --root " + Supervisor.QuoteArgument(root) +
                                " --log " + Supervisor.QuoteArgument(logPath),
                };
                using (Process child = Process.Start(start))
                {
                    child.WaitForExit();
                    Log(logPath, "install: elevated helper exit " + child.ExitCode);
                    return child.ExitCode;
                }
            }
            catch (Exception error)
            {
                Log(logPath, "install: elevation refused: " + error.Message);
                return 2;
            }
        }

        string directory = DriverDirectory(root);
        if (directory == null)
        {
            Log(logPath, "install: driver package missing under " + root);
            return 1;
        }
        string inf = Path.Combine(directory, "airbridge-winusb.inf");
        string cer = Path.Combine(directory, "dropbridge-driver.cer");
        if (!File.Exists(cer))
        {
            Log(logPath, "install: certificate missing next to the INF");
            return 1;
        }

        int code = Run("certutil.exe", "-addstore -f Root \"" + cer + "\"", logPath);
        if (code != 0) return 1;
        code = Run("certutil.exe", "-addstore -f TrustedPublisher \"" + cer + "\"", logPath);
        if (code != 0) return 1;
        code = Run("pnputil.exe", "/add-driver \"" + inf + "\" /install", logPath);
        // 259: staged, but a better-ranked driver kept the device. Windows
        // Update's WHQL Realtek driver outranks this self-signed one, so
        // pnputil alone can never take the interface back from it.
        if (code != 0 && code != 259 && code != 3010) return 1;

        service = WaitForService(TimeSpan.FromSeconds(5));
        Log(logPath, "install: after pnputil, MI_02 service=" + (service ?? "<absent>"));
        if (service != null && !Bound(service))
        {
            bool reboot;
            if (UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, HardwareId, inf, InstallFlagForce, out reboot))
            {
                Log(logPath, "install: forced WinUSB onto " + HardwareId + (reboot ? " (reboot requested)" : ""));
            }
            else
            {
                Log(logPath, "install: forced install failed, error " + Marshal.GetLastWin32Error());
            }
            service = WaitForService(TimeSpan.FromSeconds(10));
            Log(logPath, "install: after forced install, MI_02 service=" + (service ?? "<absent>"));
        }
        bool bound = Bound(service);
        if (bound)
        {
            RemoveCompetingPackages(logPath);
            StartUpdateHider(logPath);
        }
        return bound ? 0 : 1;
    }

    private const string HardwareId = @"USB\VID_0BDA&PID_C820&MI_02";
    private const uint InstallFlagForce = 0x00000001;

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(
        IntPtr parent, string hardwareId, string fullInfPath, uint installFlags, out bool rebootRequired);

    // The service shows up a moment after a driver change; poll until it is
    // WinUSB or the time is up, and return whatever is there then.
    private static string WaitForService(TimeSpan limit)
    {
        DateTime deadline = DateTime.UtcNow + limit;
        string service = Service();
        while (!Bound(service) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(500);
            service = Service();
        }
        return service;
    }

    /* Other third-party packages in the driver store that claim MI_02 (in
     * practice Windows Update's Realtek netrtwlanu.inf). While one is staged,
     * plugging the card into another port picks it again, so remove it once
     * WinUSB has the interface. No /force: pnputil refuses a package that is
     * still in use, and Windows Update can always bring it back. */
    private static void RemoveCompetingPackages(string logPath)
    {
        try
        {
            string infDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
            foreach (string path in Directory.GetFiles(infDirectory, "oem*.inf"))
            {
                byte[] bytes = File.ReadAllBytes(path);
                string text = Encoding.Unicode.GetString(bytes) + "\n" + Encoding.ASCII.GetString(bytes);
                if (text.IndexOf(HardwareId, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (text.IndexOf("airbridge-winusb.cat", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                Run("pnputil.exe", "/delete-driver " + Path.GetFileName(path), logPath);
            }
        }
        catch (Exception error)
        {
            Log(logPath, "install: driver store scan failed: " + error.Message);
        }
    }

    // Hiding the Windows Update offer needs a full update search (up to a few
    // minutes), so it runs in its own elevated process and the tray is not kept
    // waiting. The child inherits this helper's elevation: no second UAC.
    private static void StartUpdateHider(string logPath)
    {
        try
        {
            var start = new ProcessStartInfo(Application.ExecutablePath,
                "--hide-driver-update --log " + Supervisor.QuoteArgument(logPath))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            Process.Start(start).Dispose();
        }
        catch (Exception error)
        {
            Log(logPath, "install: could not start the update hider: " + error.Message);
        }
    }

    /* Hide Windows Update's driver offers for this card, as the "Show or hide
     * updates" troubleshooter does. Otherwise the next driver scan installs the
     * Realtek driver again and DropBridge stops seeing the card (it happened on
     * 2026-11-24). Only updates whose hardware id names 0bda:c820 are touched. */
    internal static int HideDriverUpdates(string logPath)
    {
        try
        {
            Type sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
            object session = Activator.CreateInstance(sessionType);
            object searcher = Call(session, "CreateUpdateSearcher");
            object result = Call(searcher, "Search", "IsInstalled=0 and Type='Driver'");
            object updates = Get(result, "Updates");
            int count = (int) Get(updates, "Count");
            int hidden = 0;
            for (int i = 0; i < count; i++)
            {
                object update = Get(updates, "Item", i);
                string hardware;
                try
                {
                    hardware = Get(update, "DriverHardwareID") as string;
                }
                catch (Exception)
                {
                    continue;
                }
                // MI_02 only: Windows Update also offers a Bluetooth driver for
                // MI_00 of the same card, and that one is not ours to hide.
                if (hardware == null || hardware.IndexOf("PID_C820&MI_02", StringComparison.OrdinalIgnoreCase) < 0) continue;
                string title = Get(update, "Title") as string;
                if (!(bool) Get(update, "IsHidden"))
                {
                    update.GetType().InvokeMember("IsHidden", System.Reflection.BindingFlags.SetProperty,
                        null, update, new object[] { true });
                    hidden++;
                }
                Log(logPath, "update: hidden \"" + title + "\" (" + hardware + ")");
            }
            Log(logPath, "update: searched " + count + " driver offers, hid " + hidden);
            return 0;
        }
        catch (Exception error)
        {
            Exception inner = error;
            while (inner is System.Reflection.TargetInvocationException && inner.InnerException != null)
            {
                inner = inner.InnerException;
            }
            Log(logPath, "update: hiding the Realtek driver offer failed: " + inner.GetType().Name + ": " + inner.Message);
            return 1;
        }
    }

    private static object Call(object target, string name, params object[] arguments)
    {
        return target.GetType().InvokeMember(name, System.Reflection.BindingFlags.InvokeMethod,
            null, target, arguments);
    }

    private static object Get(object target, string name, params object[] arguments)
    {
        return target.GetType().InvokeMember(name, System.Reflection.BindingFlags.GetProperty,
            null, target, arguments);
    }

    internal static int Run(string exe, string arguments, string logPath)
    {
        try
        {
            var start = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using (Process process = Process.Start(start))
            {
                // Drain both pipes while the tool runs (see HiddenProcess): reading
                // stdout to EOF first deadlocks once stderr fills its buffer.
                System.Threading.Tasks.Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                System.Threading.Tasks.Task<string> stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(120000))
                {
                    try { process.Kill(); }
                    catch (Exception) { }
                    Log(logPath, exe + " " + arguments + " -> no exit after 120 s, killed");
                    return 1;
                }
                string output = "";
                try
                {
                    System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { stdout, stderr }, 2000);
                    if (stdout.IsCompleted) output += stdout.Result;
                    if (stderr.IsCompleted) output += stderr.Result;
                }
                catch (Exception)
                {
                }
                Log(logPath, exe + " " + arguments + " -> exit " + process.ExitCode);
                foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    Log(logPath, "  " + line.Trim());
                }
                return process.ExitCode;
            }
        }
        catch (Exception error)
        {
            Log(logPath, exe + " failed: " + error.Message);
            return 1;
        }
    }

    internal static void Log(string logPath, string message)
    {
        try
        {
            if (string.IsNullOrEmpty(logPath)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(logPath));
            File.AppendAllText(logPath,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message + Environment.NewLine,
                Encoding.UTF8);
        }
        catch
        {
        }
    }
}

/* Windows reserves "excluded port ranges" inside the dynamic range (49152+) at
 * every boot: WinNAT/HNS (Hyper-V, WSL 2, Docker, Windows Sandbox) takes random
 * blocks of 100 ports, and a reserved port refuses bind() with WSAEACCES although
 * nothing listens on it. The radio (47900) and the awdld <-> awdl_netd IPC
 * (47901) lie below the default range since 2026-11-29, so this now only helps a
 * PC whose dynamic range was set lower. A persistent administered exclusion keeps WinNAT
 * away from the two ports while ordinary programs can still bind them (checked
 * on the user's machine: a port in an administered range binds, one in a WinNAT
 * range fails with AccessDenied). */
internal static class PortReservation
{
    public const int FirstPort = 47900;
    public const int PortCount = 2;
    public const string ReservedMarker = "reserved by Windows";

    public static bool Covers(int port)
    {
        return port >= FirstPort && port < FirstPort + PortCount;
    }

    /// <summary>
    /// Add the administered exclusion, elevating once if needed. If WinNAT holds
    /// the ports right now the add fails, so WinNAT is stopped for the add and
    /// started again (WSL/Docker networking drops for a few seconds).
    /// Returns 0 on success, 2 when elevation was refused, 1 otherwise.
    /// </summary>
    internal static int Reserve(string logPath)
    {
        if (!RadioBinding.IsAdmin())
        {
            try
            {
                var start = new ProcessStartInfo(Application.ExecutablePath)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    Arguments = "--reserve-ports --log " + Supervisor.QuoteArgument(logPath),
                };
                using (Process child = Process.Start(start))
                {
                    child.WaitForExit();
                    RadioBinding.Log(logPath, "reserve: elevated helper exit " + child.ExitCode);
                    return child.ExitCode;
                }
            }
            catch (Exception error)
            {
                RadioBinding.Log(logPath, "reserve: elevation refused: " + error.Message);
                return 2;
            }
        }

        string add = "int ipv4 add excludedportrange protocol=tcp startport=" + FirstPort +
                     " numberofports=" + PortCount + " store=persistent";
        // Free right now (only reserved on some other boot): no need to touch WinNAT.
        if (RadioBinding.Run("netsh.exe", add, logPath) == 0)
        {
            RadioBinding.Log(logPath, "reserve: done without restarting WinNAT");
            return 0;
        }
        int stopped = RadioBinding.Run("net.exe", "stop winnat", logPath);
        int code = RadioBinding.Run("netsh.exe", add, logPath);
        if (stopped == 0) RadioBinding.Run("net.exe", "start winnat", logPath);
        RadioBinding.Run("netsh.exe", "int ipv4 show excludedportrange protocol=tcp", logPath);
        RadioBinding.Log(logPath, "reserve: " + (code == 0 ? "done" : "failed"));
        return code == 0 ? 0 : 1;
    }
}

/* Q59: the notification area is light or dark depending on Settings >
 * Personalisation > Colours ("System mode"), and one set of pixels cannot stay
 * readable on both: black strokes vanish on a dark taskbar, white strokes vanish
 * on a light one. Both variants are embedded as manifest resources at build
 * time (tools\Build-Supervisor.ps1), so the exe stays self-contained and the
 * tray can swap icons when the user changes the system theme. A checkout that
 * built without the art falls back to the icon the exe carries. */
internal static class TrayIcons
{
    // Resources embedded by Build-Supervisor.ps1. The light-taskbar variant is
    // the black line art, and the same file is the exe icon.
    private const string ForLightTaskbar = "tray-light.ico";
    private const string ForDarkTaskbar = "tray-dark.ico";

    public static bool TaskbarIsLight()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                       @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                if (key != null)
                {
                    object value = key.GetValue("SystemUsesLightTheme");
                    if (value != null) return Convert.ToInt32(value) != 0;
                }
            }
        }
        catch (Exception)
        {
        }
        // Windows 11 ships with the light taskbar and that is also the variant
        // the exe carries, so an unreadable key is not a fatal condition.
        return true;
    }

    public static Icon ForTaskbar(bool lightTaskbar, Size size)
    {
        return Load(lightTaskbar ? ForLightTaskbar : ForDarkTaskbar, size);
    }

    /* Q59c/Q73: ask Windows for the physical small-icon size at the active DPI so
     * the tray can select a matching ICO frame instead of stretching 16 px art. */
    public static int SmallIconPixels()
    {
        IntPtr previous = IntPtr.Zero;
        try
        {
            previous = SetThreadDpiAwarenessContext(new IntPtr(PerMonitorAwareV2));
            uint dpi = GetDpiForSystem();
            if (dpi == 0) dpi = 96;
            int pixels = GetSystemMetricsForDpi(SmCxSmIcon, dpi);
            if (pixels > 0) return pixels;
        }
        catch (Exception)
        {
        }
        finally
        {
            if (previous != IntPtr.Zero)
            {
                try { SetThreadDpiAwarenessContext(previous); }
                catch (Exception) { }
            }
        }
        return SystemInformation.SmallIconSize.Width;
    }

    private const int SmCxSmIcon = 49;
    private const int PerMonitorAwareV2 = -4;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private static Icon Load(string name, Size size)
    {
        try
        {
            using (Stream stream = typeof(TrayIcons).Assembly.GetManifestResourceStream(name))
            {
                if (stream == null) return null;
                return new Icon(stream, size);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }
}

internal sealed class TrayApp : ApplicationContext
{
    private readonly Supervisor _supervisor;
    private readonly NotifyIcon _icon;
    private Icon _trayIcon;
    private bool _taskbarLight;
    private int _trayPixels;
    private readonly ToolStripMenuItem _status;
    private readonly ToolStripMenuItem _autostart;
    private readonly System.Windows.Forms.Timer _watchdog;
    private SynchronizationContext _ui;
    private int _slowSamples;
    // This transfer ran at a degraded rate: restart the radio once it is over.
    private bool _slowTransfer;
    private DateTime _lastSlowResetUtc = DateTime.MinValue;
    private bool _masterLogged;
    private bool _ignoredLogged;
    private int _starting;
    private readonly object _startGate = new object();
    // Set by a user-requested start that arrives while an automatic retry is
    // sleeping off its backoff, so the retry runs now instead of up to 30 s later.
    private readonly ManualResetEvent _skipBackoff = new ManualResetEvent(false);
    // Q51 workaround: when the running chain became ready (UI thread only); an
    // upload that ended after this has not been followed by a refresh yet.
    private DateTime _chainReadyUtc = DateTime.MinValue;
    private const int RefreshQuietSeconds = 10;
    private const int RefreshAnywaySeconds = 60;
    private ToolStripMenuItem _refreshItem;
    // Consecutive starts where the radio said nothing at all (stuck USB).
    private int _silentStarts;
    private volatile bool _exiting;
    // Beacon restart backoff: a script that dies at once (no BLE adapter) must
    // not respawn powershell.exe on every 5 s tick forever.
    private DateTime _beaconStartedUtc = DateTime.MinValue;
    private DateTime _beaconNextTryUtc = DateTime.MinValue;
    private int _beaconQuickExits;
    private bool _beaconSlowRetry;
    // Automatic restart attempts since the chain last stayed up for 10 min.
    private int _failures;
    // When the last start succeeded; MinValue once a later attempt used it.
    private DateTime _lastStartedUtc = DateTime.MinValue;
    // Receiver-only restarts in the current 10-minute window.
    private int _receiverRestarts;
    private DateTime _receiverWindowStart = DateTime.MinValue;
    // Starting cannot work until the user acts (driver, reserved port).
    private bool _blocked;
    // The card is unplugged: start again as soon as it is back.
    private bool _waitingForCard;
    private int _cardPolling;
    // One balloon per outage, not one per retry.
    private bool _failureShown;
    // Power events: the radio was told to stop because the PC is going to sleep.
    private bool _suspended;
    private long _suspendedAt;
    private int _seenGaps = AwakeClock.Gaps;
    private Process _beacon;
    private bool _beaconWanted = true;
    private ToolStripMenuItem _beaconItem;
    private ToolStripMenuItem _nameItem;
    private ToolStripMenuItem _stillCopyItem;
    private ToolStripMenuItem _folderItem;
    private string _shownFolder;
    private string _shownName;
    private ToolStripMenuItem _sendToItem;
    private SendWindow _sendWindow;
    private ReceiveDialog _incoming;
    private Child _askingChild;
    private string _beaconLog;
    private readonly Settings _prefs;

    public TrayApp(Supervisor supervisor, int autoExitSeconds)
    {
        _supervisor = supervisor;
        _prefs = supervisor.Prefs;
        var menu = new TrayMenu(Supervisor.AllowSend);
        // Creating the first control installs the WinForms context on this
        // thread. Capture it before StartBackends can report an early failure.
        _ui = SynchronizationContext.Current as WindowsFormsSynchronizationContext;
        _status = menu.Status;
        menu.Send.Click += delegate { OpenSendWindow(null); };
        menu.Received.Click += delegate { OpenFolder(_supervisor.ReceivedDirectory); };
        _folderItem = menu.Folder;
        TrayMenu.SetValue(_folderItem, "接收文件夹", _shownFolder = _supervisor.ReceivedDirectory);
        _folderItem.Click += delegate { ChooseReceivedFolder(); };
        menu.ForgetTrusted.Click += delegate
        {
            if (MessageBox.Show("清空后，所有设备下次发送时都需要你确认。", "清空信任设备列表？",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes
                && !_supervisor.ForgetTrusted())
                MessageBox.Show("接收端未运行，未能清空列表。", "DropBridge");
        };
        _supervisor.ReceiverEvent += delegate(Child child, string line)
        {
            Ui(delegate { OnReceiverEvent(child, line); });
        };
        _nameItem = menu.NameItem;
        TrayMenu.SetValue(_nameItem, "设备名称", _shownName = _prefs.DeviceName);
        _nameItem.Click += delegate { RenameDevice(); };

        RepairMovedAutostart();
        _autostart = menu.Startup;
        _autostart.Checked = AutostartEnabled();
        _autostart.Click += delegate { ToggleAutostart(); };
        if (Supervisor.AllowSend)
        {
            _sendToItem = menu.SendTo;
            _sendToItem.Checked = SendToShortcut.Exists();
            _sendToItem.Click += delegate { ToggleSendTo(); };
        }
        _beaconWanted = _prefs.Beacon;
        _beaconItem = menu.Beacon;
        _beaconItem.Checked = _beaconWanted;
        _beaconItem.Click += delegate { ToggleBeacon(); };
        _stillCopyItem = menu.StillCopy;
        _stillCopyItem.Checked = _prefs.StillCopy;
        _stillCopyItem.Click += delegate { ToggleStillCopy(); };
        _refreshItem = menu.AutoRefresh;
        _refreshItem.Checked = _prefs.RefreshAfterTransfer;
        _refreshItem.Click += delegate { ToggleRefreshAfterTransfer(); };

        menu.RefreshLink.Click += delegate { RequestLinkRefresh("asked from the menu", true); };
        menu.Restart.Click += delegate { StartBackends(); };
        menu.Logs.Click += delegate { OpenFolder(_supervisor.LogDirectory); };
        menu.Diagnostics.Click += delegate { CopyDiagnostics(); };
        menu.Driver.Click += delegate { InstallDriver(); };
        menu.Unregister.Click += delegate { RemoveRegistration(); };
        menu.Quit.Click += delegate { Exit(); };

        _taskbarLight = TrayIcons.TaskbarIsLight();
        _trayPixels = TrayIcons.SmallIconPixels();
        _trayIcon = TrayIcons.ForTaskbar(_taskbarLight, new Size(_trayPixels, _trayPixels)) ?? AppIcon();
        _icon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = _prefs.DeviceName,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += delegate { OpenFolder(_supervisor.ReceivedDirectory); };
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // Q62: the toast button talks back through a named pipe; the protocol and
        // Start-menu identity are written once (they live in HKCU, not the zip).
        Activation.StartServer(delegate(string uri) { Ui(delegate { HandleActivation(uri); }); });
        string registrationError;
        if (!AppIdentity.EnsureRegistration(_supervisor.Root, out registrationError) &&
            !string.IsNullOrEmpty(registrationError))
        {
            LogLine("notification registration failed: " + registrationError);
        }

        if (_supervisor.UnavailableReceivedFolder != null)
        {
            _icon.ShowBalloonTip(8000, _icon.Text,
                "接收文件夹 " + _supervisor.UnavailableReceivedFolder + " 现在不可用，本次改存到 " +
                _supervisor.ReceivedDirectory + "。正在启动后端…", ToolTipIcon.Warning);
        }
        else
        {
            _icon.ShowBalloonTip(3000, _icon.Text, "正在启动后端…", ToolTipIcon.Info);
        }

        Application.Idle += CaptureContext;
        _supervisor.FileStored += delegate(string path)
        {
            // Raised on the receiver's reader thread, which must keep reading.
            var worker = new Thread(delegate() { OnFileStored(path); });
            worker.IsBackground = true;
            worker.Start();
        };
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        StartBackends();
        StartFirstRunCheck();
        OfferAutostartOnce();
        StartBeacon();

        _watchdog = new System.Windows.Forms.Timer { Interval = 5000 };
        _watchdog.Tick += delegate
        {
            CheckWake();
            if (_suspended) return;
            CheckSilence();
            CheckChildren();
            CheckBeacon();
            CheckReceiverSettings();
            CheckRefreshAfterTransfer();
            CheckCard();
            if (_supervisor.ReceiveProtected || Sending) KeepAwake();
        };
        _watchdog.Start();

        if (autoExitSeconds > 0)
        {
            var autoExit = new System.Windows.Forms.Timer { Interval = autoExitSeconds * 1000 };
            autoExit.Tick += delegate
            {
                autoExit.Stop();
                autoExit.Dispose();
                Exit();
            };
            autoExit.Start();
        }

        // The toast button started this process (no tray was running): replay it
        // now that the icon and the clipboard plumbing exist.
        if (!string.IsNullOrEmpty(Program.PendingActivation))
        {
            string uri = Program.PendingActivation;
            Program.PendingActivation = null;
            HandleActivation(uri);
        }
    }

    private void CaptureContext(object sender, EventArgs e)
    {
        _ui = SynchronizationContext.Current;
        Application.Idle -= CaptureContext;
    }

    private void Ui(Action action)
    {
        SynchronizationContext context = _ui;
        if (context == null) return;
        try
        {
            context.Post(delegate { action(); }, null);
        }
        catch (InvalidOperationException)
        {
            // The UI thread's marshaling window is gone (exit); nothing to do.
        }
    }

    /* SystemEvents raises this for the WM_SETTINGCHANGE Windows broadcasts when
     * the user flips light/dark mode. It arrives on a broadcast thread, so the
     * actual icon swap is posted to the UI thread. */
    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General &&
            e.Category != UserPreferenceCategory.Color) return;
        bool light = TrayIcons.TaskbarIsLight();
        if (light == _taskbarLight) return;
        _taskbarLight = light;
        Ui(ApplyTrayIcon);
    }

    private void ApplyTrayIcon()
    {
        _trayPixels = TrayIcons.SmallIconPixels();
        Icon next = TrayIcons.ForTaskbar(_taskbarLight, new Size(_trayPixels, _trayPixels));
        if (next == null) return;
        Icon previous = _trayIcon;
        _trayIcon = next;
        _icon.Icon = next;
        if (previous != null && !ReferenceEquals(previous, SystemIcons.Application)) previous.Dispose();
    }

    private void OnFileStored(string fullPath)
    {
        string name = Path.GetFileName(fullPath);
        long size;
        try
        {
            size = new FileInfo(fullPath).Length;
        }
        catch (IOException)
        {
            return; // Moved or deleted already.
        }
        // Stays on this worker: the toast helper is a PowerShell launch that
        // can take seconds and must not freeze the tray (ShowReceived posts
        // its balloons to the UI thread itself).
        ShowReceived(fullPath, name, size);
        // Q64: the still copy is I/O bound (WIC decode + re-encode), so it
        // runs on its own STA thread; WPF imaging prefers STA.
        if (_prefs.StillCopy)
        {
            var worker = new Thread(delegate() { MaybeCreateStillCopy(fullPath, name); });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
    }

    /* Pictures go through the system toast with its copy button; anything else
     * stays a plain balloon. HEIC and WebP may not decode, but the toast still
     * offers the file itself through the same protocol callback. */
    private static readonly string[] PictureExtensions =
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tif", ".tiff", ".heic", ".webp",
    };

    // Toasts are shown one at a time, as they were when this ran on the UI
    // thread; a burst of photos must not start 30 PowerShells at once.
    private readonly object _toastGate = new object();

    // Runs on the file's waiter thread; only the balloons go to the UI thread.
    private void ShowReceived(string path, string name, long bytes)
    {
        if (_exiting) return;
        string extension = Path.GetExtension(name).ToLowerInvariant();
        if (Array.IndexOf(PictureExtensions, extension) < 0)
        {
            // Q64: the movie half of a Live Photo is announced by the picture's
            // own toast, so do not add a second notification for it.
            if (Array.IndexOf(MotionExtensions, extension) >= 0 && HasStillSibling(path, name)) return;
            LogLine("received file (balloon): " + name);
            // Q67: keep this short; the file is already on disk and the toast was
            // only telling the user that something arrived.
            string sizeText = SizeText(bytes);
            Ui(delegate
            {
                if (_exiting) return;
                _icon.ShowBalloonTip(2000, _icon.Text,
                    "收到文件：" + name + (sizeText.Length > 0 ? " (" + sizeText + ")" : ""),
                    ToolTipIcon.Info);
            });
            return;
        }

        // Q62: a real system toast with the "复制到剪贴板" button. The button comes
        // back as dropbridge://copy?file=... (see HandleActivation). Q63: the
        // hand-drawn popup is gone; when the toast cannot be shown we fall back to
        // a plain balloon, so the user still learns the file arrived.
        string argument = Activation.Scheme + "copy?file=" + Uri.EscapeDataString(path);
        string toastError = "registration missing";
        bool toasted;
        lock (_toastGate)
        {
            toasted = !_exiting && AppIdentity.RegistrationCurrent() &&
                ToastBridge.Show(_supervisor.Root, "收到照片",
                    name + " · " + SizeText(bytes) + "，点击下方按钮复制到剪贴板",
                    "复制到剪贴板", argument, path, out toastError);
        }
        if (toasted)
        {
            LogLine("received picture (toast): " + name);
            return;
        }
        LogLine("toast unavailable (" + toastError + "), using balloon: " + name);
        Ui(delegate
        {
            if (_exiting) return;
            _icon.ShowBalloonTip(3000, _icon.Text,
                "收到照片：" + name + " (" + SizeText(bytes) + ")", ToolTipIcon.Info);
        });
    }

    private void OnReceiverEvent(Child child, string line)
    {
        if (_exiting) return;
        var message = SendEngine.Parse(line);
        string kind = message == null ? null : SendText.Text(message, "event");
        string id = message == null ? null : SendText.Text(message, "id");
        if (line == null || kind == "closed")
        {
            if (_incoming != null && child == _askingChild && (line == null || id == _incoming.RequestId))
                _incoming.Close();
            return;
        }
        if (kind == "cleared" || kind == "storage_error")
        {
            bool ok = kind == "cleared";
            _icon.ShowBalloonTip(5000, "DropBridge", ok ? "信任设备列表已清空。" : "无法更新信任设备列表，请检查数据目录。",
                ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
            return;
        }
        if (kind != "ask" || string.IsNullOrEmpty(id) || child.HasExited) return;
        if (_incoming != null) { child.SendLine(id + " reject"); return; }
        try
        {
            var dialog = new ReceiveDialog(message);
            _incoming = dialog;
            _askingChild = child;
            dialog.Closed += delegate
            {
                _incoming = null;
                _askingChild = null;
                child.SendLine(id + " " + dialog.Decision);
            };
            dialog.Show();
            dialog.Activate();
        }
        catch (Exception problem)
        {
            _incoming = null;
            _askingChild = null;
            LogLine("cannot display receive dialog: " + problem.Message);
            child.SendLine(id + " reject");
        }
    }

    private bool Sending { get { return _sendWindow != null && _sendWindow.Busy; } }

    /* PC -> iPhone/iPad/Mac. The window is made anew each time: its process
     * looks for receivers only while it is open. */
    private void OpenSendWindow(List<string> files)
    {
        if (_exiting) return;
        if (_sendWindow == null)
        {
            _sendWindow = new SendWindow(
                delegate(SendWindow window)
                {
                    return _supervisor.NewSendEngine(delegate(Dictionary<string, object> said)
                    {
                        Ui(delegate { window.Heard(said); });
                    });
                },
                SendProblem, LogLine);
            _sendWindow.Closed += delegate
            {
                _sendWindow = null;
                if (!_beaconWanted) StopBeacon();
            };
            // Apple devices answer only once the Bluetooth advertisement has
            // woken them, so it runs while the window is open even if it is
            // switched off for receiving.
            _beaconNextTryUtc = DateTime.MinValue;
            StartBeacon();
            _sendWindow.Show();
        }
        if (_sendWindow.WindowState == System.Windows.WindowState.Minimized)
            _sendWindow.WindowState = System.Windows.WindowState.Normal;
        _sendWindow.Activate();
        _sendWindow.AddFiles(files);
    }

    private string SendProblem()
    {
        if (_supervisor.SendBlocked)
            return "现在发不了：本机端口 8772 被别的程序占用。关掉那个程序后，点托盘菜单「刷新连接」。";
        if (_supervisor.Running || ChangeInProgress) return null;
        return "现在发不了：后端没有运行。请看托盘菜单第一行的状态。";
    }

    private void ToggleSendTo()
    {
        string error;
        bool add = !_sendToItem.Checked;
        if (!SendToShortcut.Set(add, out error))
        {
            LogLine("send-to shortcut: " + error);
            _icon.ShowBalloonTip(5000, _icon.Text, "没有改成：" + error, ToolTipIcon.Warning);
        }
        _sendToItem.Checked = SendToShortcut.Exists();
    }

    /* A request from another instance of this program: the toast button's
     * dropbridge:// link, or files for the send window. */
    private void HandleActivation(string request)
    {
        if (request.StartsWith(Activation.SendPrefix, StringComparison.Ordinal))
        {
            if (Supervisor.AllowSend)
                OpenSendWindow(SendText.Split(request.Substring(Activation.SendPrefix.Length)));
            return;
        }
        HandleCopy(request);
    }

    /* Q62: the toast button launched us with dropbridge://copy?file=... */
    private void HandleCopy(string uri)
    {
        string file = Activation.FileFromUri(uri);
        if (string.IsNullOrEmpty(file))
        {
            LogLine("activation without a file: " + uri);
            return;
        }
        // dropbridge:// is a registered protocol any page or document can open;
        // only hand files from the received folder to the clipboard.
        if (!IsInsideReceivedFolder(file))
        {
            LogLine("activation refused, outside received folder: " + file);
            return;
        }
        string error;
        if (ClipboardBridge.Copy(file, out error))
        {
            LogLine("clipboard: copied " + file + " (toast button)");
            _icon.ShowBalloonTip(3000, _icon.Text,
                "已复制到剪贴板：" + Path.GetFileName(file), ToolTipIcon.Info);
        }
        else
        {
            LogLine("clipboard: failed " + file + ": " + error);
            _icon.ShowBalloonTip(4000, _icon.Text, "复制失败：" + error, ToolTipIcon.Warning);
        }
    }

    private bool IsInsideReceivedFolder(string file)
    {
        try
        {
            string folder = Path.GetFullPath(_supervisor.ReceivedDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full = Path.GetFullPath(file);
            // Trim both sides: for a drive root GetDirectoryName keeps the
            // separator ("D:\") while the folder above became "D:".
            string parent = Path.GetDirectoryName(full);
            if (parent == null) return false;
            parent = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(parent, folder, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void RemoveRegistration()
    {
        if (MessageBox.Show("删除开始菜单快捷方式和 dropbridge:// 协议？删除后系统通知里的按钮将不再可用。",
                "清理通知注册信息", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }
        string error;
        bool removed = AppIdentity.RemoveRegistration(_supervisor.Root, out error);
        LogLine("notification registration removed: " + removed +
                (string.IsNullOrEmpty(error) ? "" : " (" + error + ")"));
    }

    private static string SizeText(long bytes)
    {
        if (bytes <= 0) return "";
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024) + " KB";
        return Math.Round(bytes / (1024.0 * 1024.0), 1) + " MB";
    }

    private static bool HasStillSibling(string path, string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string directory = Path.GetDirectoryName(path);
        foreach (string candidate in StillExtensions)
        {
            if (File.Exists(Path.Combine(directory, stem + candidate))) return true;
        }
        return false;
    }

    private void LogLine(string message)
    {
        try { _supervisor.Log(message); }
        catch (Exception) { }
    }


    /* Q64: Live Photos arrive as a still plus a .MOV, HEIC arrives on its own.
     * Either way, write "<name>-still.jpg" next to it once. */
    private static readonly string[] StillExtensions = { ".heic", ".heif", ".jpg", ".jpeg", ".png" };
    private static readonly string[] MotionExtensions = { ".mov", ".mp4" };
    private void MaybeCreateStillCopy(string path, string name)
    {
        if (!_prefs.StillCopy) return;
        string extension = Path.GetExtension(name).ToLowerInvariant();
        // @stored follows extraction of the whole archive. Only the still
        // starts a conversion, so a late MOV notification cannot make a second JPG.
        bool heic = extension == ".heic" || extension == ".heif";
        if (!heic && extension != ".png") return;
        string directory = Path.GetDirectoryName(path);
        string stem = Path.GetFileNameWithoutExtension(name);
        bool live = false;
        for (int attempt = 0; attempt < 10 && !live; attempt++)
        {
            foreach (string candidate in MotionExtensions)
            {
                if (File.Exists(Path.Combine(directory, stem + candidate))) { live = true; break; }
            }
            if (!live) Thread.Sleep(300);
        }
        if (!live && !heic) return;
        string target, error;
        if (StillCopy.TryCreate(path, out target, out error))
        {
            LogLine("still copy: " + Path.GetFileName(target) + " from " + name +
                    (live ? " (live photo)" : " (heic)"));
        }
        else
        {
            LogLine("still copy failed for " + name + ": " + error);
        }
    }

    private void StartBackends()
    {
        RequestStart(false);
    }

    private string DriverLog
    {
        get { return Path.Combine(_supervisor.DataDirectory, "logs", "driver-install.txt"); }
    }

    // --- Bluetooth beacon ---------------------------------------------------
    // Apple devices only bring AWDL up while their AirDrop UI is active, unless
    // they hear the AirDrop BLE advertisement. Measured on this rig: with the
    // beacon the same 29 MB video ran 1.09-1.10 MB/s at ~900 fps and CRC 3-4%,
    // without it 0.32-0.88 MB/s at 300-800 fps and CRC 13-49%. So the tray keeps
    // it running by default; a marker file remembers a deliberate "off".
    private string BeaconScript()
    {
        string[] candidates =
        {
            Path.Combine(_supervisor.Root, "backend", "beacon.ps1"),
            Path.Combine(_supervisor.Root, "..", "upstream", "winawdl", "scripts", "airdrop-beacon.ps1"),
        };
        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    private bool BeaconNeeded { get { return _beaconWanted || _sendWindow != null; } }

    private void StartBeacon()
    {
        if (!BeaconNeeded || _beacon != null) return;
        string script = BeaconScript();
        if (script == null)
        {
            _supervisor.Log("beacon: script not found");
            return;
        }
        try
        {
            var start = new ProcessStartInfo("powershell.exe")
            {
                Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            _beacon = Process.Start(start);
            _beaconStartedUtc = DateTime.UtcNow;
            ChildJob.Add(_beacon);
            _beaconLog = Path.Combine(_supervisor.LogDirectory, "beacon.log");
            StartBeaconReader(_beacon.StandardOutput);
            StartBeaconReader(_beacon.StandardError);
            _supervisor.Log("beacon: started pid " + _beacon.Id);
        }
        catch (Exception error)
        {
            _beacon = null;
            _supervisor.Log("beacon: start failed: " + error.Message);
        }
    }

    private void StartBeaconReader(System.IO.StreamReader reader)
    {
        var thread = new Thread(delegate()
        {
            try
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    try { File.AppendAllText(_beaconLog, DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + Environment.NewLine); }
                    catch { }
                }
            }
            catch
            {
            }
        });
        thread.IsBackground = true;
        thread.Start();
    }

    private void StopBeacon()
    {
        try
        {
            if (_beacon != null && !_beacon.HasExited) _beacon.Kill();
        }
        catch
        {
        }
        _beacon = null;
    }

    // After repeated quick exits the beacon is retried only this often.
    private const int BeaconSlowRetrySeconds = 600;

    private void CheckBeacon()
    {
        if (!BeaconNeeded) return;
        if (_beacon != null && !_beacon.HasExited) return;
        if (_beacon != null)
        {
            // A dead child must not block the restart: StartBeacon refuses while
            // the field is set, so clear it and record why we are here.
            int code = -1;
            try { code = _beacon.ExitCode; } catch { }
            bool quick = (DateTime.UtcNow - _beaconStartedUtc).TotalSeconds < 60;
            _beaconQuickExits = quick ? _beaconQuickExits + 1 : 0;
            if (!quick) _beaconSlowRetry = false;
            _beacon = null;
            if (_beaconQuickExits >= 5)
            {
                // Typically no usable Bluetooth LE adapter, or Bluetooth is off
                // for a while (airplane mode, resume, driver update). Giving up
                // for good left the beacon off after Bluetooth came back, so
                // keep trying, but only every 10 minutes.
                if (!_beaconSlowRetry)
                {
                    _beaconSlowRetry = true;
                    _supervisor.Log("beacon: exited (code " + code + ") " + _beaconQuickExits +
                                    " times within a minute of starting; retrying every " +
                                    BeaconSlowRetrySeconds + " s");
                }
                _beaconNextTryUtc = DateTime.UtcNow.AddSeconds(BeaconSlowRetrySeconds);
                return;
            }
            int wait = quick ? Math.Min(300, 5 << _beaconQuickExits) : 0;
            _beaconNextTryUtc = DateTime.UtcNow.AddSeconds(wait);
            _supervisor.Log("beacon: exited (code " + code + "), restarting in " + wait + " s");
        }
        if (DateTime.UtcNow < _beaconNextTryUtc) return;
        StartBeacon();
        if (_beacon == null)
        {
            // Script missing or powershell.exe could not start (StartBeacon
            // logged why): do not retry and log it on every 5 s tick.
            _beaconNextTryUtc = DateTime.UtcNow.AddSeconds(BeaconSlowRetrySeconds);
        }
    }

    private void ToggleBeacon()
    {
        _beaconWanted = !_beaconWanted;
        _beaconSlowRetry = false;
        _beaconQuickExits = 0;
        _beaconNextTryUtc = DateTime.MinValue;
        if (_beaconItem != null) _beaconItem.Checked = _beaconWanted;
        _prefs.SetBeacon(_beaconWanted);
        try
        {
            if (_beaconWanted)
            {
                StartBeacon();
                _icon.ShowBalloonTip(4000, _icon.Text, "蓝牙 beacon 已开启，iPhone 更容易发现本机。", ToolTipIcon.Info);
            }
            else
            {
                if (!BeaconNeeded) StopBeacon();
                _icon.ShowBalloonTip(4000, _icon.Text, "蓝牙 beacon 已关闭（手机可能看不到本机，直到你打开隔空投送面板）。", ToolTipIcon.Warning);
            }
        }
        catch
        {
        }
    }

    private bool _portPromptOpen;

    private string PortLog
    {
        get { return Path.Combine(_supervisor.DataDirectory, "logs", "port-reserve.txt"); }
    }

    /* The backends' ports 47900-47901 are in a range WinNAT reserved at boot.
     * Same shape as the first-run driver install: ask, one UAC, then start. */
    private void OfferPortReservation()
    {
        if (_portPromptOpen || _exiting) return;
        _portPromptOpen = true;
        try
        {
            DialogResult answer = MessageBox.Show(
                "Windows 这次开机把 DropBridge 要用的端口 47900–47901 保留给了 Hyper-V / WSL / Docker 的网络（WinNAT），后端因此启动不了。\n\n" +
                "点「是」后 Windows 会弹一次管理员确认，把这两个端口永久留给 DropBridge，以后开机不会再出现。\n" +
                "修复时可能会短暂重启 WinNAT 服务，WSL / Docker 的网络会断开几秒。",
                "DropBridge 端口被占用", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer != DialogResult.Yes)
            {
                _icon.ShowBalloonTip(8000, _icon.Text,
                    "后端没有启动：端口仍被 Windows 保留。想修复时点托盘菜单「重新启动后端」。",
                    ToolTipIcon.Warning);
                return;
            }
            int code;
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                code = PortReservation.Reserve(PortLog);
            }
            finally
            {
                Cursor.Current = Cursors.Default;
            }
            LogLine("port reservation exit " + code);
            if (code == 0)
            {
                _icon.ShowBalloonTip(5000, _icon.Text, "端口已留给 DropBridge，正在启动后端…", ToolTipIcon.Info);
                RequestStart(false);
            }
            else if (code == 2)
            {
                MessageBox.Show("需要管理员权限才能保留端口。可以点托盘菜单「重新启动后端」再试一次。",
                    "DropBridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                MessageBox.Show("端口保留没有完成，详见：\n" + PortLog,
                    "DropBridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _portPromptOpen = false;
        }
    }

    private void ToggleRefreshAfterTransfer()
    {
        _prefs.SetRefreshAfterTransfer(!_prefs.RefreshAfterTransfer);
        if (_refreshItem != null) _refreshItem.Checked = _prefs.RefreshAfterTransfer;
        LogLine("refresh after transfer " + (_prefs.RefreshAfterTransfer ? "on" : "off"));
        _icon.ShowBalloonTip(3000, _icon.Text,
            _prefs.RefreshAfterTransfer
                ? "已开启：传完后等对方离开、不再响应或安静 1 分钟，会在后台刷新一次连接"
                : "已关闭：传完后如果手机看不到本机，请手动点「刷新连接」",
            ToolTipIcon.Info);
    }

    /* Q51: after a transfer the phone sometimes stayed in range without following
     * this PC any more, and a fresh address brought it back. It used to get one
     * after every transfer. But the other side keeps the old address for some
     * seconds, and whoever sends again in that time waits for nothing (5 of 22
     * tries, 2026-12-16). So it waits until everybody has left, or until those in
     * range do not follow us. Where other people's devices are always around,
     * neither may ever happen: then a quiet minute is enough. It takes about half
     * a second and says nothing; a transfer that ran at a degraded rate restarts
     * the radio as well, at most every 10 minutes. */
    private void CheckRefreshAfterTransfer()
    {
        if (_exiting || !_supervisor.Running || ChangeInProgress) return;
        if (_supervisor.TakeStalled() && !_slowTransfer)
        {
            _slowTransfer = true;
            _supervisor.Log("the data of a transfer stopped coming");
        }
        if (!_prefs.RefreshAfterTransfer && !_slowTransfer) return;
        if (Sending || _incoming != null) return;
        double quiet = _supervisor.QuietSeconds(_chainReadyUtc);
        if (quiet < RefreshQuietSeconds) return;
        bool resetRadio = _slowTransfer && (DateTime.UtcNow - _lastSlowResetUtc).TotalMinutes >= 10;
        _slowTransfer = false;
        if (resetRadio)
        {
            _lastSlowResetUtc = DateTime.UtcNow;
            // A wide channel needs more signal and is more often in use by others.
            _supervisor.Log("transfer finished at a low link rate; restarting the radio" +
                            (_supervisor.NarrowBand() ? " at " + _supervisor.Width + " MHz" : ""));
            RequestStart(false, true, true);
            return;
        }
        if (!_supervisor.NobodyUsesTheLink && quiet < RefreshAnywaySeconds) return;
        RequestLinkRefresh("transfer finished", false, true);
    }

    /* Replace everything but the radio (Supervisor.RestartLink, ~0.5 s). Falls
     * back to the full restart when the radio is gone or the link does not come
     * back. `announce` tells the user, who then asked for it. */
    private void RequestLinkRefresh(string reason, bool announce, bool afterTransfer = false)
    {
        if (_exiting) return;
        if (!_supervisor.RadioAlive)
        {
            RequestStart(false, !announce, afterTransfer);
            return;
        }
        if (Interlocked.CompareExchange(ref _starting, 1, 0) != 0) return;
        _supervisor.Log("refreshing the link: " + reason);
        _status.Text = "状态：正在刷新连接…";
        var worker = new Thread(delegate()
        {
            bool refreshed = false;
            string error = null;
            Stopwatch took = Stopwatch.StartNew();
            try
            {
                lock (_startGate)
                {
                    if (afterTransfer && _supervisor.PauseReceiver() == null)
                    {
                        Ui(delegate { _status.Text = RunningText(); });
                        return;
                    }
                    refreshed = _supervisor.RestartLink(out error);
                }
            }
            catch (Exception problem)
            {
                error = problem.Message;
            }
            finally
            {
                Interlocked.Exchange(ref _starting, 0);
            }
            if (_exiting) return;
            _supervisor.Log(refreshed
                ? "link refreshed in " + took.ElapsedMilliseconds + " ms"
                : "link refresh failed: " + error);
            Ui(delegate
            {
                if (_exiting) return;
                if (!refreshed)
                {
                    RequestStart(false, !announce);
                    return;
                }
                _chainReadyUtc = DateTime.UtcNow;
                _status.Text = RunningText();
                if (announce)
                {
                    _icon.ShowBalloonTip(3000, _icon.Text,
                        "连接已刷新，可以在手机上发送了。", ToolTipIcon.Info);
                }
            });
        });
        worker.IsBackground = true;
        worker.Start();
    }

    private string RunningText()
    {
        if (_supervisor.DiscoveryDegraded) return "状态：设备发现异常，正在重试…";
        return "状态：运行中（" + _supervisor.BandText + "）";
    }

    /* Q64: toggles the automatic still copy for Live Photos / HEIC files. */
    private void ToggleStillCopy()
    {
        _prefs.SetStillCopy(!_prefs.StillCopy);
        if (_stillCopyItem != null) _stillCopyItem.Checked = _prefs.StillCopy;
        LogLine("still copy " + (_prefs.StillCopy ? "on" : "off"));
        _icon.ShowBalloonTip(3000, _icon.Text,
            _prefs.StillCopy ? "已开启：实况图会自动生成 -still.jpg" : "已关闭：不再生成实况图的单图副本",
            ToolTipIcon.Info);
    }

    /* Q65: pick another folder for received files. */
    private void SyncReceiverSettings()
    {
        if (_shownName != _supervisor.ActiveName)
        {
            _shownName = _supervisor.ActiveName;
            TrayMenu.SetValue(_nameItem, "设备名称", _shownName);
            _icon.Text = _shownName;
            if (_sendWindow != null) _sendWindow.UpdateDeviceName(_shownName);
            AppIdentity.Ensure(_shownName);
        }
        if (_shownFolder != _supervisor.ReceivedDirectory)
        {
            _shownFolder = _supervisor.ReceivedDirectory;
            TrayMenu.SetValue(_folderItem, "接收文件夹", _shownFolder);
        }
    }

    private void CheckReceiverSettings()
    {
        if (_exiting || ChangeInProgress) return;
        SyncReceiverSettings();
        if (!_supervisor.SettingsPending || _supervisor.ReceiveProtected || _incoming != null) return;
        RunReceiverChange(delegate
        {
            string error;
            if (!_supervisor.ApplyReceiverSettings(out error) && error == null) return;
            Ui(delegate
            {
                SyncReceiverSettings();
                _icon.ShowBalloonTip(4000, _icon.Text, error ?? "新的接收设置已生效。",
                    error == null ? ToolTipIcon.Info : ToolTipIcon.Warning);
            });
        });
    }

    private void ChooseReceivedFolder()
    {
        using (var dialog = new FolderBrowserDialog
        {
            Description = "选择收到的文件保存到哪个文件夹",
            ShowNewFolderButton = true,
            SelectedPath = _supervisor.RequestedFolder,
        })
        {
            if (dialog.ShowDialog() != DialogResult.OK) return;
            string folder = dialog.SelectedPath;
            // Re-confirming the current folder is a no-op; restarting the
            // receiver for it would only cut off a transfer in progress. (After
            // a startup fallback the saved choice differs, so save it then.)
            if (SameFolder(folder, _supervisor.RequestedFolder) &&
                _supervisor.UnavailableReceivedFolder == null)
            {
                return;
            }
            // The receiver restart can take up to a minute; run it off the UI
            // thread and behind the same guard as the watchdog/full restarts so
            // they never edit the child list at the same time.
            if (!RunReceiverChange(delegate
                {
                    string error;
                    bool saved = _supervisor.SetReceivedFolder(folder, out error);
                    Ui(delegate
                    {
                        if (!saved)
                        {
                            MessageBox.Show("接收文件夹没有改：" + error, "接收文件夹",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }
                        SyncReceiverSettings();
                        if (error != null)
                        {
                            MessageBox.Show(error, "接收文件夹",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }
                        _icon.ShowBalloonTip(4000, _icon.Text,
                            _supervisor.SettingsPending ? "接收文件夹已保存，接收空闲后切换。" :
                            "接收文件夹已改为：" + _supervisor.ReceivedDirectory, ToolTipIcon.Info);
                    });
                }))
            {
                MessageBox.Show("后端正在启动或重启，请稍后再试。", "接收文件夹",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
    }

    private static bool SameFolder(string left, string right)
    {
        try
        {
            string a = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string b = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /* Run a receiver-restarting change on a worker thread, sharing the
     * _starting guard with RequestStart and RestartReceiverOnly. Returns false
     * (and does nothing) when a start/restart is already in progress. */
    private bool RunReceiverChange(Action change)
    {
        if (Interlocked.CompareExchange(ref _starting, 1, 0) != 0) return false;
        var worker = new Thread(delegate()
        {
            try
            {
                lock (_startGate) change();
            }
            catch (Exception problem)
            {
                LogLine("receiver change failed: " + problem.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _starting, 0);
            }
        });
        worker.IsBackground = true;
        worker.Start();
        return true;
    }

    private void RenameDevice()
    {
        string current = _prefs.DeviceName;
        var dialog = new DeviceNameDialog(current);
        if (dialog.ShowDialog() != true) return;
        string name = dialog.Value;
        if (name == current) return;
        if (!RunReceiverChange(delegate
            {
                string error;
                bool live = _supervisor.RenameReceiver(name, out error);
                Ui(delegate
                {
                    SyncReceiverSettings();
                    _supervisor.Log("device name " + current + " -> " + name +
                                    (live ? " (applied live)" : " (receiver restart needed: " + error + ")"));
                    _icon.ShowBalloonTip(4000, _icon.Text,
                        live ? "设备名称已改为：" + name : (error ?? "名称已保存，接收空闲后切换。"),
                        ToolTipIcon.Info);
                });
            }))
        {
            MessageBox.Show("后端正在启动或重启，请稍后再试。", "设备名称",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    /// <summary>
    /// A receiver that is not running receives nothing, so the first successful
    /// start registers it for login once and tells the user (the tray menu can
    /// turn it back off). The marker file keeps a deliberate "off" from being
    /// re-offered on every start.
    /// </summary>
    private void OfferAutostartOnce()
    {
        string marker = Path.Combine(_supervisor.DataDirectory, "autostart-offered");
        if (File.Exists(marker) || AutostartEnabled()) return;
        try
        {
            SetAutostart(true);
            _autostart.Checked = true;
            File.WriteAllText(marker, DateTime.Now.ToString("o"), Encoding.UTF8);
            _icon.ShowBalloonTip(6000, _icon.Text,
                "已开启开机自启。要关闭，请右键托盘图标，选择「设置」→「开机自启」。",
                ToolTipIcon.Info);
        }
        catch
        {
        }
    }

    /// <summary>
    /// First run on a fresh machine: the Wi-Fi interface is still on the Realtek
    /// driver, so libusb cannot open it and the chain would fail with
    /// "no device". Ask once, install with a single UAC prompt, then restart.
    /// </summary>
    private void StartFirstRunCheck()
    {
        var timer = new System.Windows.Forms.Timer { Interval = 4000 };
        timer.Tick += delegate
        {
            timer.Stop();
            timer.Dispose();
            string service = RadioBinding.Service();
            if (service == null)
            {
                _icon.ShowBalloonTip(6000, _icon.Text,
                    "没找到 RTL8821CU 网卡：请直插机箱后面板的 USB 口。", ToolTipIcon.Warning);
                return;
            }
            if (RadioBinding.Bound(service)) return;
            OfferDriverRepair();
        };
        timer.Start();
    }

    private bool _driverPromptOpen;

    /* MI_02 is present but not on WinUSB: on a first run, and again whenever
     * Windows Update installs Realtek's own driver over ours. The startup check
     * and a failed start can both get here, so only one dialog at a time. */
    private void OfferDriverRepair()
    {
        if (_driverPromptOpen || _exiting) return;
        _driverPromptOpen = true;
        try
        {
            DialogResult answer = MessageBox.Show(
                "网卡的 Wi-Fi 接口现在没有用 WinUSB 驱动（第一次使用，或者 Windows 更新把它换回了 Realtek 自己的驱动），DropBridge 因此找不到网卡。\n\n" +
                "点「是」后 Windows 会弹一次管理员确认，把它换回 WinUSB，并让 Windows 更新以后不再自动换回去。完成后会自动启动。\n" +
                "稍后也可以在托盘菜单的「诊断与维护」中选择「安装驱动（首次使用）」。",
                "DropBridge 需要安装驱动", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (answer == DialogResult.Yes)
            {
                InstallDriver();
            }
            else
            {
                _icon.ShowBalloonTip(8000, _icon.Text,
                    "网卡驱动不匹配，后端未启动。请在托盘菜单中选择「诊断与维护」→「安装驱动（首次使用）」。",
                    ToolTipIcon.Warning);
            }
        }
        finally
        {
            _driverPromptOpen = false;
        }
    }

    private void InstallDriver()
    {
        Cursor.Current = Cursors.WaitCursor;
        try
        {
            int code = RadioBinding.Install(_supervisor.Root, false, DriverLog);
            if (code == 0)
            {
                _icon.ShowBalloonTip(5000, _icon.Text, "驱动已就绪，正在重新启动后端…", ToolTipIcon.Info);
                RequestStart(false);
            }
            else if (code == 2)
            {
                MessageBox.Show("需要管理员权限才能安装驱动。\n可以右键 DropBridge.exe → 以管理员身份运行。",
                    "DropBridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else if (code == 3)
            {
                MessageBox.Show("没找到 RTL8821CU 网卡。\n请直插机箱后面板的 USB 口后重试。",
                    "DropBridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                MessageBox.Show("驱动安装没有完成，详见：\n" + DriverLog,
                    "DropBridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            Cursor.Current = Cursors.Default;
        }
    }

    private int NextBackoffSeconds()
    {
        // Only a chain that stayed up for 10 minutes after its last successful
        // start goes back to quick retries. A fixed 10-minute window let slow
        // failures (a hung radio costs ~5 min per attempt) and chains that
        // die seconds after "ready" restart at full speed forever.
        if (_lastStartedUtc != DateTime.MinValue &&
            (DateTime.UtcNow - _lastStartedUtc).TotalMinutes >= 10)
        {
            _failures = 0;
        }
        _lastStartedUtc = DateTime.MinValue;
        _failures++;
        _supervisor.Log("restart attempt " + _failures);
        if (_failures <= 1) return 1;
        if (_failures <= 2) return 5;
        // Never stop for good: the usual cause of a row of failures is a card
        // without power during standby, and that ends without anyone clicking.
        return _failures <= 5 ? 30 : 120;
    }

    // One start at a time: menu clicks and watchdog restarts must not race.
    private void RequestStart(bool automatic)
    {
        RequestStart(automatic, automatic);
    }

    // `quiet`: no balloon when it works, and none for the first failures.
    private void RequestStart(bool automatic, bool quiet, bool afterTransfer = false)
    {
        if (_exiting) return;
        if (Interlocked.CompareExchange(ref _starting, 1, 0) != 0)
        {
            // Dropping a user-requested start here lost the restart after the
            // first-run driver install: an automatic retry was asleep in its
            // 30 s backoff, so "驱动已就绪，正在重新启动后端…" did nothing.
            // Wake that retry instead; it starts the chain right away.
            if (!automatic)
            {
                _failures = 0;
                _receiverRestarts = 0;
                _skipBackoff.Set();
            }
            return;
        }
        _skipBackoff.Reset();
        if (!automatic)
        {
            // A start the user asked for gets a fresh automatic-restart budget.
            _failures = 0;
            _receiverRestarts = 0;
        }
        _blocked = false;
        _waitingForCard = false;
        if (!quiet) _failureShown = false;
        _status.Text = automatic ? "状态：正在重启后端…" : "状态：启动中…";
        var worker = new Thread(delegate()
        {
            bool attempted = false;
            bool started = false;
            string error = null;
            try
            {
                int delay = automatic ? NextBackoffSeconds() : 0;
                if (delay > 0) _skipBackoff.WaitOne(delay * 1000);
                if (_exiting) return;
                lock (_startGate)
                {
                    if (afterTransfer && _supervisor.PauseReceiver() == null)
                    {
                        Ui(delegate { _status.Text = RunningText(); });
                        return;
                    }
                    attempted = true;
                    _supervisor.StopAll();
                    started = _supervisor.StartAll(180, out error);
                }
            }
            catch (Exception problem)
            {
                error = problem.Message;
            }
            finally
            {
                Interlocked.Exchange(ref _starting, 0);
            }
            if (!attempted || _exiting) return;
            // Posted only after _starting is back to 0: a retry posted from
            // inside the try could run on the UI thread first, find the guard
            // still taken and be dropped, leaving the tray stuck on "retrying".
            Ui(delegate
            {
                if (_exiting) return;
                if (started)
                {
                    bool hadFailed = _failureShown;
                    _failureShown = false;
                    _silentStarts = 0;
                    _lastStartedUtc = DateTime.UtcNow;
                    _chainReadyUtc = _lastStartedUtc;
                    _status.Text = RunningText();
                    if (hadFailed)
                    {
                        _icon.ShowBalloonTip(4000, _icon.Text,
                            "已自动恢复，可以在手机上发送了。", ToolTipIcon.Info);
                    }
                    else if (!quiet)
                    {
                        _icon.ShowBalloonTip(3000, _icon.Text,
                            "接收已就绪，可以在手机上发送了。", ToolTipIcon.Info);
                    }
                }
                else
                {
                    // ShowBalloonTip throws on an empty text (not only null),
                    // which would also skip the retry below.
                    if (string.IsNullOrEmpty(error)) error = "未知错误（详见日志）";
                    _supervisor.LastError = error;
                    _supervisor.Log("start failed: " + error);
                    if (error.IndexOf(PortReservation.ReservedMarker, StringComparison.Ordinal) >= 0)
                    {
                        // The reservation lasts until WinNAT restarts or the next
                        // boot, so no automatic retry: offer the one-time fix.
                        _status.Text = "状态：端口被 Windows 保留，未启动";
                        _blocked = true;
                        OfferPortReservation();
                        return;
                    }
                    string service = RadioBinding.Service();
                    if (service != null && !RadioBinding.Bound(service))
                    {
                        // The card is there but on another driver (first run, or
                        // Windows Update put Realtek's back): every retry would
                        // fail the same way, so offer the fix instead.
                        _status.Text = "状态：网卡驱动不对，未启动";
                        _blocked = true;
                        OfferDriverRepair();
                        return;
                    }
                    if (service == null)
                    {
                        _status.Text = "状态：没找到网卡，插上后自动恢复";
                        _waitingForCard = true;
                        ShowFailure("没找到 RTL8821CU 网卡。插上后会自动恢复，不用重启程序。");
                        return;
                    }
                    _status.Text = "状态：启动失败，稍后自动重试";
                    if (error.IndexOf(Child.SilentStartMarker, StringComparison.Ordinal) >= 0 &&
                        ++_silentStarts >= 2)
                    {
                        // Twice in a row the radio never got past its first USB
                        // call: only a replug has cleared that so far.
                        _status.Text = "状态：网卡没响应，请拔插";
                        ShowFailure("网卡没有响应。请把网卡拔下来、重新插上，程序会自动重试。");
                    }
                    else if (!quiet || _failures >= 3)
                    {
                        ShowFailure("启动失败，正在自动重试。原因：" + error);
                    }
                    // The radio sometimes fails several firmware boots
                    // in a row; retry with the usual backoff instead of
                    // waiting for the user to click 重新启动.
                    RequestStart(true);
                }
            });
        });
        worker.IsBackground = true;
        worker.Start();
    }

    // One balloon per outage; it is cleared when the chain runs again.
    private void ShowFailure(string text)
    {
        if (_failureShown) return;
        _failureShown = true;
        _icon.ShowBalloonTip(8000, "DropBridge", text, ToolTipIcon.Warning);
    }

    // Below this a sample is light traffic, not a transfer (slow transfers
    // measured 190-280 frames/s, /Discover alone a handful).
    private const double SlowRateFloor = 100;
    private long _lastFpsSample;

    /* Nothing here interrupts the user: each of these used to raise a warning
     * asking for a manual 重置链路 in the middle of a transfer that went on to
     * finish. They are logged, and a degraded rate is dealt with once the
     * transfer is over (CheckRefreshAfterTransfer).
     *
     * Measured 2026-12-15: a healthy transfer sits near 500-1000 frames/s; a
     * degraded chip near 190-280 with the same loss (2026-10-28). */
    private void WatchLink()
    {
        if (_supervisor.LostMastership && !_masterLogged)
        {
            _masterLogged = true;
            _supervisor.Log("another device is the AWDL sync master: " + _supervisor.SyncMaster +
                            ", self " + _supervisor.SelfAddress);
        }
        else if (!_supervisor.LostMastership)
        {
            _masterLogged = false;
        }
        double ignored = _supervisor.IgnoredSeconds;
        if (ignored >= 30 && !_ignoredLogged)
        {
            _ignoredLogged = true;
            _supervisor.Log("no peer has followed this PC for " + (int)ignored + " s (" +
                            _supervisor.Peers + " in range)");
        }
        else if (ignored < 30)
        {
            _ignoredLogged = false;
        }
        if (_supervisor.FpsSamples == 0 || _supervisor.Fps <= 0) return;
        // The radio samples every ~5 s, like this tick: count each sample
        // once, or one slow sample seen on two ticks already counts as two.
        long sample = _supervisor.FpsSamples;
        if (sample == _lastFpsSample) return;
        _lastFpsSample = sample;
        // Light traffic (discovery, the tail of a small file) is not a slow
        // transfer; only bulk traffic can be judged.
        if (!_supervisor.Uploading || _supervisor.Fps < SlowRateFloor || _supervisor.Fps >= 300)
        {
            _slowSamples = 0;
            return;
        }
        if (++_slowSamples >= 2 && !_slowTransfer)
        {
            _slowTransfer = true;
            _supervisor.Log("low link rate: " + (int)_supervisor.Fps + " frames/s");
        }
    }

    /* Standby cuts the card's USB power: the radio exits, and restarts fail until
     * the PC is awake again. None of that is worth a message or a long backoff. */
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _supervisor.Log("the PC is going to sleep");
            // Give the radio the chance to leave the chip in a clean state.
            Supervisor.SignalRadioStop();
            Ui(delegate
            {
                _suspended = true;
                _suspendedAt = AwakeClock.Milliseconds;
            });
        }
        else if (e.Mode == PowerModes.Resume)
        {
            Ui(delegate { OnWake("resume"); });
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock ||
            e.Reason == SessionSwitchReason.SessionLogon ||
            e.Reason == SessionSwitchReason.ConsoleConnect)
        {
            Ui(delegate { OnWake("the user is back"); });
        }
    }

    private void CheckWake()
    {
        int gaps = AwakeClock.Gaps;
        if (gaps != _seenGaps)
        {
            _seenGaps = gaps;
            OnWake("this process was suspended");
        }
        else if (_suspended && AwakeClock.Milliseconds - _suspendedAt > 30000)
        {
            // Told to sleep, still running and never told otherwise.
            OnWake("no sleep after all");
        }
    }

    private void OnWake(string reason)
    {
        if (_exiting) return;
        bool stopped = _suspended;
        _suspended = false;
        _failures = 0;
        _receiverRestarts = 0;
        _silentHits = 0;
        _beaconNextTryUtc = DateTime.MinValue;
        if (!stopped && _supervisor.Running && _supervisor.AllAlive) return;
        if (_blocked) return;
        _supervisor.Log("awake (" + reason + "); starting the chain");
        if (ChangeInProgress)
        {
            _skipBackoff.Set();
            return;
        }
        RequestStart(true);
    }

    private void CheckCard()
    {
        if (!_waitingForCard || ChangeInProgress) return;
        if (Interlocked.CompareExchange(ref _cardPolling, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(delegate(object state)
        {
            bool present = RadioBinding.Service() != null;
            Interlocked.Exchange(ref _cardPolling, 0);
            if (!present) return;
            Ui(delegate
            {
                if (!_waitingForCard || _exiting) return;
                _supervisor.Log("the card is back");
                _failures = 0;
                RequestStart(true);
            });
        });
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
    private const uint SystemRequired = 1;

    // Restarts the idle timer, so a long transfer does not end in standby.
    private static void KeepAwake()
    {
        SetThreadExecutionState(SystemRequired);
    }

    // Q57: a radio stuck inside a USB call still looks alive to the process
    // table. It prints a stats line every ~5 s even when idle, so silence is the
    // signal. One silence restarts the chain; a second one within three minutes
    // tells the user to replug instead of looping.
    private int _silentHits;
    private DateTime _lastSilenceUtc = DateTime.MinValue;

    // A start, restart or rename in progress owns the children: the receiver
    // is legitimately stopped for a moment and must not be read as a crash.
    private bool ChangeInProgress
    {
        get { return Thread.VolatileRead(ref _starting) != 0; }
    }

    private void CheckSilence()
    {
        if (!_supervisor.Running || ChangeInProgress) return;
        double silent = _supervisor.SilentSeconds("radio");
        if (silent < 0 || silent < 30) return;
        if ((DateTime.UtcNow - _lastSilenceUtc).TotalMinutes > 3) _silentHits = 0;
        _lastSilenceUtc = DateTime.UtcNow;
        _silentHits++;
        _supervisor.Log("radio silent for " + (int)silent + " s (hit " + _silentHits + "); restarting the chain");
        _supervisor.Running = false;
        if (_silentHits >= 2)
        {
            _icon.ShowBalloonTip(10000, _icon.Text,
                "网卡没有响应，已经自动重启过两次。请把网卡拔下来、重新插上。", ToolTipIcon.Error);
        }
        RequestStart(true);
    }

    private void CheckChildren()
    {
        if (!_supervisor.Running || ChangeInProgress) return;
        if (_supervisor.AllAlive)
        {
            _status.Text = RunningText();
            WatchLink();
            return;
        }
        // A dead backend leaves a half-working system: restore it, loudly.
        List<string> dead = _supervisor.DeadNames();
        _supervisor.Running = false;
        _supervisor.Log("backends exited: " + string.Join(",", dead.ToArray()));
        _status.Text = "状态：后端退出，正在恢复…";
        // Most exits are one program behind a radio that still works. Replacing
        // just that takes under a second, so it is done without a message.
        if (_supervisor.RadioAlive && SoftRestartAllowed())
        {
            if (dead.Count == 1 && dead[0] == "receiver")
            {
                if (RestartReceiverOnly()) return;
            }
            else
            {
                RequestLinkRefresh(string.Join(",", dead.ToArray()) + " exited", false);
                return;
            }
        }
        RequestStart(true);
    }

    /* A program that keeps dying is not fixed by restarting only it: after
     * three such restarts in 10 minutes fall back to the full restart, which
     * backs off. */
    private bool SoftRestartAllowed()
    {
        if ((DateTime.UtcNow - _receiverWindowStart).TotalMinutes >= 10)
        {
            _receiverRestarts = 0;
            _receiverWindowStart = DateTime.UtcNow;
        }
        _receiverRestarts++;
        if (_receiverRestarts <= 3) return true;
        _supervisor.Log(_receiverRestarts + " partial restarts in 10 min; full restart instead");
        return false;
    }

    // Only the Python side can be replaced without re-initialising the radio.
    private bool RestartReceiverOnly()
    {
        if (Interlocked.CompareExchange(ref _starting, 1, 0) != 0) return false;
        ThreadPool.QueueUserWorkItem(delegate(object state)
        {
            bool restarted = false;
            try
            {
                _supervisor.Log("restarting receiver only");
                string error;
                lock (_startGate) restarted = _supervisor.RestartReceiver(out error);
                if (!restarted) _supervisor.Log("receiver restart failed: " + error);
            }
            catch (Exception problem)
            {
                _supervisor.Log("receiver restart failed: " + problem.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _starting, 0);
            }
            if (_exiting) return;
            // Same ordering as RequestStart: the fallback full restart must
            // see the guard released.
            Ui(delegate
            {
                if (_exiting) return;
                if (restarted)
                {
                    _status.Text = RunningText();
                }
                else
                {
                    RequestStart(true);
                }
            });
        });
        return true;
    }

    private void CopyDiagnostics()
    {
        var text = new StringBuilder();
        text.AppendLine("DropBridge diagnostics");
        text.AppendLine("time: " + DateTime.Now.ToString("o"));
        text.AppendLine("exe: " + Application.ExecutablePath);
        text.AppendLine("root: " + _supervisor.Root);
        text.AppendLine("running: " + _supervisor.Running + "  allAlive: " + _supervisor.AllAlive);
        text.AppendLine("mDNS proxy degraded: " + _supervisor.DiscoveryDegraded);
        text.AppendLine("os: " + Environment.OSVersion.VersionString);
        text.AppendLine("logs: " + _supervisor.LogDirectory);
        try
        {
            foreach (string file in Directory.GetFiles(_supervisor.LogDirectory, "*.log"))
            {
                text.AppendLine("--- " + Path.GetFileName(file));
                string[] lines = File.ReadAllLines(file);
                int start = Math.Max(0, lines.Length - 40);
                for (int index = start; index < lines.Length; index++)
                {
                    text.AppendLine(lines[index]);
                }
            }
        }
        catch (IOException error)
        {
            text.AppendLine("cannot read logs: " + error.Message);
        }
        try
        {
            Clipboard.SetText(text.ToString());
            _icon.ShowBalloonTip(3000, _icon.Text,
                "诊断信息已复制到剪贴板。", ToolTipIcon.Info);
        }
        catch (Exception)
        {
            _icon.ShowBalloonTip(3000, _icon.Text,
                "复制失败，可在日志目录自行打包。", ToolTipIcon.Warning);
        }
    }

    /* The exe carries an icon (assets\dropbridge.ico at build time); the tray
     * reuses it so the notification area matches the file the user launched.
     * A checkout without the icon still runs with the stock application icon. */
    private static Icon AppIcon()
    {
        try
        {
            Icon icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (icon != null) return icon;
        }
        catch (Exception)
        {
        }
        return SystemIcons.Application;
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start("explorer.exe", "\"" + path + "\"");
        }
        catch (Exception)
        {
        }
    }

    /* Autostart points at the stub in the folder root, not at this build's
     * supervisor: the build directory changes on every upgrade while the stub
     * path stays valid and re-launches the newest payload. In the folder
     * distribution the supervisor already sits at that root, so it registers
     * itself. */
    internal static string AutostartValue()
    {
        try
        {
            string here = Path.GetDirectoryName(Application.ExecutablePath);
            if (Directory.Exists(Path.Combine(here, "backend")))
            {
                return "\"" + Application.ExecutablePath + "\"";
            }
            string build = Path.GetDirectoryName(here);
            string appRoot = Path.GetDirectoryName(build);
            string folder = Path.GetDirectoryName(appRoot);
            foreach (string name in new[] { "DropBridge.exe", "AirBridge32.exe" })
            {
                string stub = Path.Combine(folder, name);
                if (File.Exists(stub)) return "\"" + stub + "\"";
            }
        }
        catch (ArgumentException)
        {
        }
        return "\"" + Application.ExecutablePath + "\"";
    }

    private static bool AutostartEnabled()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                   @"Software\Microsoft\Windows\CurrentVersion\Run", false))
        {
            if (key == null) return false;
            return key.GetValue("DropBridge") as string == AutostartValue();
        }
    }

    /// <summary>
    /// The package folder was moved: the Run value still names the old exe, so
    /// nothing starts at login, and the autostart-offered marker (copied along
    /// with data\) keeps OfferAutostartOnce from writing it again. Follow the
    /// move. A value naming an exe that still exists belongs to another live
    /// copy and is left alone.
    /// </summary>
    private static void RepairMovedAutostart()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                       @"Software\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (key == null) return;
                string current = key.GetValue("DropBridge") as string;
                string wanted = AutostartValue();
                if (string.IsNullOrEmpty(current) || current == wanted) return;
                if (File.Exists(current.Trim().Trim('"'))) return;
                key.SetValue("DropBridge", wanted);
            }
        }
        catch (Exception)
        {
        }
    }

    private static void SetAutostart(bool enabled)
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(
                   @"Software\Microsoft\Windows\CurrentVersion\Run"))
        {
            if (key == null) return;
            if (enabled) key.SetValue("DropBridge", AutostartValue());
            else key.DeleteValue("DropBridge", false);
        }
    }

    private void ToggleAutostart()
    {
        bool enable = !_autostart.Checked;
        SetAutostart(enable);
        _autostart.Checked = enable;
    }

    private void Exit()
    {
        _exiting = true;
        _watchdog.Stop();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _icon.Visible = false;
        if (_incoming != null) _incoming.Close();
        if (_sendWindow != null) _sendWindow.CloseForExit();
        StopBeacon();
        var worker = new Thread(delegate()
        {
            // Shutdown, not StopAll: a start worker may still be inside
            // StartAll, and must not launch more children once we are gone.
            _supervisor.Shutdown();
            Ui(delegate
            {
                _icon.Dispose();
                if (_trayIcon != null && !ReferenceEquals(_trayIcon, SystemIcons.Application))
                {
                    _trayIcon.Dispose();
                    _trayIcon = null;
                }
                ExitThread();
            });
        });
        worker.IsBackground = false;
        worker.Start();
    }
}

/* Q60: the tray used to remember only the beacon switch (a data\beacon-off
 * marker) and autostart (the Run key); everything else was forgotten on the
 * next start. The user-facing choices now live in <package>\data\settings.ini,
 * so a folder copy and a single-file copy each keep their own file and nothing
 * is written outside the package. The file is plain text on purpose: it can be
 * edited by hand and the next start picks it up. */
internal sealed class Settings
{
    public const string DefaultDeviceName = "DropBridge";
    private const string FileName = "settings.ini";
    internal const int MaxNameChars = 63; // same limit as the receiver's --name
    private readonly string _path;

    public string DeviceName { get; private set; }
    public bool Beacon { get; private set; }
    // Q64: write a plain still copy for Live Photos / HEIC files.
    public bool StillCopy { get; private set; }
    // Q65: where received files land; empty means <data>\received.
    public string ReceivedFolder { get; private set; }
    // Q51 workaround: restart the chain shortly after each finished upload.
    public bool RefreshAfterTransfer { get; private set; }

    private Settings(string path, string deviceName, bool beacon, bool stillCopy, string receivedFolder,
                     bool refreshAfterTransfer)
    {
        _path = path;
        DeviceName = deviceName;
        Beacon = beacon;
        StillCopy = stillCopy;
        ReceivedFolder = receivedFolder;
        RefreshAfterTransfer = refreshAfterTransfer;
    }

    public static Settings Load(string dataDirectory)
    {
        string path = Path.Combine(dataDirectory, FileName);
        string deviceName = DefaultDeviceName;
        bool beacon = true;
        bool stillCopy = true;
        string receivedFolder = "";
        bool refreshAfterTransfer = true;
        try
        {
            if (File.Exists(path))
            {
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int at = line.IndexOf('=');
                    if (at <= 0) continue;
                    string key = line.Substring(0, at).Trim();
                    string value = line.Substring(at + 1).Trim();
                    if (key.Equals("deviceName", StringComparison.OrdinalIgnoreCase))
                    {
                        string clean = CleanName(value);
                        if (clean != null) deviceName = clean;
                    }
                    else if (key.Equals("beacon", StringComparison.OrdinalIgnoreCase))
                    {
                        bool on;
                        if (bool.TryParse(value, out on)) beacon = on;
                    }
                    else if (key.Equals("stillCopy", StringComparison.OrdinalIgnoreCase))
                    {
                        bool on;
                        if (bool.TryParse(value, out on)) stillCopy = on;
                    }
                    else if (key.Equals("receivedFolder", StringComparison.OrdinalIgnoreCase))
                    {
                        // An unusable path in a hand-edited file falls back to the default.
                        receivedFolder = CleanFolder(value) ?? "";
                    }
                    else if (key.Equals("refreshAfterTransfer", StringComparison.OrdinalIgnoreCase))
                    {
                        bool on;
                        if (bool.TryParse(value, out on)) refreshAfterTransfer = on;
                    }
                }
            }
            else if (File.Exists(Path.Combine(dataDirectory, "beacon-off")))
            {
                // Migration: builds before Q60 recorded "off" as a marker file.
                beacon = false;
            }
        }
        catch (Exception)
        {
        }
        return new Settings(path, deviceName, beacon, stillCopy, receivedFolder, refreshAfterTransfer);
    }

    public void SetRefreshAfterTransfer(bool enabled)
    {
        RefreshAfterTransfer = enabled;
        Save();
    }

    public void SetDeviceName(string name)
    {
        DeviceName = name;
        Save();
    }

    public void SetBeacon(bool enabled)
    {
        Beacon = enabled;
        Save();
    }

    public void SetStillCopy(bool enabled)
    {
        StillCopy = enabled;
        Save();
    }

    public void SetReceivedFolder(string folder)
    {
        ReceivedFolder = folder ?? "";
        Save();
    }

    /* Returns the normalised absolute path, or null when the text cannot be a
     * usable folder (empty is a valid value and means "use the default"). */
    public static string CleanFolder(string value)
    {
        if (value == null) return null;
        string folder = value.Trim().Trim('"');
        if (folder.Length == 0) return "";
        try
        {
            return Path.GetFullPath(folder);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The rename worker and the UI thread both save; never write the file twice at once.
    private readonly object _saveGate = new object();

    private void Save()
    {
        lock (_saveGate)
        {
            try
            {
                string directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var text = new StringBuilder();
                text.AppendLine("# DropBridge 设置（关闭托盘后可直接改，下一个启动生效）");
                text.AppendLine("# deviceName: iPhone 隔空投送里显示的名字，1-63 个字符");
                text.AppendLine("# beacon: 是否周期性发蓝牙 beacon 帮 iPhone 发现本机");
                text.AppendLine("# stillCopy: 收到的实况图/HEIC 是否自动生成一份单图 JPG 副本");
                text.AppendLine("# receivedFolder: 接收文件保存到哪个目录（留空 = 包内 data\\received）");
                text.AppendLine("# refreshAfterTransfer: 传完后，等对方离开、不再响应或安静 1 分钟后自动刷新连接，避免手机传一次后看不到本机");
                text.AppendLine("deviceName=" + DeviceName);
                text.AppendLine("beacon=" + (Beacon ? "true" : "false"));
                text.AppendLine("stillCopy=" + (StillCopy ? "true" : "false"));
                text.AppendLine("receivedFolder=" + ReceivedFolder);
                text.AppendLine("refreshAfterTransfer=" + (RefreshAfterTransfer ? "true" : "false"));
                File.WriteAllText(_path, text.ToString(), new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }
    }

    /* Mirrors the receiver's valid_name(): 1-63 characters, no separators, no
     * control characters, no bidi overrides that could disguise the name. */
    public static string CleanName(string value)
    {
        if (value == null) return null;
        string name = value.Trim().TrimEnd('.');
        if (name.Length == 0 || name.Length > MaxNameChars) return null;
        foreach (char c in name)
        {
            if (c < 0x20 || (c >= 0x7f && c <= 0x9f)) return null;
            if (c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' ||
                c == '"' || c == '<' || c == '>' || c == '|') return null;
            if (c >= '\u200b' && c <= '\u200f') return null;
            if (c >= '\u202a' && c <= '\u202e') return null;
            if (c >= '\u2066' && c <= '\u2069') return null;
            if (c == '\ufeff') return null;
        }
        return name;
    }
}

/* Q64: turn a received Live Photo (still + .MOV) or a plain HEIC into one
 * ordinary still JPEG, so it opens in any Windows viewer without the HEIF
 * codec. JPEG stills are skipped by the caller (already viewable); everything
 * else is decoded through WIC (WPF's BitmapDecoder) and re-encoded. */
internal static class StillCopy
{
    public static bool TryCreate(string source, out string target, out string error)
    {
        target = null;
        error = null;
        string temporary = null;
        try
        {
            if (!File.Exists(source))
            {
                error = "missing " + source;
                return false;
            }
            var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                new Uri(source), System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(frame));
            string folder = Path.GetDirectoryName(source);
            string stem = Path.GetFileNameWithoutExtension(source) + "-still";
            string scratch = Path.Combine(folder, Path.GetRandomFileName());
            using (var stream = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporary = scratch;
                encoder.Save(stream);
            }
            // File.Move on the same volume publishes the complete file without
            // overwriting a name claimed by another transfer in the meantime.
            for (int i = 0; i < 10000; i++)
            {
                string suffix = i == 0 ? "" : "-" + i.ToString(CultureInfo.InvariantCulture);
                string candidate = Path.Combine(folder, stem + suffix + ".jpg");
                try
                {
                    File.Move(temporary, candidate);
                    temporary = null;
                    target = candidate;
                    return true;
                }
                catch (IOException collision)
                {
                    int code = collision.HResult & 0xffff;
                    if (code != 80 && code != 183 && !Directory.Exists(candidate)) throw;
                }
            }
            throw new IOException("No free name for " + stem + ".jpg");
        }
        catch (Exception problem)
        {
            error = problem.Message;
            return false;
        }
        finally
        {
            if (temporary != null)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}

/* Q59d: a portable exe has no application identity, so Windows renders the
 * notification header with its generic tile and the raw file name
 * ("DropBridge.exe"). An AppUserModelID plus the per-user registration under
 * Software\Classes\AppUserModelId gives toasts the app name and the icon that
 * sits in the exe, without installing anything. */
internal static class AppIdentity
{
    private const string AppId = "DropBridge.Tray";

    public static void Ensure(string displayName)
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(AppId);
        }
        catch (Exception)
        {
        }

        if (string.IsNullOrEmpty(displayName)) displayName = Settings.DefaultDeviceName;
        try
        {
            // Windows resolves the toast icon from IconUri; it has to be an image
            // file, so prefer the .ico shipped next to the exe and fall back to
            // the exe itself only if the file is missing.
            string icon = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? string.Empty,
                "DropBridge.ico");
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(
                       @"Software\Classes\AppUserModelId\" + AppId))
            {
                if (key == null) return;
                key.SetValue("DisplayName", displayName, RegistryValueKind.String);
                key.SetValue("IconUri", File.Exists(icon) ? icon : Application.ExecutablePath,
                    RegistryValueKind.String);
            }
        }
        catch (Exception)
        {
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    /* Q62: the toast button needs a protocol registration that points at this
     * exe. tools\register.ps1 does the writing (it also stamps the AUMID on the
     * Start-menu shortcut); it is re-run when the package has been moved. */
    public static string RegisteredExe()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                       @"Software\Classes\dropbridge\shell\open\command"))
            {
                if (key == null) return null;
                string command = key.GetValue(null) as string;
                if (string.IsNullOrEmpty(command)) return null;
                // The command is written as: "<exe path>" "%1"
                int first = command.IndexOf('"');
                if (first < 0) return command.Split(' ')[0];
                int second = command.IndexOf('"', first + 1);
                if (second < 0) return null;
                return command.Substring(first + 1, second - first - 1);
            }
        }
        catch (Exception)
        {
        }
        return null;
    }

    public static bool RegistrationCurrent()
    {
        string registered = RegisteredExe();
        return !string.IsNullOrEmpty(registered) &&
               string.Equals(registered, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
    }

    public static bool EnsureRegistration(string root, out string error)
    {
        error = null;
        if (RegistrationCurrent()) return true;
        return RunScript(root, "register.ps1", "", out error);
    }

    public static bool RemoveRegistration(string root, out string error)
    {
        error = null;
        return RunScript(root, "register.ps1", "-Remove", out error);
    }

    private static bool RunScript(string root, string name, string arguments, out string error)
    {
        error = null;
        try
        {
            string script = Path.Combine(root, "tools", name);
            if (!File.Exists(script))
            {
                error = "tools\\" + name + " missing";
                return false;
            }
            var start = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" " + arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            start.EnvironmentVariables["DROPBRIDGE_EXE"] = Application.ExecutablePath;
            int exitCode;
            string stderr;
            if (!HiddenProcess.Run(start, 20000, out exitCode, out stderr))
            {
                error = name + " timed out";
                return false;
            }
            if (exitCode != 0)
            {
                error = name + " exit " + exitCode + ": " + stderr;
                return false;
            }
            return true;
        }
        catch (Exception problem)
        {
            error = problem.Message;
            return false;
        }
    }
}

/* Q62: the toast button is a protocol activation -- Windows launches
 * "DropBridge.exe dropbridge://copy?file=...". A second instance forwards that
 * URI to the running tray over a named pipe; when nothing is running the tray
 * starts normally and replays it once the UI exists. */
internal static class Activation
{
    public const string Scheme = "dropbridge://";
    // Files for the send window (SendText.Join). Only over the pipe: a link in
    // a web page starts with the scheme and can never get here.
    public const string SendPrefix = "send:";
    private const string PipeName = "DropBridge.Activate";

    public static bool IsActivation(string value)
    {
        return !string.IsNullOrEmpty(value) &&
               value.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);
    }

    public static bool Send(string uri)
    {
        try
        {
            using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
            {
                client.Connect(400);
                using (var writer = new StreamWriter(client))
                {
                    writer.WriteLine(uri);
                    writer.Flush();
                }
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void StartServer(Action<string> handler)
    {
        var thread = new Thread(delegate()
        {
            while (true)
            {
                try
                {
                    using (var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1))
                    {
                        server.WaitForConnection();
                        using (var reader = new StreamReader(server))
                        {
                            string line = reader.ReadLine();
                            if (!string.IsNullOrEmpty(line)) handler(line);
                        }
                    }
                }
                catch (Exception)
                {
                    Thread.Sleep(500);
                }
            }
        });
        thread.IsBackground = true;
        thread.Start();
    }

    /* dropbridge://copy?file=<url encoded path> */
    public static string FileFromUri(string uri)
    {
        try
        {
            var parsed = new Uri(uri);
            string query = parsed.Query.TrimStart('?');
            foreach (string pair in query.Split('&'))
            {
                int at = pair.IndexOf('=');
                if (at <= 0) continue;
                if (!pair.Substring(0, at).Equals("file", StringComparison.OrdinalIgnoreCase)) continue;
                // The tray encodes with Uri.EscapeDataString; "+" is a literal plus
                // there, not a space.
                return Uri.UnescapeDataString(pair.Substring(at + 1).Replace("+", "%2B"));
            }
        }
        catch (Exception)
        {
        }
        return null;
    }
}

/* Q62/Q61: one place that puts a received picture on the clipboard as both a
 * bitmap and a file, so "paste" works in chat apps and in Explorer. */
internal static class ClipboardBridge
{
    public static bool Copy(string path, out string error)
    {
        error = null;
        try
        {
            if (!File.Exists(path))
            {
                error = "file not found";
                return false;
            }
            var data = new DataObject();
            Image image = null;
            try
            {
                using (Image loaded = Image.FromFile(path)) image = new Bitmap(loaded);
            }
            catch (Exception)
            {
            }
            if (image != null) data.SetData(DataFormats.Bitmap, true, image);
            data.SetData(DataFormats.FileDrop, true, new[] { path });
            Clipboard.SetDataObject(data, true);
            return true;
        }
        catch (Exception problem)
        {
            error = problem.Message;
            return false;
        }
    }
}

/* Run a redirected helper to completion. Both pipes are drained while the
 * process runs: waiting for exit first deadlocks once a chatty script fills the
 * ~4 KB pipe buffer, and it then only ends at the timeout. Returns false on
 * timeout (the process is killed). */
internal static class HiddenProcess
{
    public static bool Run(ProcessStartInfo start, int timeoutMilliseconds,
                           out int exitCode, out string stderr)
    {
        exitCode = -1;
        stderr = "";
        using (Process process = Process.Start(start))
        {
            System.Threading.Tasks.Task<string> output = process.StandardOutput.ReadToEndAsync();
            System.Threading.Tasks.Task<string> errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMilliseconds))
            {
                try { process.Kill(); }
                catch (Exception) { }
                return false;
            }
            try
            {
                System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { output, errors }, 2000);
                if (errors.IsCompleted) stderr = errors.Result.Trim();
            }
            catch (Exception)
            {
            }
            exitCode = process.ExitCode;
            return true;
        }
    }
}

/* Q62: a real Windows toast with an action button, produced by the in-box
 * Windows PowerShell (WinRT types are not reachable from csc-built .NET
 * Framework code without the Windows SDK). Everything lives in the package. */
internal static class ToastBridge
{
    public static bool Show(string root, string title, string message, string button,
                            string argument, string image, out string error)
    {
        error = null;
        try
        {
            string script = Path.Combine(root, "tools", "toast.ps1");
            if (!File.Exists(script))
            {
                error = "tools\\toast.ps1 missing";
                return false;
            }
            var start = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            start.EnvironmentVariables["DROPBRIDGE_TOAST_TITLE"] = title;
            start.EnvironmentVariables["DROPBRIDGE_TOAST_MESSAGE"] = message ?? "";
            start.EnvironmentVariables["DROPBRIDGE_TOAST_BUTTON"] = button;
            start.EnvironmentVariables["DROPBRIDGE_TOAST_ARGS"] = argument;
            if (!string.IsNullOrEmpty(image)) start.EnvironmentVariables["DROPBRIDGE_TOAST_IMAGE"] = image;
            int exitCode;
            string stderr;
            if (!HiddenProcess.Run(start, 15000, out exitCode, out stderr))
            {
                error = "toast helper timeout";
                return false;
            }
            if (exitCode != 0)
            {
                error = "toast helper exit " + exitCode + ": " + stderr;
                return false;
            }
            return true;
        }
        catch (Exception problem)
        {
            error = problem.Message;
            return false;
        }
    }
}

internal static class Program
{
    private static string ResolveRoot(string argument)
    {
        if (!string.IsNullOrEmpty(argument))
        {
            return Path.GetFullPath(argument);
        }
        string executableDirectory = Path.GetDirectoryName(Application.ExecutablePath);
        // Folder distribution: DropBridge.exe sits at the package root next to
        // backend\. The self-extracting layout keeps it inside backend\ and is
        // still handled by the parent-directory fallback.
        if (Directory.Exists(Path.Combine(executableDirectory, "backend")))
        {
            return executableDirectory;
        }
        string packageRoot = Path.GetDirectoryName(executableDirectory);
        return packageRoot;
    }

    /* Set when the process was started by the toast button and no tray was
     * running yet; TrayApp replays it once the UI is up. */
    internal static string PendingActivation;

    [STAThread]
    private static int Main(string[] args)
    {
        // Q62: "dropbridge://copy?file=..." comes from the toast button. Hand it
        // to the running tray if there is one; otherwise start normally and
        // replay after the tray exists (and keep it out of the switch parser).
        if (args.Length > 0 && Activation.IsActivation(args[0]))
        {
            string activation = args[0];
            if (Activation.Send(activation)) return 0;
            PendingActivation = activation;
            args = new string[0];
        }

        // The "Send to" shortcut: Explorer adds the files after the switch.
        if (args.Length > 0 && args[0] == "--send")
        {
            var files = new List<string>();
            for (int index = 1; index < args.Length; index++) files.Add(Path.GetFullPath(args[index]));
            string request = Activation.SendPrefix + SendText.Join(files);
            if (Activation.Send(request)) return 0;
            PendingActivation = request;
            args = new string[0];
        }

        string rootArgument = null;
        string output = null;
        bool check = false;
        int smokeSeconds = -1;
        int autoExitSeconds = -1;
        int autostart = 0;
        int channel = 149;
        int width = 80;
        string channelSequence = "social";
        bool tcpMerge = true;
        bool allowSend = true;
        int streams = 1;
        string dataArgument = null;
        for (int index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--root":
                    if (index + 1 < args.Length) rootArgument = args[++index];
                    break;
                case "--data":
                    if (index + 1 < args.Length) dataArgument = args[++index];
                    break;
                case "--check":
                    check = true;
                    break;
                case "--out":
                    if (index + 1 < args.Length) output = args[++index];
                    break;
                case "--smoke":
                    if (index + 1 < args.Length) int.TryParse(args[++index], out smokeSeconds);
                    break;
                case "--auto-exit":
                    if (index + 1 < args.Length) int.TryParse(args[++index], out autoExitSeconds);
                    break;
                case "--channel":
                    if (index + 1 < args.Length) int.TryParse(args[++index], out channel);
                    break;
                case "--width":
                    if (index + 1 < args.Length) int.TryParse(args[++index], out width);
                    break;
                case "--chanseq":
                    if (index + 1 >= args.Length) return 2;
                    channelSequence = args[++index];
                    if (channelSequence != "social" && channelSequence != "fixed") return 2;
                    break;
                case "--no-tcp-merge":
                    tcpMerge = false;
                    break;
                case "--allow-send": // the default since 2026-12-15
                    allowSend = true;
                    break;
                case "--no-send":
                    allowSend = false;
                    break;
                case "--streams":
                    // Diagnostic A/B of what awdld advertises; 1 is the honest
                    // value for this 1T1R radio and stays the default.
                    if (index + 1 < args.Length && int.TryParse(args[++index], out streams) &&
                        (streams == 1 || streams == 2))
                    {
                        break;
                    }
                    return 2;
                case "--install-driver":
                    {
                        bool quiet = false;
                        string installRoot = null;
                        string installLog = null;
                        for (int extra = index + 1; extra < args.Length; extra++)
                        {
                            if (args[extra] == "--quiet") quiet = true;
                            else if (args[extra] == "--root" && extra + 1 < args.Length) installRoot = args[++extra];
                            else if (args[extra] == "--log" && extra + 1 < args.Length) installLog = args[++extra];
                        }
                        string resolved = ResolveRoot(installRoot);
                        // The tray passes its own log path so the elevated
                        // helper writes where the tray will tell the user to look.
                        string log = string.IsNullOrEmpty(installLog)
                            ? Path.Combine(resolved, "data", "logs", "driver-install.txt")
                            : installLog;
                        return RadioBinding.Install(resolved, quiet, log);
                    }
                case "--reserve-ports":
                    {
                        string reserveLog = null;
                        for (int extra = index + 1; extra < args.Length; extra++)
                        {
                            if (args[extra] == "--log" && extra + 1 < args.Length) reserveLog = args[++extra];
                        }
                        if (string.IsNullOrEmpty(reserveLog))
                        {
                            reserveLog = Path.Combine(ResolveRoot(null), "data", "logs", "port-reserve.txt");
                        }
                        return PortReservation.Reserve(reserveLog);
                    }
                case "--hide-driver-update":
                    {
                        string hideLog = null;
                        for (int extra = index + 1; extra < args.Length; extra++)
                        {
                            if (args[extra] == "--log" && extra + 1 < args.Length) hideLog = args[++extra];
                        }
                        if (string.IsNullOrEmpty(hideLog))
                        {
                            hideLog = Path.Combine(ResolveRoot(null), "data", "logs", "driver-install.txt");
                        }
                        return RadioBinding.HideDriverUpdates(hideLog);
                    }
                case "--autostart-on":
                    autostart = 1;
                    break;
                case "--autostart-off":
                    autostart = -1;
                    break;
            }
        }

        Supervisor.AllowSend = allowSend;
        Supervisor.AwdldStreams = streams;

        if (autostart != 0)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(
                       @"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                // Same value the tray writes and checks (the stub in the
                // single-exe layout, not this build's app\<build> copy).
                if (autostart > 0) key.SetValue("DropBridge", TrayApp.AutostartValue());
                else key.DeleteValue("DropBridge", false);
            }
            return 0;
        }

        string root = ResolveRoot(rootArgument);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");

        // A mistyped switch used to fall through to the tray and start a chain,
        // which looks like "the argument was ignored". Fail fast instead: the
        // first argument must be one of the switches below.
        string[] knownSwitches =
        {
            "--root", "--data", "--check", "--out", "--smoke", "--auto-exit",
            "--channel", "--width", "--chanseq", "--no-tcp-merge", "--allow-send", "--no-send",
            "--autostart-on", "--autostart-off", "--install-driver", "--streams",
            "--reserve-ports", "--hide-driver-update",
        };
        if (args.Length > 0 && Array.IndexOf(knownSwitches, args[0]) < 0)
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "data", "logs"));
                File.AppendAllText(Path.Combine(root, "data", "logs", "supervisor.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " unknown arguments: " +
                    string.Join(" ", args) + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
            }
            return 2;
        }

        if (check)
        {
            var supervisor = new Supervisor(root, stamp, false, channel, width, dataArgument, channelSequence, tcpMerge);
            string plan = supervisor.Plan();
            if (string.IsNullOrEmpty(output))
            {
                output = Path.Combine(root, "data", "check.txt");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output)));
            File.WriteAllText(output, plan, Encoding.UTF8);
            return supervisor.Validate().Count == 0 ? 0 : 1;
        }

        if (smokeSeconds > 0)
        {
            // Hold the tray's mutex: with a tray running, the port check would
            // "reclaim" (kill) the tray's live backends as leftovers.
            bool smokeOwnsTray;
            using (var mutex = new Mutex(true, @"Local\DropBridge-tray", out smokeOwnsTray))
            {
                var supervisor = new Supervisor(root, stamp, true, channel, width, dataArgument, channelSequence, tcpMerge);
                if (!smokeOwnsTray)
                {
                    File.WriteAllText(Path.Combine(supervisor.LogDirectory, "smoke.txt"),
                        "started=False" + Environment.NewLine +
                        "error=a DropBridge tray is running; exit it before --smoke" + Environment.NewLine,
                        Encoding.UTF8);
                    return 1;
                }
                string error;
                bool started = supervisor.StartAll(180, out error);
                var report = new StringBuilder();
                report.AppendLine("started=" + started);
                report.AppendLine("error=" + (error ?? ""));
                report.AppendLine("allAlive=" + supervisor.AllAlive);
                report.AppendLine("logs=" + supervisor.LogDirectory);
                Thread.Sleep(smokeSeconds * 1000);
                report.AppendLine("allAliveAfterWait=" + supervisor.AllAlive);
                supervisor.StopAll();
                File.WriteAllText(Path.Combine(supervisor.LogDirectory, "smoke.txt"),
                    report.ToString(), Encoding.UTF8);
                return started ? 0 : 1;
            }
        }

        bool created;
        using (var mutex = new Mutex(true, @"Local\DropBridge-tray", out created))
        {
            if (!created) return 0;
            Application.EnableVisualStyles();
            var supervisor = new Supervisor(root, stamp, true, channel, width, dataArgument, channelSequence, tcpMerge);
            // Q59d: only the tray instance owns the notification identity. Doing it
            // in Main would let "--check" from a scratch copy point IconUri at that
            // copy; the identity has to name the package the user actually runs.
            // Q60: the display name follows the configured device name.
            AppIdentity.Ensure(supervisor.Prefs.DeviceName);
            using (var context = new TrayApp(supervisor, autoExitSeconds))
            {
                Application.Run(context);
            }
        }
        return 0;
    }
}
