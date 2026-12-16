using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Win32;

// The tray still owns the WinForms message loop. Only create WPF views when
// requested, with all markup embedded by Build-Supervisor.ps1.
internal abstract class BridgeWindow : Window
{
    internal readonly FrameworkElement View;
    private bool? _dark;

    protected BridgeWindow(string view, string title, double width, double height, bool resizable)
    {
        Title = title;
        WindowStyle = WindowStyle.None;
        ResizeMode = resizable ? ResizeMode.CanResize : ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Width = Math.Min(width, SystemParameters.WorkArea.Width);
        Height = Math.Min(height, SystemParameters.WorkArea.Height);
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI, Microsoft YaHei");
        FontSize = 14;
        Language = System.Windows.Markup.XmlLanguage.GetLanguage("zh-CN");
        WindowChrome.SetWindowChrome(this, new WindowChrome {
            CaptionHeight = 42, ResizeBorderThickness = new Thickness(resizable ? 5 : 0),
            CornerRadius = new CornerRadius(14), GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });

        Resources = (ResourceDictionary)LoadView("BridgeStyles.xaml");
        ApplyTheme(AppsAreDark());
        Activated += delegate { ApplyTheme(AppsAreDark()); };
        SetResourceReference(BackgroundProperty, "Canvas");
        SetResourceReference(ForegroundProperty, "Ink");
        View = (FrameworkElement)LoadView(view);
        Content = View;
        Part<Button>("CloseWindow").Click += delegate { Close(); };
        if (resizable)
        {
            Part<Button>("Minimize").Click += delegate { WindowState = WindowState.Minimized; };
            Part<Button>("Zoom").Click += delegate {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            };
        }
    }

    private static object LoadView(string name)
    {
        using (Stream stream = typeof(BridgeWindow).Assembly.GetManifestResourceStream(name))
        {
            if (stream == null) throw new InvalidOperationException("Missing embedded view " + name);
            return XamlReader.Load(stream);
        }
    }

    protected T Part<T>(string name) where T : FrameworkElement
    {
        return (T)View.FindName(name);
    }

    internal static bool AppsAreDark()
    {
        try
        {
            return Convert.ToInt32(Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1)) == 0;
        }
        catch (Exception) { return false; }
    }

    internal void ApplyTheme(bool dark)
    {
        if (_dark == dark) return;
        _dark = dark;
        BrushPair("Canvas",    "#F5F6FA", "#1B1C20");
        BrushPair("Ink",       "#1C1D21", "#F5F5F7");
        BrushPair("Muted",     "#626874", "#B3B6BF");
        BrushPair("Tint",      "#0066D6", "#65B3FF");
        BrushPair("Action",    "#0071E3", "#0A72E6");
        BrushPair("Panel",     "#FCFFFFFF", "#FF292A30");
        BrushPair("Line",      "#130C264F", "#1EFFFFFF");
        BrushPair("Hover",     "#0E162D54", "#17FFFFFF");
        BrushPair("Selection", "#160078FF", "#330A84FF");
        BrushPair("Track",     "#DFE3EB", "#44454B");
        BrushPair("Success",   "#157549", "#5BDB98");
        BrushPair("Warning",   "#B14318", "#FFAB70");
        BrushPair("Waves",     "#295398ED", "#3D5298EC");
        BrushPair("Halo",      "#2567C3FF", "#354396F7");
        BrushPair("Mist",      "#176D80FF", "#264961D0");
    }

    private void BrushPair(string key, string light, string dark)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_dark == true ? dark : light));
        brush.Freeze();
        Resources[key] = brush;
    }
}

internal sealed class ReceiveDialog : BridgeWindow
{
    public readonly string RequestId;
    public string Decision { get; private set; }

    public ReceiveDialog(System.Collections.Generic.Dictionary<string, object> message)
        : base("ReceiveDialog.xaml", "隔空投送 · DropBridge", 444, 398, false)
    {
        Topmost = true;
        Decision = "reject";
        RequestId = SendText.Text(message, "id");
        Part<TextBlock>("Sender").Text = SendText.Text(message, "sender");
        string kind = SendText.Kind(SendText.Text(message, "model") ?? "");
        Part<TextBlock>("Summary").Text = (kind == "" ? "" : kind + "  ·  ") + SendText.Text(message, "summary");
        object value;
        var files = Part<StackPanel>("Names");
        if (message.TryGetValue("names", out value) && value is object[])
            foreach (string name in (object[])value)
                files.Children.Add(new TextBlock { Text = name, ToolTip = name,
                    TextTrimming = TextTrimming.CharacterEllipsis, LineHeight = 21 });
        var trust = Part<CheckBox>("Trust");
        trust.IsEnabled = message.TryGetValue("canTrust", out value) && object.Equals(value, true);
        if (!trust.IsEnabled)
            Part<TextBlock>("TrustHint").Text = "对方未提供设备密钥，仅可接受本次传输。";
        Part<Button>("Accept").Click += delegate
        {
            Decision = trust.IsEnabled && trust.IsChecked == true ? "trust" : "accept";
            Close();
        };
        Part<Button>("Reject").Click += delegate { Close(); };
        PreviewKeyDown += delegate(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape) Close();
        };
    }
}

internal sealed class DeviceNameDialog : BridgeWindow
{
    private readonly TextBox _name;
    private readonly Button _save;

    public DeviceNameDialog(string current)
        : base("DeviceName.xaml", "设备名称", 440, 250, false)
    {
        _name = Part<TextBox>("DeviceName");
        _save = Part<Button>("Save");
        _name.Text = current ?? "";
        _name.TextChanged += delegate { ValidateName(); };
        _save.Click += delegate { DialogResult = true; };
        Loaded += delegate { _name.Focus(); _name.SelectAll(); };
        ValidateName();
    }

    public string Value { get { return Settings.CleanName(_name.Text); } }

    private void ValidateName()
    {
        string clean = Value;
        var hint = Part<TextBlock>("Hint");
        Part<TextBlock>("Count").Text = _name.Text.Length + " / " + Settings.MaxNameChars;
        _save.IsEnabled = clean != null;
        hint.SetResourceReference(TextBlock.ForegroundProperty, clean == null ? "Warning" : "Muted");
        if (clean != null)
            hint.Text = clean == _name.Text ? "" : "将保存为「" + clean + "」";
        else if (string.IsNullOrWhiteSpace(_name.Text.Trim().TrimEnd('.')))
            hint.Text = "请输入设备名称。";
        else if (_name.Text.Trim().TrimEnd('.').Length > Settings.MaxNameChars)
            hint.Text = "名称不能超过 " + Settings.MaxNameChars + " 个字符。";
        else
            hint.Text = "请移除 \\ / : * ? \" < > | 或不可见的控制字符。";
    }
}
