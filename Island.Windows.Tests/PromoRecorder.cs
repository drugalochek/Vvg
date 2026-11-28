using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Island;

/// <summary>
/// Records the real production MainWindow and SnipWindow (real XAML, real code, real animations)
/// into alpha video for the promo clip. Data that normally comes from the PC (music, weather,
/// system load) is injected; everything that is drawn is drawn by Moku itself.
/// </summary>
internal static class PromoRecorder
{
    const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const double S = 2;               // device scale of the recording (200 %)
    const int CW = 1600, CH = 1000;   // fixed canvas in pixels, island centred horizontally at the top

    static string _out = "";
    static string _ffmpeg = "ffmpeg";
    static MainWindow _win = null!;
    static FrameworkElement _content = null!;
    static Process? _ff;
    static Stream? _ffIn;
    static readonly Stopwatch _sw = new();
    static readonly List<double> _times = new();
    static readonly List<int> _widths = new();
    static readonly Dictionary<string, double[]> _targets = new();
    static readonly List<object> _marks = new();
    static readonly List<string> _log = new();
    static bool _recording, _musicOn;
    static double _lastCap = -1000, _musicStart;
    static int _lastBeat = -1;
    static RenderTargetBitmap? _rtb;
    static byte[] _tmp = Array.Empty<byte>();
    static readonly byte[] _canvas = new byte[CW * CH * 4];
    static object? _audio;
    static FieldInfo? _fAct, _fMid, _fHigh, _fBass, _fBeat;

    static void Log(string s) { Console.WriteLine("PROMO " + s); _log.Add(s); }

    static FieldInfo? FindField(Type? t, string name)
    {
        for (; t != null; t = t.BaseType) { var f = t.GetField(name, F); if (f != null) return f; }
        return null;
    }
    static object? Get(object o, string name)
    {
        var f = FindField(o.GetType(), name); if (f != null) return f.GetValue(o);
        var p = o.GetType().GetProperty(name, F); if (p != null) return p.GetValue(o);
        throw new MissingMemberException(o.GetType().Name, name);
    }
    static void Set(object o, string name, object? v)
    {
        var f = FindField(o.GetType(), name);
        if (f != null) { f.SetValue(o, v); return; }
        var p = o.GetType().GetProperty(name, F); if (p != null) { p.SetValue(o, v); return; }
        throw new MissingMemberException(o.GetType().Name, name);
    }
    static object? Call(object o, string name, params object?[] args)
    {
        var m = o.GetType().GetMethods(F).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length)
            ?? throw new MissingMethodException(o.GetType().Name, name);
        return m.Invoke(o, args);
    }
    static void SetEnum(object o, string field, int value)
    {
        var f = FindField(o.GetType(), field)!; f.SetValue(o, Enum.ToObject(f.FieldType, value));
    }
    static void Mark(string name)
    {
        _marks.Add(new { name, ms = _sw.Elapsed.TotalMilliseconds, frame = _times.Count });
        Log($"mark {name} @ {_sw.Elapsed.TotalMilliseconds:F0} ms, frame {_times.Count}");
    }

    // ------------------------------------------------------------------ ffmpeg sinks
    static Process StartFfmpeg(int w, int h, string codec, string output, out Stream stdin)
    {
        var psi = new ProcessStartInfo(_ffmpeg)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, CreateNoWindow = true,
            Arguments = $"-y -hide_banner -loglevel error -f rawvideo -pix_fmt bgra -s {w}x{h} -r 30 -i - {codec} \"{output}\""
        };
        var p = Process.Start(psi)!;
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Console.Error.WriteLine("ffmpeg: " + e.Data); };
        p.BeginErrorReadLine();
        stdin = p.StandardInput.BaseStream;
        return p;
    }
    static void StopFfmpeg(Process p, Stream stdin)
    {
        stdin.Flush(); stdin.Close();
        if (!p.WaitForExit(900_000)) { p.Kill(); throw new TimeoutException("ffmpeg did not finish"); }
        Log("ffmpeg exit " + p.ExitCode);
    }

    // ------------------------------------------------------------------ capture
    static void CaptureIsland()
    {
        double w = _content.ActualWidth, h = _content.ActualHeight;
        if (w < 1 || h < 1) return;
        int pw = (int)Math.Ceiling(w * S), ph = (int)Math.Ceiling(h * S);
        if (_rtb == null || _rtb.PixelWidth != pw || _rtb.PixelHeight != ph)
            _rtb = new RenderTargetBitmap(pw, ph, 96 * S, 96 * S, PixelFormats.Pbgra32);
        else _rtb.Clear();
        _rtb.Render(_content);
        int stride = pw * 4;
        if (_tmp.Length < stride * ph) _tmp = new byte[stride * ph];
        _rtb.CopyPixels(_tmp, stride, 0);
        Array.Clear(_canvas);
        int ox = (CW - pw) / 2;
        int sx = Math.Max(0, -ox), dx = Math.Max(0, ox), n = Math.Min(pw - sx, CW - dx);
        for (int y = 0; y < Math.Min(ph, CH); y++)
            if (n > 0) Buffer.BlockCopy(_tmp, y * stride + sx * 4, _canvas, (y * CW + dx) * 4, n * 4);
        _ffIn!.Write(_canvas, 0, _canvas.Length);
        _times.Add(_sw.Elapsed.TotalMilliseconds);
        _widths.Add(pw);
    }

    static void SimulateAudio()
    {
        if (_audio == null || _fAct == null) return;
        if (!_musicOn)
        {
            _fAct.SetValue(_audio, 0f); _fMid!.SetValue(_audio, 0f); _fHigh!.SetValue(_audio, 0f); _fBass?.SetValue(_audio, 0f);
            return;
        }
        double t = _sw.Elapsed.TotalSeconds - _musicStart;
        double bp = (t * 2.0) % 1.0;                               // 120 BPM, matches the soundtrack
        double kick = Math.Exp(-bp * 6.0);
        _fAct.SetValue(_audio, (float)(0.20 + 0.16 * kick + 0.05 * Math.Sin(t * 1.7)));
        _fMid!.SetValue(_audio, (float)(0.34 + 0.14 * Math.Sin(t * 2.3) + 0.08 * kick));
        _fHigh!.SetValue(_audio, (float)(0.24 + 0.12 * Math.Sin(t * 3.1 + 1)));
        _fBass?.SetValue(_audio, (float)(0.15 + 0.6 * kick));
        int beat = (int)Math.Floor(t * 2.0);
        if (beat != _lastBeat) { _lastBeat = beat; _fBeat?.SetValue(_audio, 1); }
    }

    static void OnRendering(object? sender, EventArgs e)
    {
        try
        {
            SimulateAudio();
            if (!_recording) return;
            double now = _sw.Elapsed.TotalMilliseconds;
            if (now - _lastCap < 1000.0 / 30.0 - 3) return;
            _lastCap = now;
            CaptureIsland();
        }
        catch (Exception ex) { Log("capture error: " + ex.Message); }
    }

    static Task Wait(int ms) => Task.Delay(ms);

    static void SaveHero(string name)
    {
        try
        {
            const double K = 8;
            var rtb = new RenderTargetBitmap((int)Math.Ceiling(_win.ActualWidth * K), (int)Math.Ceiling(_win.ActualHeight * K), 96 * K, 96 * K, PixelFormats.Pbgra32);
            rtb.Render(_win);
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(Path.Combine(_out, name)); enc.Save(fs);
            Log($"hero {name} {rtb.PixelWidth}x{rtb.PixelHeight} @ {_sw.Elapsed.TotalMilliseconds:F0} ms");
        }
        catch (Exception ex) { Log("hero failed: " + ex.Message); }
    }

    // ------------------------------------------------------------------ setup
    static void WriteSettings(string root)
    {
        var s = new Settings
        {
            Language = "ru", SleepAtNight = false, EyesFollowCursor = false, ToastOnCopy = false, ToastOnTrack = true,
            TransferEnabled = true, HomeStartupView = "Clipboard", LastHomeView = "Clipboard", MiniRight = "Weather",
            MiniCenter = "Time", Clock24h = true, SteamSuggestionsExpanded = true, GameMode = true
        };
        void App(string path, string name, string folder = "") { if (File.Exists(path) || path.StartsWith("steam://")) s.Apps.Add(new AppShortcut { Path = path, Name = name, Folder = folder }); else Log("missing app " + path); }
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string sys = Environment.SystemDirectory, win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        App(Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"), "Chrome");
        App(Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"), "Edge");
        App(Path.Combine(pf, "Mozilla Firefox", "firefox.exe"), "Firefox");
        App("steam://rungameid/730", "Counter-Strike 2");
        App("steam://rungameid/570", "Dota 2");
        App(Path.Combine(win, "explorer.exe"), "Проводник");
        App(Path.Combine(sys, "notepad.exe"), "Блокнот", "Работа");
        App(Path.Combine(sys, "WindowsPowerShell", "v1.0", "powershell.exe"), "PowerShell", "Работа");
        App(Path.Combine(sys, "cmd.exe"), "Терминал", "Работа");
        App(Path.Combine(sys, "mspaint.exe"), "Paint", "Работа");
        s.AppFolders.Add("Работа");
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Moku");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.json"), JsonSerializer.Serialize(s));
        Log("settings written, apps: " + s.Apps.Count);
    }

    static void Detach(object owner, string field, string evt)
    {
        try
        {
            var o = Get(owner, field);
            if (o == null) return;
            var f = FindField(o.GetType(), evt);
            if (f != null) { f.SetValue(o, null); Log("detached " + field + "." + evt); }
            else Log("event field not found " + field + "." + evt);
        }
        catch (Exception ex) { Log("detach failed " + field + ": " + ex.Message); }
    }

    // ------------------------------------------------------------------ entry
    internal static int Run(string outDir, string assets)
    {
        _out = Path.GetFullPath(outDir); Directory.CreateDirectory(_out); assets = Path.GetFullPath(assets);
        _ffmpeg = Environment.GetEnvironmentVariable("PROMO_FFMPEG") ?? "ffmpeg";
        WriteSettings(_out);
        using var watchdog = new System.Threading.Timer(_ => { Console.Error.WriteLine("promo watchdog"); Environment.Exit(3); },
            null, TimeSpan.FromMinutes(12), Timeout.InfiniteTimeSpan);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Moku;component/PopupStyles.xaml", UriKind.Relative) });
        int code = 0;
        app.Startup += async (_, _) =>
        {
            try { await Scenario(assets); }
            catch (Exception ex) { Console.Error.WriteLine(ex); code = 1; }
            finally
            {
                File.WriteAllText(Path.Combine(_out, "timeline.json"), JsonSerializer.Serialize(new { times = _times, widths = _widths, targets = _targets, marks = _marks, log = _log }));
                app.Shutdown();
            }
        };
        app.Run();
        return code;
    }

    static async Task Scenario(string assets)
    {
        CompositionTarget.Rendering += OnRendering;
        _win = new MainWindow();
        _content = _win;   // render the whole transparent window: the pill stays centred and jelly overshoot is not clipped
        Detach(_win, "_weather", "Changed");
        Detach(_win, "_media", "Changed");
        Set(_win, "_modalOpen", true);       // never auto-collapse because CI focus changes
        _audio = Get(_win, "_audio");
        var at = _audio!.GetType();
        _fAct = FindField(at, "_activityLevel"); _fMid = FindField(at, "_midLevel"); _fHigh = FindField(at, "_highLevel");
        _fBass = FindField(at, "_bassLevel"); _fBeat = FindField(at, "_beatPending");
        var settings = (Settings)Get(_win, "_s")!;

        foreach (var text in new[]
        {
            "Встреча с командой в 15:00, ссылка в календаре",
            "https://drugalochek.github.io/MokuIsland",
            "Купить: молоко, хлеб, кофе",
            "git commit -m \"Moku 2.14.3\"",
            "+7 900 123-45-67",
            "Пароль от Wi-Fi: moku-island-2026"
        }) Call(_win, "AddToHistory", text);
        settings.ToastOnCopy = true;

        byte[] art = File.ReadAllBytes(Path.Combine(assets, "cover.png"));
        var np = new NowPlaying("Ночной город", "Moku Beats", true, art, null);

        _ff = StartFfmpeg(CW, CH, "-c:v ffv1 -level 3 -slices 16 -threads 4 -pix_fmt bgra",
            Path.Combine(_out, "island.mkv"), out var stdin);
        _ffIn = stdin;
        _sw.Start();
        _recording = true;
        Mark("show");
        _win.Show();
        await Wait(1250);
        SaveHero("hero.png");        // a sharp 8x still of the real intro circle for the big centred opening shot
        await Wait(1750);

        Mark("weather");
        Call(_win, "ApplyWeather", new WeatherInfo(WeatherKind.PartlyCloudy, true, 21));
        await Wait(2300);

        Mark("music");
        _musicStart = _sw.Elapsed.TotalSeconds; _musicOn = true;
        Call(_win, "OnMediaChanged", np);
        Call(_audio!, "SetActive", false, null);   // no real loopback capture on CI; levels are injected
        await Wait(7000);

        Mark("expand");
        Call(_win, "Expand");
        await Wait(4800);

        foreach (var name in new[] { "TabHome", "TabClip", "TabApps", "TabSystem", "TabLink", "TabSet" })
        {
            try
            {
                var el = (FrameworkElement)Get(_win, name)!;
                var c = el.TranslatePoint(new Point(el.ActualWidth / 2, el.ActualHeight / 2), _win);
                _targets[name] = new[] { c.X, c.Y, el.ActualWidth, el.ActualHeight, _win.ActualWidth };
            }
            catch (Exception ex) { Log("target " + name + ": " + ex.Message); }
        }
        var tabs = new[] { ("clip", "TabClip", 3600), ("apps", "TabApps", 4600), ("system", "TabSystem", 0), ("phone", "TabLink", 3800), ("settings", "TabSet", 3400) };
        foreach (var (mark, tab, ms) in tabs)
        {
            Mark(mark);
            ((System.Windows.Controls.Primitives.ToggleButton)Get(_win, tab)!).IsChecked = true;
            if (mark == "system")
            {
                await Wait(250);
                try
                {
                    Call(_win, "StopSystemDashboard");
                    var dash = (SystemDashboard?)Get(_win, "_systemDashboard");
                    var a = new SystemSnapshot(23, 53.75, 9234179686, 17179869184, 41, "GeForce RTX 4060", true, true, true, false, null, false);
                    Set(_win, "_systemLast", a);
                    dash?.Update(a);
                    await Wait(2000);
                    var b = new SystemSnapshot(31, 54.4, 9345179686, 17179869184, 47, "GeForce RTX 4060", true, true, true, false, null, false);
                    Set(_win, "_systemLast", b); dash?.Update(b);
                    await Wait(2300);
                }
                catch (Exception ex) { Log("system inject: " + ex); await Wait(4000); }
            }
            else await Wait(ms);
        }

        Mark("home2");
        _win.TabHome.IsChecked = true;
        await Wait(1400);

        Mark("collapse");
        Call(_win, "Collapse");
        await Wait(2600);

        Mark("copy");
        Call(_win, "AddToHistory", "Moku — живой остров для Windows");
        await Wait(3600);

        Mark("pause");
        _musicOn = false;
        Call(_win, "OnMediaChanged", new object?[] { null });
        Call(_audio!, "SetActive", false, null);
        await Wait(2400);

        Mark("eyes");
        foreach (var style in new[] { "Oval", "Round", "Dots", "Anime", "Arcs", "Robot", "Cat" })
        {
            Mark("eye:" + style);
            settings.EyeStyle = style;
            Call(_win, "ApplyEyeStyle");
            Call(_win, "RefreshIslandSize");
            await Wait(1500);
        }
        settings.EyeStyle = "Oval"; Call(_win, "ApplyEyeStyle"); Call(_win, "RefreshIslandSize");
        Mark("eyesEnd");
        await Wait(1200);

        Mark("snipToast");
        Call(_win, "ShowToast", "Снимок экрана", "Скопировано в буфер обмена", "#FF30D158");
        Call(_win, "SetEyeMood", Enum.Parse(FindField(typeof(MainWindow), "_eyeMood")!.FieldType, "Happy"), 1.8);
        await Wait(3800);

        Mark("idle");
        await Wait(4000);
        Mark("end");
        _recording = false;
        StopFfmpeg(_ff, stdin);

        await RecordSnip(assets);
        _win.Close();
    }

    // ------------------------------------------------------------------ real screenshot editor
    static async Task RecordSnip(string assets)
    {
        const int W = 1920, H = 1080;
        var shot = new BitmapImage();
        shot.BeginInit(); shot.UriSource = new Uri(Path.Combine(assets, "desktop.png")); shot.CacheOption = BitmapCacheOption.OnLoad; shot.EndInit(); shot.Freeze();
        var snip = new SnipWindow(shot, 1, 1, (_, _) => { });
        Set(snip, "_w", (double)W); Set(snip, "_h", (double)H);
        snip.Width = W; snip.Height = H;
        var selGeo = (RectangleGeometry)Get(snip, "_selGeo")!;
        var dim = (System.Windows.Shapes.Path)Get(snip, "Dim")!;
        dim.Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, W, H)), selGeo);
        var root = (FrameworkElement)snip.Content;
        var ff = StartFfmpeg(W, H, "-c:v libx264 -preset veryfast -crf 12 -pix_fmt yuv420p", Path.Combine(_out, "snip.mp4"), out var stdin);
        var rtb = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        var buf = new byte[W * H * 4];
        var cursor = new List<double[]>();
        int frame = 0;
        void Frame(double cx, double cy, bool down)
        {
            root.Measure(new Size(W, H)); root.Arrange(new Rect(0, 0, W, H)); root.UpdateLayout();
            rtb.Clear(); rtb.Render(root); rtb.CopyPixels(buf, W * 4, 0);
            stdin.Write(buf, 0, buf.Length);
            cursor.Add(new[] { cx, cy, down ? 1 : 0 });
            frame++;
        }
        static double Ease(double t) { t = Math.Clamp(t, 0, 1); return t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2; }
        Point Lerp(Point a, Point b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

        var p0 = new Point(520, 230); var p1 = new Point(1400, 790);
        var rest = new Point(1500, 900);
        // 1. overlay with hint, cursor travels to the start point
        for (int i = 0; i < 24; i++) { var c = Lerp(rest, p0, Ease(i / 23.0)); Frame(c.X, c.Y, false); }
        // 2. drag a selection
        Call(snip, "BeginSelect", p0);
        for (int i = 0; i <= 30; i++)
        {
            var c = Lerp(p0, p1, Ease(i / 30.0));
            Set(snip, "_sel", new Rect(p0, c)); Call(snip, "UpdateSelectionVisuals");
            Frame(c.X, c.Y, true);
        }
        SetEnum(snip, "_mode", 0); SetEnum(snip, "_phase", 1); Call(snip, "ShowToolbar");
        for (int i = 0; i < 12; i++) Frame(p1.X, p1.Y, false);

        void Stroke(string tool, string toolName, int color, Point[] path, int frames)
        {
            ((System.Windows.Controls.Primitives.ToggleButton)Get(snip, toolName)!).IsChecked = true;
            Set(snip, "_tool", tool);
            Set(snip, "_color", (Color)ColorConverter.ConvertFromString(new[] { "#FFFF453A", "#FFFFD60A", "#FF30D158", "#FF0A84FF" }[color]));
            // move to start
            var from = new Point(cursor[^1][0], cursor[^1][1]);
            for (int i = 0; i < 10; i++) { var c = Lerp(from, path[0], Ease(i / 9.0)); Frame(c.X, c.Y, false); }
            Call(snip, "BeginDraw", path[0]);
            for (int i = 1; i <= frames; i++)
            {
                double t = Ease(i / (double)frames) * (path.Length - 1);
                int k = Math.Min(path.Length - 2, (int)Math.Floor(t));
                var c = Lerp(path[k], path[k + 1], t - k);
                Call(snip, "UpdateDraw", c);
                Frame(c.X, c.Y, true);
            }
            SetEnum(snip, "_mode", 0); Set(snip, "_cur", null);
            for (int i = 0; i < 6; i++) Frame(cursor[^1][0], cursor[^1][1], false);
        }
        var shapes = JsonSerializer.Deserialize<Dictionary<string, double[]>>(File.ReadAllText(Path.Combine(assets, "snip.json")))!;
        Point[] Pts(string key) { var a = shapes[key]; var r = new Point[a.Length / 2]; for (int i = 0; i < r.Length; i++) r[i] = new Point(a[2 * i], a[2 * i + 1]); return r; }
        Stroke("Rect", "RectangleTool", 0, Pts("rect"), 18);
        Stroke("Arrow", "ArrowTool", 1, Pts("arrow"), 16);
        Stroke("Marker", "HighlighterTool", 1, Pts("marker"), 18);
        Stroke("Pen", "PenTool", 2, Pts("pen"), 24);
        // hover the copy button and hold
        var copy = (FrameworkElement)Get(snip, "CopyButton")!;
        var cp = copy.TranslatePoint(new Point(copy.ActualWidth / 2, copy.ActualHeight / 2), root);
        var start = new Point(cursor[^1][0], cursor[^1][1]);
        for (int i = 0; i < 16; i++) { var c = Lerp(start, cp, Ease(i / 15.0)); Frame(c.X, c.Y, false); }
        for (int i = 0; i < 20; i++) Frame(cp.X, cp.Y, i is >= 4 and <= 7);
        StopFfmpeg(ff, stdin);
        File.WriteAllText(Path.Combine(_out, "snip.json"), JsonSerializer.Serialize(new { frames = frame, cursor }));
        Log("snip frames " + frame);
        await Task.CompletedTask;
    }
}
