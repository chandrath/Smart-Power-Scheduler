using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SmartPowerScheduler.Config;
using SmartPowerScheduler.Core;
using SmartPowerScheduler.Core.Models;
using SmartPowerScheduler.Core.Services;

namespace SmartPowerScheduler.UI.Views;

public partial class MainWindow : Window
{
    private readonly TimerService _timerService = new();
    private bool _isFullscreen;
    private Rect _restoreBounds;
    private TimeSpan _readyDuration;
    private bool _blockerWarningDismissed;
    private string? _currentBlockerName;
    private bool _currentIsCustomApp;
    private string[] _currentRunningCustomApps = [];
    private int _lastMilestoneChecked = -1;
    private int _lastBroadcastSecs = -1;
    private readonly LaunchOverrides? _launchOverrides;

    public MainWindow(LaunchOverrides? overrides = null)
    {
        InitializeComponent();
        _launchOverrides = overrides;

        int initialSeconds = App.Settings.AutoStartDurationSeconds > 0 ? App.Settings.AutoStartDurationSeconds : 60;
        _readyDuration = TimeSpan.FromSeconds(initialSeconds);

        _timerService.Tick += OnTimerTick;
        _timerService.Completed += OnTimerCompleted;
        _timerService.StateChanged += OnTimerStateChanged;
        CountdownControl.CustomDurationSet += OnCustomDurationSet;
        CountdownControl.DurationPreviewChanged += OnDurationPreviewChanged;
        SettingsPanel.Closed += () => SettingsOverlay.Visibility = Visibility.Collapsed;
        SettingsPanel.SettingsChanged += OnSettingsChanged;
        SettingsPanel.HistoryRequested += ShowHistoryView;
        HistoryControl.Closed += OnHistoryClosed;
        WakeUpControl.StartRequested += OnWakeUpStartRequested;
        WakeUpControl.ExitRequested += () => Close();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        HeaderTitleText.Text = AppConfig.Instance.App.DisplayName;

        WindowBackdropService.EnableMicaOrAcrylic(this, ThemeService.Instance.IsDarkActual);
        ThemeService.Instance.ThemeChanged += isDark => WindowBackdropService.EnableMicaOrAcrylic(this, isDark);

        Topmost = App.Settings.AlwaysOnTop;
        UpdatePinVisual();
        UpdateSoundVisual();

        HistoryService.ReconcilePendingStartupSessions();
        CheckForSleepBlockers(isStartup: true);
        if (App.Settings.CheckForUpdatesOnStartup)
        {
            CheckForAppUpdatesSilently();
        }
        Task.Delay(1500).ContinueWith(_ => Dispatcher.Invoke(MemoryService.TrimWorkingSet));

        if (_launchOverrides != null && _launchOverrides.HasOverrides)
        {
            ApplyRuntimeOverrides(_launchOverrides);
        }
        else if (App.Settings.AutoStartOnLaunch)
        {
            int launchSeconds = App.Settings.AutoStartDurationSeconds > 0 ? App.Settings.AutoStartDurationSeconds : 60;
            _readyDuration = TimeSpan.FromSeconds(launchSeconds);
            _timerService.Start(_readyDuration);
            BringToFrontAndRestore();
        }
        else
        {
            int initialSeconds = App.Settings.AutoStartDurationSeconds > 0 ? App.Settings.AutoStartDurationSeconds : 60;
            _readyDuration = TimeSpan.FromSeconds(initialSeconds);
            OnTimerStateChanged(TimerState.Stopped);
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            HistoryService.LogSessionResumed(DateTime.Now);
            Dispatcher.Invoke(ShowWakeUpView);
        }
    }

    private void ShowWakeUpView()
    {
        TimeSpan sessionDuration = _readyDuration > TimeSpan.Zero ? _readyDuration : TimeSpan.FromMinutes(1);
        WakeUpControl.Initialize(App.Settings.WakeUpTitle, App.Settings.WakeUpMessage, sessionDuration);
        WakeUpOverlay.Visibility = Visibility.Visible;
    }

    private void DismissWakeUpOverlay()
    {
        if (WakeUpOverlay.Visibility == Visibility.Visible)
        {
            WakeUpOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private bool _openedHistoryFromSettings;

    private void ShowHistoryView()
    {
        _openedHistoryFromSettings = (SettingsOverlay.Visibility == Visibility.Visible);
        if (_openedHistoryFromSettings) SettingsOverlay.Visibility = Visibility.Collapsed;
        HistoryControl.RefreshData();
        HistoryOverlay.Visibility = Visibility.Visible;
    }

    private void OnHistoryClosed()
    {
        HistoryOverlay.Visibility = Visibility.Collapsed;
        if (_openedHistoryFromSettings)
        {
            SettingsPanel.LoadValues();
            SettingsOverlay.Visibility = Visibility.Visible;
            _openedHistoryFromSettings = false;
        }
    }

    private void OnWakeUpStartRequested(TimeSpan duration)
    {
        WakeUpOverlay.Visibility = Visibility.Collapsed;
        _lastMilestoneChecked = -1;
        _blockerWarningDismissed = false;
        CheckForSleepBlockers();
        _readyDuration = duration;
        _timerService.Start(duration);
    }

    private void OnTimerTick(TimeSpan remaining, double progressFraction)
    {
        if (_timerService.State == TimerState.Running)
        {
            UpdateDisplay(remaining);

            int remainingSecs = (int)Math.Ceiling(remaining.TotalSeconds);
            if (remainingSecs != _lastBroadcastSecs)
            {
                _lastBroadcastSecs = remainingSecs;
                IpcService.BroadcastState(TimerStateSnapshot.Running(App.Settings.SelectedPowerAction.ToString(), remainingSecs, (int)_readyDuration.TotalSeconds));
            }

            if (remainingSecs != _lastMilestoneChecked)
            {
                bool shouldCheck = false;
                if (remainingSecs == 5)
                {
                    shouldCheck = true; // Final 5-second sanity check before 0
                }
                else if (App.Settings.PeriodicBlockerScanEnabled)
                {
                    int interval = Math.Max(2, App.Settings.PeriodicBlockerScanIntervalSeconds);
                    shouldCheck = (remainingSecs % interval == 0);
                }
                else
                {
                    var milestones = AppConfig.Instance.Defaults.BlockerCheckMilestonesSeconds;
                    shouldCheck = Array.IndexOf(milestones, remainingSecs) >= 0;
                }

                if (shouldCheck)
                {
                    _lastMilestoneChecked = remainingSecs;
                    CheckForSleepBlockers();
                }
            }
        }
    }

    private void OnTimerStateChanged(TimerState state)
    {
        _lastBroadcastSecs = -1;
        string act = App.Settings.SelectedPowerAction.ToString();
        int rem = (int)Math.Ceiling(_timerService.RemainingTime.TotalSeconds), total = (int)_readyDuration.TotalSeconds;
        if (state == TimerState.Running)
        {
            DismissWakeUpOverlay();
            IpcService.BroadcastState(TimerStateSnapshot.Running(act, rem, total));
            PrimaryActionButton.Content = "STOP (Esc)";
            PrimaryActionButton.Style = (Style)FindResource("DangerButtonStyle");
            PrimaryActionButton.ToolTip = "Stop Countdown (Shortcut: Esc)";
            SetSecondaryButtonsState(false);
            UpdateDisplay(_timerService.RemainingTime);
        }
        else if (state == TimerState.Paused)
        {
            IpcService.BroadcastState(TimerStateSnapshot.Paused(act, rem, total));
            PrimaryActionButton.Content = "RESUME";
            PrimaryActionButton.Style = (Style)FindResource("AccentButtonStyle");
            PrimaryActionButton.ToolTip = "Resume Countdown";
            SetSecondaryButtonsState(false);
            UpdateDisplay(_timerService.RemainingTime);
        }
        else
        {
            IpcService.BroadcastState(TimerStateSnapshot.Stopped(act, total));
            PrimaryActionButton.Style = (Style)FindResource("StartButtonStyle");
            PrimaryActionButton.ToolTip = "Start Countdown";
            SetSecondaryButtonsState(true);
            _blockerWarningDismissed = false;
            BlockerWarningPill.Visibility = Visibility.Collapsed;
            BlockerDialogOverlay.Visibility = Visibility.Collapsed;
            RefreshReadyDisplay();
        }
    }

    private void SetSecondaryButtonsState(bool enabled)
    {
        MinusOneButton.IsEnabled = PlusOneButton.IsEnabled = PencilButton.IsEnabled = ResetButton.IsEnabled = GearButton.IsEnabled = enabled;
        MinusOneButton.Opacity = PlusOneButton.Opacity = PencilButton.Opacity = ResetButton.Opacity = GearButton.Opacity = enabled ? 1.0 : 0.35;
        GearButton.ToolTip = enabled ? "Settings" : "Settings locked during active countdown";
    }

    private void RefreshReadyDisplay()
    {
        UpdateStartButtonContent();
        UpdateDisplay(_readyDuration);
        UpdateMinusButtonState(_readyDuration);
    }

    private void UpdateStartButtonContent()
    {
        string label = FormatShortDuration(_readyDuration);
        PrimaryActionButton.Content = $"START ({label})";
    }

    private void UpdateMinusButtonState(TimeSpan duration)
    {
        bool canSubtract = duration.TotalSeconds > 60;
        MinusOneButton.IsEnabled = canSubtract;
        MinusOneButton.Opacity = canSubtract ? 1.0 : 0.35;
    }

    private static string FormatShortDuration(TimeSpan ts) =>
        ts.TotalHours >= 1 ? (ts.Minutes > 0 ? $"{(int)ts.TotalHours}h {ts.Minutes}m" : $"{(int)ts.TotalHours}h") :
        ts.TotalMinutes >= 1 ? (ts.Seconds > 0 ? $"{(int)ts.TotalMinutes}m {ts.Seconds}s" : $"{(int)ts.TotalMinutes}m") :
        $"{Math.Max(1, (int)ts.TotalSeconds)}s";

    private void OnTimerCompleted()
    {
        _blockerWarningDismissed = false;
        SoundService.PlayCompletion();
        var action = App.Settings.SelectedPowerAction;
        IpcService.BroadcastState(TimerStateSnapshot.Completed(action.ToString()));
        string recordId = HistoryService.LogSessionTriggered(action, _readyDuration);
        if (!PowerService.ExecuteAction(action, out string error) && !string.IsNullOrWhiteSpace(error))
        {
            HistoryService.LogSessionFailed(recordId, error);
            MessageBox.Show($"Failed to execute {action}: {error}", "Smart Power Scheduler", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else if (action == PowerAction.Sleep)
        {
            ShowWakeUpView();
        }
    }

    private void UpdateDisplay(TimeSpan remaining) =>
        CountdownControl.UpdateTime(remaining, App.Settings.SelectedPowerAction, _timerService.State);

    private void OnCustomDurationSet(TimeSpan newDuration)
    {
        _readyDuration = newDuration;
        if (_timerService.State == TimerState.Running) _timerService.Start(newDuration);
        else RefreshReadyDisplay();
    }

    private void OnDurationPreviewChanged(TimeSpan preview)
    {
        if (_timerService.State == TimerState.Stopped) { _readyDuration = preview; RefreshReadyDisplay(); }
    }

    private void OnSettingsChanged()
    {
        Topmost = App.Settings.AlwaysOnTop;
        UpdatePinVisual();
        if (_timerService.State == TimerState.Stopped)
        {
            int initialSeconds = App.Settings.AutoStartDurationSeconds > 0 ? App.Settings.AutoStartDurationSeconds : 60;
            _readyDuration = TimeSpan.FromSeconds(initialSeconds);
            RefreshReadyDisplay();
        }
        else
        {
            UpdateDisplay(_timerService.RemainingTime);
            UpdateMinusButtonState(_timerService.RemainingTime);
        }
    }

    private void SoundButton_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.SoundEnabled = !App.Settings.SoundEnabled;
        App.Settings.Save();
        UpdateSoundVisual();
        if (App.Settings.SoundEnabled) SoundService.PlayToggleTest();
    }

    private void UpdateSoundVisual()
    {
        bool sound = App.Settings.SoundEnabled;
        SoundButton.Opacity = sound ? 1.0 : 0.45;
        SoundIconText.Text = sound ? "🔊" : "🔇";
        SoundIconText.Foreground = (Brush)FindResource(sound ? "AccentBrush" : "TextSecondaryBrush");
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.AlwaysOnTop = !App.Settings.AlwaysOnTop;
        Topmost = App.Settings.AlwaysOnTop;
        App.Settings.Save();
        UpdatePinVisual();
    }

    private void UpdatePinVisual()
    {
        PinButton.Opacity = Topmost ? 1.0 : 0.45;
        PinIconText.Foreground = (Brush)FindResource(Topmost ? "AccentBrush" : "TextSecondaryBrush");
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        _isFullscreen = !_isFullscreen;
        if (_isFullscreen)
        {
            _restoreBounds = new Rect(Left, Top, Width, Height);
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            FullscreenIconText.Text = "🗗";
        }
        else
        {
            WindowState = WindowState.Normal;
            if (_restoreBounds.Width > 0 && _restoreBounds.Height > 0)
            {
                Left = _restoreBounds.Left;
                Top = _restoreBounds.Top;
                Width = _restoreBounds.Width;
                Height = _restoreBounds.Height;
            }
            FullscreenIconText.Text = "⛶";
        }
    }

    private void GearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_timerService.State == TimerState.Running) return;
        SettingsPanel.LoadValues();
        SettingsOverlay.Visibility = Visibility.Visible;
    }

    private void PrimaryActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_timerService.State == TimerState.Running) { _timerService.Stop(); return; }
        if (_timerService.State == TimerState.Paused) { _timerService.Resume(); return; }

        if (!string.IsNullOrWhiteSpace(_currentBlockerName) && !_blockerWarningDismissed)
        {
            ShowBlockerDialog("⚠️ Blocker Detected Before Start");
            return;
        }

        CountdownControl.CommitIfEditing();
        _lastMilestoneChecked = -1;
        _blockerWarningDismissed = false;
        DismissWakeUpOverlay();
        BringToFrontAndRestore();
        _timerService.Start(_readyDuration);
        CheckForSleepBlockers();
    }

    private void CheckForSleepBlockers(bool isStartup = false)
    {
        Task.Run(() =>
        {
            var result = SleepBlockerService.DetectActiveBlocker();
            if (!result.HasInhibitor)
            {
                Dispatcher.Invoke(() =>
                {
                    _currentBlockerName = null;
                    _currentIsCustomApp = false;
                    _currentRunningCustomApps = [];
                    _blockerWarningDismissed = false;
                    BlockerWarningPill.Visibility = Visibility.Collapsed;
                    BlockerDialogOverlay.Visibility = Visibility.Collapsed;
                });
                return;
            }

            var action = App.Settings.SelectedPowerAction;
            bool isForce = action == PowerAction.ForceShutdown || action == PowerAction.ForceRestart;
            if (isForce && !result.IsCustomApp)
            {
                // Force actions intentionally bypass system sleep blockers
                return;
            }

            Dispatcher.Invoke(() =>
            {
                _currentBlockerName = result.DisplayName;
                _currentIsCustomApp = result.IsCustomApp;
                _currentRunningCustomApps = result.RunningCustomApps ?? [];

                string betaSuffix = AppConfig.Instance.Defaults.CustomProtectedAppsIsBeta ? " (Beta)" : "";
                BlockerWarningText.Text = _currentIsCustomApp
                    ? $"Protected App Active{betaSuffix}: {_currentBlockerName}"
                    : $"Blocker: {_currentBlockerName}";
                BlockerWarningPill.Visibility = Visibility.Visible;

                if (_timerService.State == TimerState.Running && !_blockerWarningDismissed)
                {
                    _timerService.Pause();
                    if (App.Settings.BlockerAlertSoundEnabled) SoundService.PlayBlockerAlert();
                    ShowBlockerDialog(_currentIsCustomApp
                        ? $"⚠️ Timer Paused: Custom Protected App Active{betaSuffix}"
                        : "⚠️ Timer Paused: Blocker Detected");
                }
                else if (_timerService.State == TimerState.Stopped && !_blockerWarningDismissed)
                {
                    if (isStartup && App.Settings.StartupBlockerAlertSoundEnabled)
                        SoundService.PlayBlockerAlert();
                    ShowBlockerDialog(_currentIsCustomApp
                        ? $"⚠️ Custom Protected App Active{betaSuffix}"
                        : "⚠️ Blocker Detected: Action Required");
                }
            });
        });
    }

    private void ShowBlockerDialog(string title)
    {
        string actName = PowerService.GetActionDisplayName(App.Settings.SelectedPowerAction);
        string inhibitor = _currentBlockerName ?? "Protected App";
        BlockerDialogTitle.Text = title;

        if (_currentIsCustomApp)
        {
            BlockerDialogMessage.Text = $"{inhibitor} is currently running. Scheduled {actName} is paused to protect your active work.\n\n(To disable this, remove it from Settings > Custom Protected Apps)";
            CloseBlockerAndResumeButton.Content = $"⚠️ Force Close {inhibitor} & {(_timerService.State == TimerState.Stopped ? "Start" : "Resume")}";
            DismissBlockerWarningButton.Content = "Ignore & Resume Countdown";
            StopBlockerTimerButton.Content = "Stop Countdown & Keep Working";
        }
        else
        {
            BlockerDialogMessage.Text = $"Application '{inhibitor}' is actively preventing scheduled {actName}.\n\nNormal {actName} will be vetoed by Windows. Choose an action below:";
            CloseBlockerAndResumeButton.Content = $"🛑 Close {inhibitor} & {(_timerService.State == TimerState.Stopped ? "Start" : "Resume")}";
            DismissBlockerWarningButton.Content = "Ignore & Resume Timer";
            StopBlockerTimerButton.Content = "Stop Countdown";
        }

        BlockerDialogOverlay.Visibility = Visibility.Visible;
    }

    private void BlockerWarningPill_MouseDown(object sender, MouseButtonEventArgs e)
    {
        string betaSuffix = AppConfig.Instance.Defaults.CustomProtectedAppsIsBeta ? " (Beta)" : "";
        string title = _currentIsCustomApp
            ? (_timerService.State == TimerState.Paused ? $"⚠️ Timer Paused: Custom Protected App Active{betaSuffix}" : $"⚠️ Custom Protected App Active{betaSuffix}")
            : (_timerService.State == TimerState.Paused ? "⚠️ Timer Paused: Blocker Detected" : "⚠️ Blocker Active");
        ShowBlockerDialog(title);
    }

    private void CloseBlockerAndResumeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentIsCustomApp)
        {
            var mbr = MessageBox.Show(
                $"Force closing {_currentBlockerName} may cause unsaved documents or progress to be permanently lost.\n\nDo you want to proceed and terminate the application?",
                "Confirm Force Close",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (mbr != MessageBoxResult.Yes) return;

            if (_currentRunningCustomApps.Length > 0)
            {
                foreach (var app in _currentRunningCustomApps)
                {
                    SleepBlockerService.TryCloseBlockerProcess(app);
                }
            }
            else if (!string.IsNullOrWhiteSpace(_currentBlockerName))
            {
                SleepBlockerService.TryCloseBlockerProcess(_currentBlockerName);
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(_currentBlockerName))
                SleepBlockerService.TryCloseBlockerProcess(_currentBlockerName);
        }

        _currentBlockerName = null;
        _currentIsCustomApp = false;
        _currentRunningCustomApps = [];
        _blockerWarningDismissed = false;
        BlockerDialogOverlay.Visibility = BlockerWarningPill.Visibility = Visibility.Collapsed;
        ResumeOrStartTimer();
    }

    private void DismissBlockerWarningButton_Click(object sender, RoutedEventArgs e)
    {
        BlockerDialogOverlay.Visibility = Visibility.Collapsed;
        _blockerWarningDismissed = true;
        BlockerWarningPill.Visibility = Visibility.Visible;
        ResumeOrStartTimer();
    }

    private void ResumeOrStartTimer()
    {
        DismissWakeUpOverlay();
        BringToFrontAndRestore();
        if (_timerService.State == TimerState.Paused) _timerService.Resume();
        else if (_timerService.State == TimerState.Stopped) _timerService.Start(_readyDuration);
    }

    private void StopBlockerTimerButton_Click(object sender, RoutedEventArgs e)
    {
        BlockerDialogOverlay.Visibility = Visibility.Collapsed;
        _blockerWarningDismissed = false;
        _timerService.Stop();
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_timerService.State != TimerState.Stopped) return;
        CountdownControl.CancelInlineEdit();
        int initialSeconds = App.Settings.AutoStartDurationSeconds > 0 ? App.Settings.AutoStartDurationSeconds : 60;
        _readyDuration = TimeSpan.FromSeconds(initialSeconds);
        AdjustDuration(TimeSpan.Zero);
    }

    private void AdjustDuration(TimeSpan delta) { _readyDuration = _readyDuration.Add(delta); RefreshReadyDisplay(); }

    private void MinusOneButton_Click(object sender, RoutedEventArgs e) { if (_timerService.State == TimerState.Stopped && _readyDuration > TimeSpan.FromMinutes(1)) AdjustDuration(TimeSpan.FromMinutes(-1)); }
    private void PlusOneButton_Click(object sender, RoutedEventArgs e) { if (_timerService.State == TimerState.Stopped) AdjustDuration(TimeSpan.FromMinutes(1)); }
    private void PencilButton_Click(object sender, RoutedEventArgs e) { if (_timerService.State == TimerState.Stopped) CountdownControl.StartInlineEdit(); }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (BlockerDialogOverlay.Visibility == Visibility.Visible) { BlockerDialogOverlay.Visibility = Visibility.Collapsed; e.Handled = true; return; }
            if (HistoryOverlay.Visibility == Visibility.Visible) { OnHistoryClosed(); e.Handled = true; return; }
            if (WakeUpOverlay.Visibility == Visibility.Visible) { WakeUpOverlay.Visibility = Visibility.Collapsed; e.Handled = true; return; }
            if (SettingsOverlay.Visibility == Visibility.Visible) { SettingsOverlay.Visibility = Visibility.Collapsed; e.Handled = true; return; }
            if (_isFullscreen) { ToggleFullscreen(); e.Handled = true; return; }
            if (_timerService.State == TimerState.Running) { _timerService.Stop(); e.Handled = true; }
        }
        else if (e.Key == Key.F11) { ToggleFullscreen(); e.Handled = true; }
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr ProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private const int SW_RESTORE = 9;
    private const byte VK_MENU = 0x12;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    public void BringToFrontAndRestore()
    {
        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        helper.EnsureHandle();
        IntPtr hWnd = helper.Handle;

        if (hWnd != IntPtr.Zero)
        {
            // 1. Force native Win32 window restoration from iconic/minimized state
            if (IsIconic(hWnd) || WindowState == WindowState.Minimized)
            {
                ShowWindow(hWnd, SW_RESTORE);
                WindowState = WindowState.Normal;
            }

            // 2. Unlock Windows Foreground Lockout
            IntPtr foregroundWnd = GetForegroundWindow();
            uint targetThreadId = GetCurrentThreadId();
            uint foreThreadId = foregroundWnd != IntPtr.Zero ? GetWindowThreadProcessId(foregroundWnd, IntPtr.Zero) : 0;
            bool attached = false;

            try
            {
                if (foreThreadId != 0 && foreThreadId != targetThreadId)
                {
                    attached = AttachThreadInput(foreThreadId, targetThreadId, true);
                }

                // Simulate Alt key press/release to grant foreground privileges under Windows 10/11
                keybd_event(VK_MENU, 0x38, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
                keybd_event(VK_MENU, 0x38, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);

                BringWindowToTop(hWnd);
                SetForegroundWindow(hWnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(foreThreadId, targetThreadId, false);
                }
            }
        }
        else if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        // 3. WPF Level Activation
        Activate();
        Focus();

        // 4. Temporarily elevate Z-order to top if not already pinned AlwaysOnTop
        Topmost = true;
        if (!App.Settings.AlwaysOnTop)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!App.Settings.AlwaysOnTop)
                {
                    Topmost = false;
                }
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    public void ApplyRuntimeOverrides(LaunchOverrides? overrides)
    {
        if (overrides == null || !overrides.HasOverrides) return;
        if (overrides.StopRequested) { _timerService.Stop(); return; }
        BringToFrontAndRestore();
        DismissWakeUpOverlay();
        if (overrides.Action.HasValue) App.Settings.SelectedPowerAction = overrides.Action.Value;
        if (overrides.SoundEnabled.HasValue) { App.Settings.SoundEnabled = overrides.SoundEnabled.Value; UpdateSoundVisual(); }
        if (overrides.SoundVolume.HasValue) App.Settings.SoundVolume = overrides.SoundVolume.Value;
        if (overrides.Duration.HasValue) _readyDuration = overrides.Duration.Value;
        _timerService.Stop();
        RefreshReadyDisplay();
        if (overrides.AutoStart)
        {
            _lastMilestoneChecked = -1;
            _blockerWarningDismissed = false;
            _timerService.Start(_readyDuration);
            CheckForSleepBlockers();
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleFullscreen(); return; }
        if (e.ButtonState == MouseButtonState.Pressed && !_isFullscreen) DragMove();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized) MemoryService.TrimWorkingSet();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) { WindowState = WindowState.Minimized; MemoryService.TrimWorkingSet(); }
    private void CloseWindowButton_Click(object sender, RoutedEventArgs e) => Close();

    private string? _pendingUpdateUrl;

    private void CheckForAppUpdatesSilently()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(2500); // Non-blocking delay after launch
            var result = await UpdateService.CheckForUpdatesAsync();
            if (result.IsSuccess && result.IsUpdateAvailable)
            {
                Dispatcher.Invoke(() =>
                {
                    _pendingUpdateUrl = result.ReleaseUrl;
                    UpdateBannerText.Text = $"✨ Update available: v{result.LatestVersion}";
                    UpdateBanner.Visibility = Visibility.Visible;
                });
            }
        });
    }

    private void UpdateBannerDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateService.OpenReleaseUrl(_pendingUpdateUrl ?? "");
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    private void UpdateBannerDismissButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateBanner.Visibility = Visibility.Collapsed;
    }
}
