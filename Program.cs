using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;
using WF = System.Windows.Forms;

static class Program
{
    [STAThread] static void Main()
    {
        using var mutex = new Mutex(true, "PCIsland.Single", out bool first);
        if (first) new Application().Run(new Island());
    }
}

class Island : Window
{
    readonly TextBlock clock = Text(16), stats = Text(12), song = Text(13), note = Text(14), elapsed = Text(11), length_ = Text(11), status = Text(11);
    readonly Dictionary<string, DateTime> starts = new();
    readonly StackPanel card = new();
    TextBlock playIcon;
    string trackKey;
    readonly Image cover = new() { Width = 56, Height = 56 };
    readonly ProgressBar progress = new() { Height = 3, Maximum = 1, Margin = new(0, 6, 0, 6) };
    readonly StackPanel media = new(), body = new();
    readonly Border capsule = new() { Background = Brushes.Black, CornerRadius = new(20), Width = 130, Height = 40,
        VerticalAlignment = VerticalAlignment.Top, Padding = new(14, 9, 14, 9), ClipToBounds = true };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly Stats sys = new();
    readonly Fps fps = new();
    readonly HashSet<uint> seen = new();
    GlobalSystemMediaTransportControlsSessionManager manager;
    GlobalSystemMediaTransportControlsSession session;
    UserNotificationListener listener;
    WF.NotifyIcon tray;
    bool open, busy, primed, clickThrough;
    int gamePid;
    DateTime gameStart, noteUntil;

    static TextBlock Text(double size) => new() { Foreground = Brushes.White, FontSize = size,
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };

    public Island()
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        Topmost = true; ShowInTaskbar = false; ShowActivated = false;
        Width = 520; Height = 400; Top = 6; Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        RoundButton(buttons, "\uE892", false, async () => { if (session != null) await session.TrySkipPreviousAsync(); });
        playIcon = RoundButton(buttons, "\uE768", true, async () => { if (session != null) await session.TryTogglePlayPauseAsync(); });
        RoundButton(buttons, "\uE893", false, async () => { if (session != null) await session.TrySkipNextAsync(); });
        var track = new DockPanel();
        cover.Stretch = Stretch.UniformToFill; cover.Clip = new RectangleGeometry(new Rect(0, 0, 56, 56), 10, 10);
        cover.Margin = new(0, 0, 12, 0); song.TextAlignment = TextAlignment.Left; song.VerticalAlignment = VerticalAlignment.Center;
        track.Children.Add(cover); track.Children.Add(song);
        var times = new DockPanel();
        DockPanel.SetDock(length_, Dock.Right);
        progress.Foreground = Brushes.White; progress.Background = new SolidColorBrush(Color.FromRgb(60, 60, 60));
        progress.BorderThickness = new(0); progress.Margin = new(8, 0, 8, 0);
        times.Children.Add(length_); times.Children.Add(elapsed); times.Children.Add(progress);
        times.Margin = new(0, 10, 0, 6);
        foreach (UIElement e in new UIElement[] { track, times, buttons }) media.Children.Add(e);
        foreach (UIElement e in new UIElement[] { media, status }) body.Children.Add(e);
        var header = new DockPanel();
        var close = Text(14); close.Text = "✕"; close.Foreground = Brushes.Gray; close.Cursor = System.Windows.Input.Cursors.Hand;
        close.MouseLeftButtonUp += (_, e) => { e.Handled = true; noteUntil = default; Render(); };
        DockPanel.SetDock(close, Dock.Right);
        var app = Text(12); app.Text = "💬  Telegram"; app.TextAlignment = TextAlignment.Left;
        header.Children.Add(close); header.Children.Add(app);
        note.TextAlignment = TextAlignment.Left; note.Margin = new(0, 6, 0, 0); note.MaxHeight = 90;
        card.Children.Add(header); card.Children.Add(note);
        stats.TextWrapping = TextWrapping.NoWrap;
        var root = new StackPanel();
        foreach (UIElement e in new UIElement[] { clock, stats, card, body }) root.Children.Add(e);
        capsule.Child = root; Content = capsule;
        capsule.MouseLeftButtonUp += (_, _) => { open = !open; Render(); };

        SourceInitialized += (_, _) => SetStyle(false);
        Loaded += async (_, _) =>
        {
            SetupTray();
            try { manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); }
            catch (Exception e) { status.Text = "Медиа: " + e.Message; }
            try
            {
                listener = UserNotificationListener.Current;
                var access = await listener.RequestAccessAsync();
                if (access != UserNotificationListenerAccessStatus.Allowed)
                { listener = null; status.Text = "Нет доступа к уведомлениям Windows"; }
            }
            catch (Exception e) { listener = null; status.Text = "Уведомления недоступны: " + e.Message; }
            timer.Tick += async (_, _) =>
            {
                if (busy) return;
                busy = true;
                try
                {
                    DetectGame();
                    try { await UpdateMedia(); } catch (Exception e) { status.Text = "Медиа: " + e.Message; }
                    try { await UpdateNotes(); } catch (Exception e) { status.Text = "Уведомления: " + e.Message; }
                    Render();
                }
                finally { busy = false; }
            };
            timer.Start(); Render();
        };
        Closed += (_, _) => { fps.Stop(); tray?.Dispose(); };
    }

    static TextBlock RoundButton(Panel panel, string glyph, bool round, Action action)
    {
        var icon = Text(18);
        icon.Text = glyph; icon.FontFamily = new FontFamily("Segoe MDL2 Assets");
        icon.VerticalAlignment = VerticalAlignment.Center;
        if (round) icon.Foreground = Brushes.Black;
        var b = new Border { Child = icon, Width = 46, Height = 46, CornerRadius = new(23), Margin = new(12, 0, 12, 0),
            Background = round ? Brushes.White : Brushes.Transparent, Cursor = System.Windows.Input.Cursors.Hand };
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; action(); };
        panel.Children.Add(b);
        return icon;
    }

    void SetupTray()
    {
        var menu = new WF.ContextMenuStrip();
        menu.Items.Add("Открыть / закрыть меню", null, (_, _) => { open = !open; Render(); });
        menu.Items.Add("Выход", null, (_, _) => Close());
        tray = new WF.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "PC Dynamic Island",
            ContextMenuStrip = menu, Visible = true };
    }

    // Не забирает фокус; в игре пропускает мышь сквозь себя
    void SetStyle(bool through)
    {
        clickThrough = through;
        var h = new WindowInteropHelper(this).Handle;
        int style = Native.GetWindowLong(h, -20) | 0x08000000 | 0x80;
        Native.SetWindowLong(h, -20, through ? style | 0x20 : style & ~0x20);
    }

    void DetectGame()
    {
        var h = Native.GetForegroundWindow();
        Native.GetWindowThreadProcessId(h, out int pid);
        if (pid == Environment.ProcessId) return;
        bool game = false;
        string key = "";
        try
        {
            using var p = Process.GetProcessById(pid);
            string name = p.ProcessName.ToLowerInvariant();
            key = name + ":" + pid;
            string[] skip = { "explorer", "chrome", "msedge", "firefox", "opera", "browser", "vlc", "mpc-hc64",
                "telegram", "powerpnt", "applicationframehost", "searchhost", "shellexperiencehost" };
            var screen = WF.Screen.FromHandle(h).Bounds;
            Native.GetWindowRect(h, out var r);
            bool full = r.L <= screen.Left && r.T <= screen.Top && r.R >= screen.Right && r.B >= screen.Bottom;
            string path = "";
            try { path = p.MainModule?.FileName ?? ""; } catch { /* защищённый процесс */ }
            game = !skip.Contains(name) && (full || path.Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase));
        }
        catch (ArgumentException) { }
        int next = game ? pid : 0;
        if (next == gamePid) return;
        gamePid = next; fps.Stop();
        if (game)
        {
            if (!starts.ContainsKey(key)) starts[key] = DateTime.Now;
            gameStart = starts[key];
        }
        if (game) { fps.Start(pid); open = false; }
    }

    async System.Threading.Tasks.Task UpdateMedia()
    {
        var all = manager?.GetSessions();
        session = all?.FirstOrDefault(x => x.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
            ?? manager?.GetCurrentSession() ?? all?.FirstOrDefault();
        if (session == null) { trackKey = null; return; }
        var info = await session.TryGetMediaPropertiesAsync();
        string key = info.Title + "|" + info.Artist;
        if (trackKey != key || cover.Source == null)
        {
            trackKey = key; cover.Source = null;
            string source = session.SourceAppUserModelId;
            source = source.Contains("Yandex", StringComparison.OrdinalIgnoreCase) ? "Yandex" : source.Replace(".exe", "");
            song.Text = info.Title + "\n" + info.Artist + " · " + source;
            if (info.Thumbnail != null)
            {
                using var stream = await info.Thumbnail.OpenReadAsync();
                var image = new BitmapImage();
                image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream.AsStreamForRead(); image.EndInit();
                cover.Source = image;
            }
        }
        var t = session.GetTimelineProperties();
        var pos = t.Position;
        if (session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
            pos += DateTimeOffset.Now - t.LastUpdatedTime;
        double length = (t.EndTime - t.StartTime).TotalSeconds;
        bool playing = session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        playIcon.Text = playing ? "\uE769" : "\uE768";
        elapsed.Text = Clock(pos - t.StartTime); length_.Text = Clock(t.EndTime - t.StartTime);
        progress.Value = length > 0 ? Math.Clamp((pos - t.StartTime).TotalSeconds / length, 0, 1) : 0;
    }

    static string Clock(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t < TimeSpan.Zero ? "0:00" : t.ToString(@"m\:ss");

    async System.Threading.Tasks.Task UpdateNotes()
    {
        if (listener == null) return;
        foreach (var n in await listener.GetNotificationsAsync(NotificationKinds.Toast))
        {
            if (!seen.Add(n.Id) || !primed) continue;
            try
            {
                if (n.AppInfo?.DisplayInfo.DisplayName.Contains("Telegram", StringComparison.OrdinalIgnoreCase) != true) continue;
                var binding = n.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (binding == null) continue;
                var lines = binding.GetTextElements().Select(x => x.Text).ToList();
                if (lines.Count == 0) continue;
                note.Inlines.Clear();
                note.Inlines.Add(new System.Windows.Documents.Run(lines[0]) { FontWeight = FontWeights.Bold });
                note.Inlines.Add(new System.Windows.Documents.Run("\n" + string.Join("\n", lines.Skip(1))));
                noteUntil = DateTime.Now.AddSeconds(6);
                listener.RemoveNotification(n.Id);
            }
            catch (Exception e) { status.Text = "Уведомление: " + e.Message; }
        }
        primed = true;
    }

    void Render()
    {
        bool game = gamePid != 0, message = DateTime.Now < noteUntil;
        if (clickThrough != game) SetStyle(game);
        clock.Text = DateTime.Now.ToString("HH:mm");
        clock.FontSize = open ? 34 : 16;
        clock.TextAlignment = open ? TextAlignment.Left : TextAlignment.Center;
        if (open) clock.Text += "\n" + DateTime.Now.ToString("dddd, d MMMM", new CultureInfo("ru-RU"));
        clock.Visibility = game && !open ? Visibility.Collapsed : Visibility.Visible;
        if (game)
        {
            var (cpu, gpu, ram, ping) = sys.Read();
            double? f = fps.Value;
            var green = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            stats.Inlines.Clear();
            void Add(string text, Brush color, double size = 13) => stats.Inlines.Add(
                new System.Windows.Documents.Run(text) { Foreground = color, FontSize = size, FontWeight = FontWeights.SemiBold });
            Add(f.HasValue ? f.Value.ToString("0") : "—", green, 16); Add(" FPS  │  ", Brushes.Gray, 10);
            Add("CPU ", Brushes.Gray, 10); Add($"{cpu:0}%  ", Brushes.White);
            Add("GPU ", Brushes.Gray, 10); Add(gpu.HasValue ? $"{gpu:0}%  " : "—  ", Brushes.White);
            Add("RAM ", Brushes.Gray, 10); Add($"{ram}%", Brushes.White);
            Add("  │  PING ", Brushes.Gray, 10); Add(ping.HasValue ? ping + "мс" : "—", green);
            var time = DateTime.Now - gameStart;
            Add("  │  ◷ ", Brushes.Gray, 11); Add(time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss"), Brushes.White);
            if (fps.Error != null) Add("\n" + fps.Error, Brushes.Gray, 10);
        }
        stats.Visibility = game ? Visibility.Visible : Visibility.Collapsed;
        card.Visibility = message ? Visibility.Visible : Visibility.Collapsed;
        body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        media.Visibility = session != null ? Visibility.Visible : Visibility.Collapsed;
        if (open && session == null && status.Text == "") status.Text = "Windows не видит воспроизведения";
        else if (session != null && status.Text == "Windows не видит воспроизведения") status.Text = "";

        double width = open || message ? 400 : 130;
        if (game)
        {
            stats.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            width = Math.Max(open || message ? 400 : 0, stats.DesiredSize.Width + 32);
        }
        var root = (FrameworkElement)capsule.Child;
        root.Width = width - 28;
        root.Measure(new Size(width - 28, double.PositiveInfinity));
        Animate(WidthProperty, width);
        Animate(HeightProperty, Math.Max(40, root.DesiredSize.Height + 18));
    }

    void Animate(DependencyProperty p, double to) => capsule.BeginAnimation(p,
        new DoubleAnimation(to, TimeSpan.FromMilliseconds(250)) { EasingFunction = new CubicEase() });
}

class Stats
{
    long idle, total;
    int? ping;
    bool pinging;
    Dictionary<string, CounterSample> last = new();

    public (double, double?, uint, int?) Read()
    {
        Native.GetSystemTimes(out long i, out long k, out long u);
        double cpu = total == 0 || k + u == total ? 0 : 100.0 * (1 - (double)(i - idle) / (k + u - total));
        idle = i; total = k + u;
        var mem = new Native.Memory { Length = 64 };
        Native.GlobalMemoryStatusEx(ref mem);
        PingAsync();
        return (cpu, Gpu(), mem.Load, ping);
    }

    double? Gpu()
    {
        try
        {
            var data = new PerformanceCounterCategory("GPU Engine").ReadCategory()["Utilization Percentage"];
            var now = new Dictionary<string, CounterSample>();
            var engines = new Dictionary<string, double>();
            foreach (InstanceData d in data.Values)
            {
                now[d.InstanceName] = d.Sample;
                if (!last.TryGetValue(d.InstanceName, out var old)) continue;
                // одна физическая единица GPU = luid + phys + eng
                int at = d.InstanceName.IndexOf("luid", StringComparison.Ordinal);
                string key = at < 0 ? d.InstanceName : d.InstanceName[at..];
                engines[key] = engines.GetValueOrDefault(key) + CounterSample.Calculate(old, d.Sample);
            }
            last = now;
            return engines.Count == 0 ? null : Math.Min(100, engines.Values.Max());
        }
        catch { return null; }
    }

    async void PingAsync()
    {
        if (pinging) return;
        pinging = true;
        try
        {
            using var p = new Ping();
            var r = await p.SendPingAsync("1.1.1.1", 900);
            ping = r.Status == IPStatus.Success ? (int)r.RoundtripTime : null;
        }
        catch { ping = null; }
        pinging = false;
    }
}

class Fps
{
    Process process;
    readonly Queue<(DateTime at, double ms)> frames = new();
    public string Error { get; private set; }

    public double? Value
    {
        get
        {
            lock (frames)
            {
                while (frames.Count > 0 && (DateTime.UtcNow - frames.Peek().at).TotalSeconds > 2) frames.Dequeue();
                return frames.Count == 0 ? null : 1000 / frames.Average(f => f.ms);
            }
        }
    }

    public void Start(int pid)
    {
        Error = null;
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "PresentMon.exe"),
            $"--process_id {pid} --output_stdout --v1_metrics --session_name PCIsland --stop_existing_session")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        try
        {
            process = new Process { StartInfo = info };
            int column = -1;
            process.OutputDataReceived += (_, e) =>
            {
                var cells = e.Data?.Split(',');
                if (cells == null) return;
                if (column < 0) { column = Array.FindIndex(cells, c => c.Equals("msBetweenPresents", StringComparison.OrdinalIgnoreCase)); return; }
                if (column < cells.Length && double.TryParse(cells[column], NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) && ms > 0)
                    lock (frames) frames.Enqueue((DateTime.UtcNow, ms));
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data?.Contains("error", StringComparison.OrdinalIgnoreCase) == true) Error = "PresentMon: " + e.Data;
            };
            process.Start(); process.BeginOutputReadLine(); process.BeginErrorReadLine();
        }
        catch (Exception e) { Error = "PresentMon: " + e.Message; process = null; }
    }

    public void Stop()
    {
        try { process?.Kill(); } catch (InvalidOperationException) { }
        process = null;
        lock (frames) frames.Clear();
    }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct Memory
    { public uint Length, Load; public ulong A, B, C, D, E, F, G; }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref Memory m);
}
