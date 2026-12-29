using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RecBox.ViewModels;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace RecBox;

/// <summary>
/// `RecBox.exe --render-ui &lt;dir&gt;`: PNG screenshots of the main window (idle, recording with the live text
/// panel, transcribing, idle with the panel) in light and dark, drawn off-screen with RenderTargetBitmap. No window
/// is ever shown or activated, no device records, nothing is downloaded: the settings live in &lt;dir&gt;\home.
/// </summary>
public static class UiRender
{
    public const string Flag = "--render-ui";

    public static bool IsCall(string[] args) => args.Length >= 2 && args[0] == Flag;

    public static int Run(string[] args)
    {
        try
        {
            return Render(args);
        }
        catch (Exception ex)
        {
            // never an unhandled exception: in a GUI exe that can raise an error dialog on the owner's desktop
            Step($"failed: {ex}");
            Console.Error.WriteLine($"render-ui failed: {ex}");
            return 1;
        }
    }

    private static int Render(string[] args)
    {
        var outDir = Path.GetFullPath(args[1]);
        var home = Path.Combine(outDir, "home");
        Directory.CreateDirectory(home);
        // before anything reads AppPaths: the owner's settings, logs and recordings are never touched
        Environment.SetEnvironmentVariable("RECBOX_HOME", home);
        File.WriteAllText(Path.Combine(home, "settings.json"), JsonSerializer.Serialize(new
        {
            CheckUpdatesOnStart = false,
            TranscribeEnabled = true,
            LiveTranscribe = true,
            LivePanelOpen = false,
            LivePanelWidth = 400,
            OutputFolder = Path.Combine(home, "recordings"),
        }));

        _trace = Path.Combine(outDir, "render.log");
        File.WriteAllText(_trace, "");
        // a step that hangs ends the process with a note, instead of waiting for the caller's timeout
        var ui = Dispatcher.CurrentDispatcher;
        var watchdog = new Thread(() =>
        {
            var probed = false;
            while (true)
            {
                Thread.Sleep(5000);
                var idle = (DateTime.UtcNow - _lastStep).TotalSeconds;
                if (idle > 20 && !probed)
                {
                    probed = true;
                    // answers only if the UI thread still pumps messages (a frame that never exits), not if it is blocked
                    ui.BeginInvoke(DispatcherPriority.Send, new Action(() => Step("ui thread alive (pumping)")));
                }
                if (idle > 60)
                {
                    Step("stuck for 60 s, giving up");
                    Environment.Exit(3);
                }
            }
        }) { IsBackground = true };
        watchdog.Start();

        // software only: on the invisible desktop the graphics driver never presents, and a hardware render pass
        // blocks the dispatcher; the screenshots are drawn by RenderTargetBitmap (software) anyway
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        Step($"text services off: {DisableTextServices()}");
        Step("app");
        // the App constructor queues WPF's startup (OnStartup, which opens the main window and installs a message box
        // for errors) for the first time the dispatcher pumps: headless, OnStartup opens nothing and shows no box
        App.Headless = true;
        var app = new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        // the steps run as dispatcher work on the thread's own message loop (Dispatcher.Run), never in nested frames:
        // a control that waits while pumping messages cannot hold the screenshots up, and the process ends explicitly
        var code = 1;
        ui.BeginInvoke(new Func<Task>(async () =>
        {
            try
            {
                code = await RenderAllAsync(app, outDir);
            }
            catch (Exception ex)
            {
                Step($"failed: {ex}");
                Console.Error.WriteLine($"render-ui failed: {ex}");
                code = 1;
            }
            Step($"exit {code}");
            Console.Out.Flush();
            Environment.Exit(code);
        }));
        Dispatcher.Run();
        return code;
    }

    private static async Task<int> RenderAllAsync(App app, string outDir)
    {
        var shots = new List<string>();
        foreach (var theme in new[] { ApplicationTheme.Light, ApplicationTheme.Dark })
        {
            Step($"theme {theme}");
            // replace the theme dictionary (changing it in place does not refresh resources); no ApplicationThemeManager:
            // it reaches for the app's main window, and nothing here may touch a window
            var merged = app.Resources.MergedDictionaries;
            for (var i = 0; i < merged.Count; i++)
                if (merged[i] is Wpf.Ui.Markup.ThemesDictionary) merged[i] = new Wpf.Ui.Markup.ThemesDictionary { Theme = theme };
            // the accent shades depend on the theme (light text on dark): set them for this theme, like the app does
            Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(Wpf.Ui.Appearance.ApplicationAccentColorManager.GetColorizationColor(), theme);
            await SettleAsync();
            foreach (var lang in Core.Loc.Languages)
            foreach (var (state, panel) in new[] { ("idle", false), ("recording", true), ("card-off", false), ("transcribing", false), ("idle", true), ("coach", true), ("languages", false), ("settings", false) })
            foreach (var narrow in new[] { false, true })
            {
                Step($"{lang} {theme} {state} panel={panel} narrow={narrow}: view model");
                var vm = new MainViewModel();
                // narrow: the window at its smallest width (the live text panel at its smallest too)
                if (narrow) vm.LivePanelWidth = NarrowPanelWidth;
                Core.Loc.Instance.Set(lang); // after the view model: the switch is applied live, like the title bar's buttons
                vm.ShowPreview(state, panel);
                Step($"window (mic {vm.MicEnabled}, system audio {vm.SpeakerEnabled}, transcript {vm.TranscribeEnabled}, live {vm.LiveEnabled})");
                // never shown and never given a handle, so the window has no HWND at all (NoHandle checks it)
                var window = new MainWindow(vm)
                {
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -32000,
                    Top = -32000,
                };
                // with the panel open the window's MinWidth already holds the smallest panel and the splitter
                if (narrow) window.Width = window.MinWidth;
                NoHandle(window, "after it was built");
                var name = $"{lang}-{theme.ToString().ToLowerInvariant()}-{state}{(panel ? "-live-panel" : "")}{(narrow ? "-narrow" : "")}.png";
                Step($"shoot {name}");
                // the coach picture shows its row and the meeting setup on the main page (further down the page)
                shots.Add(await ShootAsync(window, Path.Combine(outDir, name),
                    state == "coach" ? window.ScrollToCoachSetup : state == "settings" ? window.ScrollToFilesSettings : null));
                if (!HiddenDesktop.IsCurrentThreadOnHiddenDesktop()) NoHandle(window, "after the screenshot");
                Step("close");
                window.Close();
                vm.Detach();
            }
        }
        Step($"done: {_clipped} clipped texts in {shots.Count} pictures");
        var visible = VisibleTopLevelWindows();
        Console.WriteLine(string.Join(Environment.NewLine, shots));
        Console.WriteLine($"visible top-level windows of this process: {visible}");
        Console.WriteLine($"clipped texts: {_clipped}");
        return visible == 0 ? 0 : 2;
    }

    private const double NarrowPanelWidth = 300;
    private static int _clipped;

    /// <summary>
    /// Text that does not fit on one line: a single-line text whose text is wider than its box (cut or "..."), or a text
    /// that runs past the right edge of the picture. Also any other element WPF had to cut because its box got less room
    /// than it needs (a chip and its X, a text box's placeholder, a button): layout marks those for clipping. Each one
    /// goes to render.log; the count prints at the end.
    /// </summary>
    private static void AuditText(FrameworkElement root, string name)
    {
        var dpi = VisualTreeHelper.GetDpi(root).PixelsPerDip;
        var n = 0;
        var seen = 0;
        void Walk(DependencyObject d)
        {
            if (d is UIElement { IsVisible: false }) return;
            if (d is System.Windows.Controls.TextBlock tb && tb.ActualWidth > 0 && !string.IsNullOrWhiteSpace(tb.Text))
            {
                seen++;
                var problem = "";
                if (tb.TextWrapping == TextWrapping.NoWrap)
                {
                    var ft = new FormattedText(tb.Text, System.Globalization.CultureInfo.CurrentUICulture, tb.FlowDirection,
                        new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch), tb.FontSize, Brushes.Black, dpi);
                    var room = tb.ActualWidth - tb.Padding.Left - tb.Padding.Right;
                    if (ft.WidthIncludingTrailingWhitespace > room + 1) problem = $"needs {ft.WidthIncludingTrailingWhitespace:0} px, has {room:0}";
                }
                try
                {
                    var right = tb.TransformToAncestor(root).TransformBounds(new Rect(0, 0, tb.ActualWidth, tb.ActualHeight)).Right;
                    if (right > root.ActualWidth + 1) problem += $" past the right edge ({right:0} of {root.ActualWidth:0})";
                    // cut by a box around it (a picker's value box, a header beside its chevron): the text's right edge
                    // lies past the right edge of a parent that clips it
                    else if (tb.TextTrimming == TextTrimming.None)
                        for (var up = VisualTreeHelper.GetParent(tb) as FrameworkElement; up is not null && !ReferenceEquals(up, root);
                             up = VisualTreeHelper.GetParent(up) as FrameworkElement)
                        {
                            if (up is ScrollContentPresenter) break; // scrolled content is meant to be larger than its view
                            var r = tb.TransformToAncestor(up).TransformBounds(new Rect(0, 0, tb.ActualWidth, tb.ActualHeight)).Right;
                            if ((up.ClipToBounds || VisualTreeHelper.GetClip(up) is not null || up is ContentPresenter) && r > up.ActualWidth + 1)
                            {
                                problem += $" cut by {up.GetType().Name} ({r:0} of {up.ActualWidth:0})";
                                break;
                            }
                        }
                }
                catch (InvalidOperationException) { }
                if (problem == "" && CutByLayout(tb, root) is { } cut) problem = cut;
                if (problem != "")
                {
                    n++;
                    Step($"  clipped in {name}: '{tb.Text}' {problem}");
                }
            }
            else if (d is FrameworkElement fe && d is not System.Windows.Controls.TextBlock && CutByLayout(fe, root) is { } cut)
            {
                n++;
                Step($"  clipped in {name}: {Describe(fe)} {cut}");
            }
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        Walk(root);
        Step($"  text check: {seen} texts, {n} clipped");
        _clipped += n;
    }

    /// <summary>
    /// "cut by layout (...)" when layout gave the element a box smaller than what it draws (WPF then clips it to the box:
    /// a chip's X, a text box's placeholder), else null. Skipped: what is meant to be larger than its view (the content
    /// of a scroll view, the moving parts of a progress bar, a scroll bar or a switch knob).
    /// </summary>
    private static string? CutByLayout(FrameworkElement e, FrameworkElement root)
    {
        if (e.ActualWidth <= 0 || e.ActualHeight <= 0) return null;
        if (System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(e) is not { } clip) return null;
        // the content of a scroll view (the page, a text box's text) is meant to be larger than the view
        if (e is ScrollContentPresenter || VisualTreeHelper.GetParent(e) is ScrollContentPresenter) return null;
        for (DependencyObject? up = e; up is not null && !ReferenceEquals(up, root); up = VisualTreeHelper.GetParent(up))
            if (up is System.Windows.Controls.Primitives.ScrollBar or System.Windows.Controls.ProgressBar or Wpf.Ui.Controls.ToggleSwitch)
                return null;
        var ink = VisualTreeHelper.GetContentBounds(e);
        var below = VisualTreeHelper.GetDescendantBounds(e);
        if (ink.IsEmpty) ink = below; else if (!below.IsEmpty) ink.Union(below);
        if (ink.IsEmpty) return null;
        var box = clip.Bounds;
        var over = Math.Max(Math.Max(ink.Right - box.Right, box.Left - ink.Left), Math.Max(ink.Bottom - box.Bottom, box.Top - ink.Top));
        return over > 1 ? $"cut by layout (draws {ink.Width:0} x {ink.Height:0} px in a {box.Width:0} x {box.Height:0} px box)" : null;
    }

    /// <summary>A short name for a cut element in render.log: its type, name and the first text inside it.</summary>
    private static string Describe(FrameworkElement e)
    {
        string? text = null;
        void Find(DependencyObject d)
        {
            if (text is not null) return;
            if (d is System.Windows.Controls.TextBlock { Text: { Length: > 0 } t }) { text = t; return; }
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Find(VisualTreeHelper.GetChild(d, i));
        }
        Find(e);
        if (text is null && e is Wpf.Ui.Controls.TextBox { PlaceholderText: { Length: > 0 } ph }) text = ph;
        return $"{e.GetType().Name}{(string.IsNullOrEmpty(e.Name) ? "" : " " + e.Name)} '{text ?? ""}'";
    }

    private static string? _trace;
    private static DateTime _lastStep = DateTime.UtcNow;

    private static void Step(string what)
    {
        _lastStep = DateTime.UtcNow;
        try { if (_trace is not null) File.AppendAllText(_trace, $"{DateTime.Now:HH:mm:ss.fff} {what}{Environment.NewLine}"); }
        catch { }
    }

    /// <summary>
    /// Text boxes register with the Text Services Framework (input methods) through ctfmon, which does not serve an
    /// invisible desktop: the call never returns and the render hangs. Screenshots need no typing, so for this
    /// process only WPF is told no text services are installed (an internal flag; without it the render still runs
    /// on a normal desktop).
    /// </summary>
    private static bool DisableTextServices()
    {
        try
        {
            var loader = typeof(DependencyObject).Assembly.GetType("MS.Internal.TextServicesLoader"); // WindowsBase
            var field = loader?.GetField("s_servicesInstalled", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (field is null) return false;
            field.SetValue(null, Enum.ToObject(field.FieldType, 2)); // InstallState.NotInstalled
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void NoHandle(Window window, string when)
    {
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            throw new InvalidOperationException($"the main window got a window handle {when}; render-ui must never create one");
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int max);

    /// <summary>Top-level windows of this process that are visible: always 0 (the proof the render never showed anything).</summary>
    private static int VisibleTopLevelWindows()
    {
        var pid = (uint)Environment.ProcessId;
        var n = 0;
        EnumWindows((h, _) =>
        {
            if (GetWindowThreadProcessId(h, out var p) != 0 && p == pid && IsWindowVisible(h))
            {
                n++;
                var cls = new System.Text.StringBuilder(256);
                var title = new System.Text.StringBuilder(256);
                GetClassName(h, cls, cls.Capacity);
                GetWindowText(h, title, title.Capacity);
                Step($"visible window: class '{cls}' title '{title}'");
            }
            return true;
        }, IntPtr.Zero);
        return n;
    }

    private static async Task<string> ShootAsync(Window window, string path, Action? beforeShot = null)
    {
        // On a separate invisible desktop (tools/run-hidden.ps1) a real window is safe to show: nobody sees it, and
        // its animations (switch knobs) run, so the picture shows their true state. On the owner's desktop: never.
        if (HiddenDesktop.IsCurrentThreadOnHiddenDesktop()) return await ShootShownAsync(window, path, beforeShot);
        var width = double.IsNaN(window.Width) ? 480 : window.Width;
        var height = Math.Min(double.IsNaN(window.Height) ? 820 : window.Height, 900);
        var root = (UIElement)window.Content;
        window.Content = null;
        var host = new Border
        {
            Width = width,
            Height = height,
            Background = Application.Current.TryFindResource("ApplicationBackgroundBrush") as Brush ?? Brushes.White,
            Child = root,
            DataContext = window.DataContext,
        };
        foreach (var key in window.Resources.Keys) host.Resources[key] = window.Resources[key];
        // a message-only window (parent HWND_MESSAGE, no WS_VISIBLE): never on screen, in the taskbar or in Alt-Tab,
        // but the tree gets Loaded, so switches and other controls draw their real state
        var source = new HwndSource(new HwndSourceParameters("RecBox render")
        {
            ParentWindow = new IntPtr(-3),
            WindowStyle = 0,
            Width = (int)width,
            Height = (int)height,
        });
        try
        {
            Step("  root visual");
            source.RootVisual = host;
            host.Measure(new Size(width, height));
            host.Arrange(new Rect(0, 0, width, height));
            host.UpdateLayout();
            Step("  settle");
            await SettleAsync();
            host.UpdateLayout();
            await SettleAsync();
            // switches and other templates animate into their state: let those storyboards finish
            await Task.Delay(800);
            host.UpdateLayout();
            await SettleAsync();
            if (beforeShot is not null)
            {
                beforeShot();
                host.UpdateLayout();
                await SettleAsync();
            }
            AuditText(host, Path.GetFileName(path));
            Step("  render");
            const double scale = 1.5;
            var bmp = new RenderTargetBitmap((int)(width * scale), (int)(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bmp.Render(host);
            Step("  png");
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using (var f = File.Create(path)) png.Save(f);
        }
        finally
        {
            source.RootVisual = null;
            source.Dispose();
            host.Child = null;
        }
        return path;
    }

    private static async Task<string> ShootShownAsync(Window window, string path, Action? beforeShot)
    {
        MainWindow.FollowSystemTheme = false;
        if (window is FluentWindow fluent) fluent.WindowBackdropType = WindowBackdropType.None;
        window.Background = Application.Current.TryFindResource("ApplicationBackgroundBrush") as Brush ?? Brushes.White;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = 0;
        window.Top = 0;
        if (double.IsNaN(window.Width)) window.Width = 480;
        window.Height = Math.Min(double.IsNaN(window.Height) ? 820 : window.Height, 900);
        Step("  show (hidden desktop)");
        window.Show();
        await SettleAsync();
        await Task.Delay(800); // let the switch storyboards finish
        await SettleAsync();
        if (beforeShot is not null)
        {
            beforeShot();
            window.UpdateLayout();
            await SettleAsync();
        }
        var root = (FrameworkElement)window.Content;
        AuditText(root, Path.GetFileName(path));
        const double scale = 1.5;
        var w = root.ActualWidth;
        var h = root.ActualHeight;
        var bmp = new RenderTargetBitmap((int)(w * scale), (int)(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen())
            dc.DrawRectangle(Application.Current.TryFindResource("ApplicationBackgroundBrush") as Brush ?? Brushes.White, null, new Rect(0, 0, w, h));
        bmp.Render(bg);
        bmp.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using (var f = File.Create(path)) png.Save(f);
        return path;
    }

    /// <summary>Lets the queued binding, layout and Loaded work run: until the queue is idle, at most 1.5 s.</summary>
    private static async Task SettleAsync()
    {
        var idle = new TaskCompletionSource();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => idle.TrySetResult()));
        // the queue may never go idle (an animation keeps queueing render work): go on after a short wait anyway
        await Task.WhenAny(idle.Task, Task.Delay(1500));
    }
}
