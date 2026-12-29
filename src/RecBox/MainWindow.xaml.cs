using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using RecBox.Core.Transcription;
using RecBox.ViewModels;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace RecBox;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _vm;
    private readonly LiveScrollFollow _follow = new();
    private double _baseMinWidth;
    private const double LiveMinWidth = 300;

    public MainWindow() : this(new MainViewModel())
    {
    }

    /// <summary>False only for the screenshots of --render-ui, which set the theme themselves.</summary>
    internal static bool FollowSystemTheme { get; set; } = true;

    /// <summary>The window for a given view model (the off-screen screenshots build one without showing it).</summary>
    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        DataContext = _vm;
        InitializeComponent();
        _baseMinWidth = MinWidth;
        FitToWorkArea(SystemParameters.WorkArea);
        ApplyLivePanel(grow: true);
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.LivePanelOpen)) ApplyLivePanel(grow: IsLoaded);
        };
        // the splitter may never push the live panel past the window edge: the cap follows the window's own size
        // (maximize, restore, a resize after a drag), never the grid's, which grows with the column it holds
        SizeChanged += (_, _) => CapLiveColumn();
        LiveSplitter.DragCompleted += (_, _) =>
        {
            if (LiveColumn.ActualWidth > 0) _vm.LivePanelWidth = LiveColumn.ActualWidth;
        };
        LiveScroll.ScrollChanged += OnLiveScrollChanged;
        JumpButton.Click += (_, _) =>
        {
            _follow.JumpToLatest();
            LiveScroll.ScrollToEnd();
            JumpButton.Visibility = Visibility.Collapsed;
        };
        Loaded += (_, _) =>
        {
            if (!FollowSystemTheme) return; // off-screen screenshots pick light or dark themselves
            ApplicationThemeManager.ApplySystemTheme();
            SystemThemeWatcher.Watch(this);
            // a graphics card turned off after a failure is tested first, in the background; transcripts wait for it
            _vm.TestCardAtStart();
            // a transcript stopped by closing RecBox goes on from its checkpoint
            try { _vm.ResumeInterruptedTranscripts(); } catch (Exception ex) { Core.Log.Warn($"interrupted transcripts not resumed: {ex.Message}"); }
        };
        Activated += (_, _) =>
        {
            if (!_vm.IsRecording && !_vm.IsBusy) _vm.RefreshDevices();
        };
    }

    /// <summary>
    /// The live text panel is a column of this window (no window of its own, nothing extra in Alt-Tab or the
    /// taskbar). Opening it widens the window by the panel when the screen has room, closing gives that back.
    /// </summary>
    public void ApplyLivePanel(bool grow)
    {
        var open = _vm.LivePanelOpen;
        var width = Math.Clamp(_vm.LivePanelWidth, 300, 900);
        var was = LiveColumn.ActualWidth;
        LivePanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        LiveSplitter.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        LiveColumn.MinWidth = open ? LiveMinWidth : 0;
        LiveColumn.MaxWidth = double.PositiveInfinity;
        LiveColumn.Width = new GridLength(open ? width : 0);
        // with the panel open the window never gets narrower than the main page plus the smallest panel
        // the window width is read before MinWidth changes: raising MinWidth on a shown window resizes it at once
        var area = SystemParameters.WorkArea;
        var openMin = _baseMinWidth + LiveMinWidth + LiveSplitter.Width;
        var newMin = open ? (area.Width > 0 ? Math.Min(openMin, Math.Max(_baseMinWidth, area.Width)) : openMin) : _baseMinWidth;
        var before = Width;
        if (!open) MinWidth = newMin; // lower it first, or the shrink below would stop at the open minimum
        if (grow && WindowState == WindowState.Normal)
        {
            if (open) Width = Math.Min(before + width + 5, Math.Max(newMin, area.Width));
            // the column's ActualWidth comes back layout-rounded (399.67 for 400 at 150%): round it, or each
            // close leaves the window a pixel wider
            else if (was > 0) Width = Math.Max(newMin, before - Math.Round(was) - 5);
        }
        if (open) MinWidth = newMin; // raise it after the grow, so the main page keeps its width
        // after the window has grown and been laid out: capping now would measure the old, narrower window
        Dispatcher.BeginInvoke(CapLiveColumn, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Room for the live column = the width the window really gives its content - the frame inset on both sides - main
    /// column minimum - splitter. Without this cap a drag to the left grows the pixel-sized live column without
    /// end and pushes it off the right edge. The room is read from the layout slot of the window's own child (the
    /// rect the window hands it), not from ActualWidth: a grid is arranged at least at its desired size, so its
    /// ActualWidth grows with the column and never shows the overflow. MaxWidth only clamps: the saved Width is
    /// kept, so the panel gets its width back when the window grows again.
    /// </summary>
    private void CapLiveColumn()
    {
        if (!_vm.LivePanelOpen || !IsLoaded || VisualTreeHelper.GetChildrenCount(this) == 0
            || VisualTreeHelper.GetChild(this, 0) is not FrameworkElement chrome)
        {
            LiveColumn.MaxWidth = double.PositiveInfinity;
            return;
        }
        var slot = LayoutInformation.GetLayoutSlot(chrome).Width;
        if (slot <= 0) return;
        // the window's frame insets the content the same on both sides (wider while maximized): take it off twice
        var inset = Math.Max(0, BodyGrid.TranslatePoint(new Point(0, 0), chrome).X);
        var room = Math.Max(0, slot - 2 * inset - MainColumn.MinWidth - LiveSplitter.Width);
        LiveColumn.MinWidth = Math.Min(LiveMinWidth, room);
        LiveColumn.MaxWidth = room;
    }

    private void OnLiveScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_follow.OnScrollChanged(LiveScroll.VerticalOffset, LiveScroll.ScrollableHeight, e.ExtentHeightChange)) LiveScroll.ScrollToEnd();
        JumpButton.Visibility = _follow.Following ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// A small laptop screen (1366x768 at 125 or 150%) is shorter than the default window: shrink the window
    /// to the work area (never below MinWidth/MinHeight), the page scrolls for the rest.
    /// </summary>
    public void FitToWorkArea(Rect workArea)
    {
        if (workArea.Height > 0 && Height > workArea.Height) Height = Math.Max(MinHeight, workArea.Height);
        if (workArea.Width > 0 && Width > workArea.Width) Width = Math.Max(MinWidth, workArea.Width);
        Core.Log.Info($"window {Width:0}x{Height:0} (work area {workArea.Width:0}x{workArea.Height:0})");
    }

    /// <summary>
    /// For the screenshots: scrolls the settings page so the Files section (Save recordings to, Keep speech copies, Mixed
    /// track, Lossless audio files (FLAC), Clean up speech copies) is at the top.
    /// </summary>
    public void ScrollToFilesSettings()
    {
        try
        {
            var y = FilesSettingsHeader.TransformToAncestor(SettingsScroll).Transform(new Point(0, 0)).Y;
            SettingsScroll.ScrollToVerticalOffset(Math.Max(0, SettingsScroll.VerticalOffset + y - 16));
        }
        catch (InvalidOperationException) { }
    }

    /// <summary>For the screenshots: scrolls the main page so the live coach row and its meeting setup are in view.</summary>
    public void ScrollToCoachSetup()
    {
        try
        {
            var y = CoachSetupLink.TransformToAncestor(RecordScroll).Transform(new Point(0, 0)).Y;
            RecordScroll.ScrollToVerticalOffset(Math.Max(0, RecordScroll.VerticalOffset + y - 90));
        }
        catch (InvalidOperationException) { }
    }

    /// <summary>
    /// Space starts or stops recording from anywhere on the record view, except where Space already
    /// means something (typing, opening a list, flipping a switch).
    /// </summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Space && !_vm.SettingsOpen && !e.IsRepeat &&
            e.OriginalSource is not (TextBoxBase or System.Windows.Controls.PasswordBox or ComboBox or ComboBoxItem or ToggleButton))
        {
            e.Handled = true;
            Core.Log.Info($"space pressed on {e.OriginalSource.GetType().Name}");
            _vm.ToggleRecordCommand.Execute(null);
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    /// <summary>
    /// Closing while recording, saving or transcribing: cancel this close, let the one running save finish
    /// (never start a second one), then close for real.
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_readyToClose && _vm.HasWorkToFinish)
        {
            e.Cancel = true;
            if (!_closePending)
            {
                _closePending = true;
                // only a transcript running (no recording to save): ask, never lose it silently
                if (_vm.IsTranscriptRunning && !_vm.HasRecordingToSave) _ = AskBeforeClosingAsync();
                else _ = CloseWhenSavedAsync();
            }
        }
        base.OnClosing(e);
    }

    /// <summary>
    /// The window closed although OnClosing cancelled (Application.Shutdown, which WPF runs when Windows
    /// logs off or restarts, ignores Cancel): the process ends next, so save now, synchronously.
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        if (!_readyToClose && _vm.HasWorkToFinish) _vm.FinishBeforeExitNow();
        _vm.Detach();
        // the window's handle is still valid here: the coach's tray icon goes now, AI tools still running are killed
        try { CoachToast.RemoveAll(); } catch (Exception ex) { Core.Log.Warn($"tray icon not removed: {ex.Message}"); }
        try { Core.Coaching.CliRunner.KillAll(); } catch (Exception ex) { Core.Log.Warn($"AI tools not ended: {ex.Message}"); }
        base.OnClosed(e);
    }

    private bool _readyToClose;
    /// <summary>
    /// Closing while a transcript runs: Keep running (minimized, closes itself when the transcript is done), Stop and
    /// resume later (it goes on from its checkpoint at the next start), or Cancel.
    /// </summary>
    private async Task AskBeforeClosingAsync()
    {
        Wpf.Ui.Controls.MessageBoxResult answer;
        try
        {
            var box = new Wpf.Ui.Controls.MessageBox
            {
                Title = Core.Loc.T("close_tx_title"),
                Content = Core.Loc.T("close_tx_body"),
                PrimaryButtonText = Core.Loc.T("close_tx_keep"),
                SecondaryButtonText = Core.Loc.T("close_tx_stop"),
                CloseButtonText = Core.Loc.T("close_tx_cancel"),
                Owner = this,
            };
            answer = await box.ShowDialogAsync();
        }
        catch (Exception ex)
        {
            Core.Log.Warn($"close question not shown ({ex.Message}): the transcript stops and resumes at the next start");
            answer = Wpf.Ui.Controls.MessageBoxResult.Secondary;
        }
        if (answer == Wpf.Ui.Controls.MessageBoxResult.Primary)
        {
            Core.Log.Info("closing while a transcript runs: kept running minimized, closes when it is done");
            WindowState = WindowState.Minimized;
            // the window may be opened again while it runs: pressing X there asks again (a newer answer wins)
            _closePending = false;
            var wait = ++_keepRunningWait;
            while (_vm.IsTranscriptRunning) await _vm.TranscriptsIdle;
            if (wait != _keepRunningWait || _readyToClose) return;
            // the window was opened again or a new recording started meanwhile: stay
            if (_vm.HasWorkToFinish || WindowState != WindowState.Minimized) return;
            _readyToClose = true;
            _ = Dispatcher.BeginInvoke(new Action(Close));
            return;
        }
        if (answer == Wpf.Ui.Controls.MessageBoxResult.Secondary)
        {
            Core.Log.Info("closing while a transcript runs: stopped, resumes at the next start");
            await CloseWhenSavedAsync();
            return;
        }
        // Cancel: an earlier "Keep running" no longer closes the window when the transcript is done
        ++_keepRunningWait;
        _closePending = false;
    }

    private bool _closePending;
    private int _keepRunningWait;

    private async Task CloseWhenSavedAsync()
    {
        try
        {
            await _vm.PrepareToExitAsync();
        }
        catch (Exception ex)
        {
            Core.Log.Error("finishing work before closing failed", ex);
        }
        _readyToClose = true;
        // posted, so Close never runs inside the Closing handler that started this
        _ = Dispatcher.BeginInvoke(new Action(Close));
    }
}
