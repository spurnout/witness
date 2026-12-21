using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GoatShot.App.Controls;
using GoatShot.App.Models;
using GoatShot.App.Services;
using GoatShot.App.Windows;

namespace GoatShot.App;

public partial class MainWindow : Window
{
    private readonly AppServices _services;
    private readonly BulkObservableCollection<CaptureItem> _captures = new();
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly ObservableCollection<UploadQueueItem> _uploadQueueItems = new();
    private List<CaptureItem> _allCaptures = new();
    private string _libraryFilter = "All";
    private bool _allowClose;
    private bool _recordingControlsReady;
    private bool _savingGif;
    private bool _recordingMp4;
    private bool _settingsPrewarmQueued;
    private bool _replayStatusSubscribed;
    private SettingsWindow? _prewarmedSettingsWindow;
    private ShareHistoryWindow? _shareHistoryWindow;
    private AiHistoryWindow? _aiHistoryWindow;
    private CaptureGalleryWindow? _captureGalleryWindow;
    private readonly List<CaptureTaskWindow> _captureTaskWindows = new();
    private bool _rebuildingCaptureList;
    private int _previewLoadVersion;
    private string? _previewKey;
    private CaptureItem? _pendingPreviewItem;
    private CancellationTokenSource? _webcamPreviewCts;
    private Task? _webcamPreviewTask;
    private readonly bool _auditMode;
    private readonly bool _startHidden;
    private readonly HashSet<string> _previewOcrInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<System.Windows.Shapes.Rectangle> _previewFlashOverlays = new();
    private CaptureItem? _previewSelectionItem;
    private System.Windows.Point? _previewSelectionStart;
    private System.Windows.Shapes.Rectangle? _previewSelectionRectangle;
    private DispatcherTimer? _previewFlashTimer;
    private bool _previewLiveTextEnabled;
    private bool? _inspectorVisibleOverride;
    private const string SensitiveScanNotePrefix = "Sensitive scan:";
    private const string AiAnalysisNotePrefix = "AI analysis:";

    public MainWindow(AppServices services, bool auditMode = false, bool startHidden = false)
    {
        _services = services;
        _auditMode = auditMode;
        _startHidden = startHidden;
        InitializeComponent();
        RefreshReplaySaveHint();
        ReplayStateButton.ToolTip = $"Replay keeps only a bounded local rolling buffer until you save it.{DescribeHotkey(HotkeyAction.ToggleReplay, " Arm/pause: {0}")}";
        WpfAccessibilityNameHelper.ApplyGeneratedNames(this);
        CaptureList.ItemsSource = _captures;
        _searchTimer.Tick += (_, _) => ApplyFilter(refreshSummary: false);
        Closed += (_, _) => _searchTimer.Stop();
        QueueList.ItemsSource = _uploadQueueItems;
        IsVisibleChanged += MainWindow_IsVisibleChanged;
        UpdateWorkspaceLayout();
    }

    private void Workspace_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateWorkspaceLayout();

    private void RefreshReplaySaveHint() => SaveReplayButton.ToolTip = SaveReplayButton.IsEnabled
        ? $"Save the configured preceding interval{DescribeHotkey(HotkeyAction.SaveReplay)}"
        : "Arm Replay and let it buffer before saving. Choose Replay off to set it up.";

    private void ToggleDetails_Click(object sender, RoutedEventArgs e)
    {
        _inspectorVisibleOverride = InspectorPanel.Visibility != Visibility.Visible;
        UpdateWorkspaceLayout();
    }

    private void UpdateWorkspaceLayout()
    {
        if (InspectorPanel is null || LibrarySidebarColumn is null || DetailsToggleButton is null)
        {
            return;
        }

        var width = ActualWidth > 0 ? ActualWidth : Width;
        var showDetails = _inspectorVisibleOverride ?? width >= 1280;
        LibrarySidebarColumn.Width = new GridLength(width < 1280 ? 184 : 220);
        InspectorColumn.Width = new GridLength(showDetails ? 300 : 0);
        InspectorPanel.Visibility = showDetails ? Visibility.Visible : Visibility.Collapsed;
        DetailsToggleButton.Content = showDetails ? "Hide details" : "Details";
        DetailsToggleButton.ToolTip = showDetails ? "Hide capture details to give the image more room" : "Show capture details, privacy, and sharing status";
        AutomationProperties.SetName(DetailsToggleButton, showDetails ? "Hide capture details" : "Show capture details");
    }

    // Settings being reset or a secret being dropped is exactly the kind of thing that must not pass
    // silently, so it is reported once at startup rather than only living in the status line.
    private void ReportSettingsLoadIssues()
    {
        var diagnostics = _services.SettingsStore.LastLoadDiagnostics;
        if (!diagnostics.HasIssues)
        {
            return;
        }

        var summary = string.Join(Environment.NewLine, diagnostics.Warnings);
        SetStatus(diagnostics.RecoveredFromUnreadableFile
            ? "Settings could not be read and were reset to defaults."
            : "Some saved settings could not be restored.");

        _ = Dispatcher.BeginInvoke(
            () => System.Windows.MessageBox.Show(
                this,
                summary,
                diagnostics.RecoveredFromUnreadableFile ? "Receipts settings were reset" : "Receipts settings",
                MessageBoxButton.OK,
                MessageBoxImage.Warning),
            DispatcherPriority.ApplicationIdle);
    }

    private void Hotkeys_RegistrationsChanged(object? sender, EventArgs e) =>
        Dispatcher.Invoke(RefreshHotkeySurfaces);

    // Re-reads every surface that quotes a gesture. Called on attach and again whenever the user
    // rebinds, so hints never advertise a chord that is no longer registered.
    private void RefreshHotkeySurfaces()
    {
        HotkeyText.Text = string.Join(Environment.NewLine, _services.Hotkeys.RegistrationReport);
        var instantCapture = _services.Hotkeys.DisplayGesture(HotkeyAction.AllInOneCapture);
        if (instantCapture.Length == 0)
        {
            instantCapture = _services.Hotkeys.DisplayGesture(HotkeyAction.RegionCapture);
        }
        EmptyStateHotkeyRun.Text = instantCapture.Length == 0 ? "Region" : instantCapture;
        InstantCaptureHintText.Text = instantCapture.Length == 0
            ? "Set an instant capture shortcut in Settings"
            : $"{instantCapture} = instant region capture";
        RefreshRecordingCommands();
        RefreshReplaySaveHint();
        ReplayStateButton.ToolTip = "Replay keeps only a bounded local rolling buffer until you save it." +
            DescribeHotkey(HotkeyAction.ToggleReplay, " Arm/pause: {0}");
    }

    // Reads the gesture the hotkey service actually resolved rather than the persisted mirror, so a
    // tooltip never advertises a chord the user has since rebound or cleared.
    private string DescribeHotkey(HotkeyAction action, string format = " ({0})")
    {
        var gesture = _services.Hotkeys.DisplayGesture(action);
        return gesture.Length == 0 ? string.Empty : string.Format(CultureInfo.CurrentCulture, format, gesture);
    }

    public async void CaptureRegionCommand(string? hotkeyProfile = null) => await CaptureRegionAsync(hotkeyProfile);
    public async void CaptureWindowCommand(string? hotkeyProfile = null) => await CaptureActiveWindowAsync(hotkeyProfile);
    public async void CaptureScrollingWindowCommand() => await CaptureScrollingWindowAsync();
    public async void CaptureHorizontalScrollingWindowCommand() => await CaptureScrollingWindowAsync(ScrollingCaptureAxis.Horizontal);
    public async void CaptureFullscreenCommand(string? hotkeyProfile = null) => await CaptureWithWorkspaceHiddenAsync(async () => await _services.Screenshots.CaptureFullScreenAsync(), hotkeyProfile);
    public async void CaptureAllMonitorsCommand(string? hotkeyProfile = null) => await CaptureWithWorkspaceHiddenAsync(async () => await _services.Screenshots.CaptureAllMonitorsAsync(), hotkeyProfile);
    public async void CaptureMonitorCommand(string? hotkeyProfile = null) => await CaptureWithWorkspaceHiddenAsync(async () => await _services.Screenshots.CaptureActiveMonitorAsync(), hotkeyProfile);
    public async void CaptureFixedRegionCommand(int width, int height, string? hotkeyProfile = null) => await CaptureWithWorkspaceHiddenAsync(async () => await _services.Screenshots.CaptureFixedRegionAtCursorAsync(width, height), hotkeyProfile);
    public async void CaptureLastRegionCommand(string? hotkeyProfile = null) => await CaptureWithWorkspaceHiddenAsync(() => _services.Screenshots.CaptureLastRegionAsync(this), hotkeyProfile);
    public async void ToggleStepRecorderCommand() => await ToggleStepRecorderAsync();
    public async void RecordShortMp4Command() => await RecordShortMp4Async(RecordingCaptureTarget.ActiveMonitor());
    public void ToggleRecordingPauseCommand()
    {
        var result = _services.Recording.TogglePauseRecording();
        SetStatus(result.Message);
        RefreshRecordingSetupText();
    }

    public async void ToggleRecordingCommand(string? hotkeyProfile = null)
    {
        await ToggleRecordingAsync(RecordingCaptureTarget.ActiveMonitor(), hotkeyProfile);
    }

    private async Task ToggleRecordingAsync(
        RecordingCaptureTarget target,
        string? hotkeyProfile = null)
    {
        if (_savingGif || _recordingMp4)
        {
            SetStatus(_savingGif ? "Saving the GIF…" : "The five-second MP4 is in progress.");
            return;
        }

        _savingGif = _services.Recording.IsRecording;
        try
        {
            RefreshRecordingCommands();
            await ToggleGifAsync(target, hotkeyProfile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or System.Runtime.InteropServices.ExternalException)
        {
            SetStatus($"GIF recording failed. {ex.Message}");
            _services.Tray?.ShowCaptureNotification("GIF recording failed. Open Receipts for details.");
        }
        finally
        {
            _savingGif = false;
            RefreshRecordingCommands();
        }
    }

    private async Task ToggleGifAsync(RecordingCaptureTarget target, string? hotkeyProfile)
    {
        var recordingSettings = ReadRecordingSettingsFromControls();
        _services.SaveSettings();
        var result = await _services.Recording.ToggleGifRecordingAsync(
            target,
            recordingSettings,
            new AnimationExportOptions
            {
                FrameRate = recordingSettings.FramesPerSecond,
                GifTimingMode = "Smooth",
                Quality = "High"
            });
        if (result.Item is not null)
        {
            if (!string.IsNullOrWhiteSpace(hotkeyProfile))
            {
                result.Item.HotkeyProfile = HotkeyProfileNames.Normalize(hotkeyProfile);
                await _services.WorkspaceStore.UpdateItemAsync(result.Item);
            }

            AddCaptureToLibrary(result.Item);
            await _services.Automation.ProcessRecordingCompletedAsync(result.Item);
        }

        SetStatus(result.Message);
        RefreshRecordingSetupText();
    }

    public void PickColorCommand() => PickColor();
    public void OcrTextGrabCommand() => OcrRegionCommand();
    public void OpenPixelRulerCommand() => OpenPixelRuler();
    public async void ImportClipboardCommand() => await ImportClipboardAsync();
    public async void OpenSettingsCommand(string? sectionKey = null) => await OpenSettingsAsync(sectionKey);
    public void ShowWorkspaceCommand()
    {
        _captureGalleryWindow?.Close();
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    public void ExitCommand()
    {
        _allowClose = true;
        System.Windows.Application.Current.Shutdown();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var startupOptions = AppStartupOptions.Parse(
            Environment.GetCommandLineArgs().Skip(1),
            BrandEnvironment.Resolve("OPEN_SETTINGS").Value,
            BrandEnvironment.Resolve("SETTINGS_SECTION").Value);
        if (startupOptions.OpenSettings)
        {
            await OpenSettingsAsync(startupOptions.SettingsSection);
        }

        LoadCaptures();
        RefreshDiagnostics();
        _ = RefreshUploadQueueAsync();
        LoadRecordingControls();

        if (_auditMode)
        {
            return;
        }

        _services.Hotkeys.Attach(this);
        _services.Hotkeys.ActionTriggered += Hotkeys_ActionTriggered;
        _services.Hotkeys.RegistrationsChanged += Hotkeys_RegistrationsChanged;
        RefreshHotkeySurfaces();
        ReportSettingsLoadIssues();

        _services.Automation.StatusChanged += Service_StatusChanged;
        _services.Automation.CaptureImported += Automation_CaptureImported;
        _services.WatchFolders.StatusChanged += Service_StatusChanged;
        _services.WatchFolders.Restart();
        _services.UploadQueueWorker.StatusChanged += Service_StatusChanged;
        _services.UploadQueueWorker.Start();
        _services.OcrIndexWorker.StatusChanged += Service_StatusChanged;
        _services.OcrIndexWorker.ItemIndexed += OcrIndexWorker_ItemIndexed;
        _services.OcrIndexWorker.Start();
        _services.StepRecorder.StatusChanged += Service_StatusChanged;
        _services.StepRecorder.StepCaptured += StepRecorder_StepCaptured;
        SubscribeReplayStatus();
        UpdateReplayUi(_services.Replay.GetStatus());

        _services.AttachTray(this);
        RefreshRecordingCommands();
        _services.Tray?.UpdateReplayStatus(_services.Replay.GetStatus());
        QueueSettingsPrewarm();

        if (_services.Settings.Replay.ConsentGranted && _services.Settings.Replay.AutoArmAtSignIn)
        {
            _ = ArmReplayAsync();
        }

        if (_startHidden)
        {
            ShowInTaskbar = false;
            Hide();
            SetStatus("Receipts started in the tray.");
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        StopWebcamPreview("Preview stopped.");
        if (_auditMode)
        {
            return;
        }

        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        Hide();
        SetStatus("Receipts is still running in the tray.");
    }

    internal void PrepareRecordingAuditSurface()
    {
        if (!_auditMode)
        {
            throw new InvalidOperationException("The recording audit surface is available only in audit mode.");
        }

        RecordingControlsAuditContainer.Visibility = Visibility.Visible;
        RecordingControlsAuditContainer.IsHitTestVisible = true;
    }

    private void Hotkeys_ActionTriggered(object? sender, HotkeyAction action)
    {
        Dispatcher.Invoke(() =>
        {
            switch (action)
            {
                case HotkeyAction.AllInOneCapture:
                case HotkeyAction.RegionCapture:
                    CaptureRegionCommand(HotkeyProfileNames.ForAction(action));
                    break;
                case HotkeyAction.WindowCapture:
                    CaptureWindowCommand(HotkeyProfileNames.ForAction(action));
                    break;
                case HotkeyAction.LastRegionCapture:
                    CaptureLastRegionCommand(HotkeyProfileNames.ForAction(action));
                    break;
                case HotkeyAction.ToggleRecording:
                    ToggleRecordingCommand(HotkeyProfileNames.ForAction(action));
                    break;
                case HotkeyAction.ToggleReplay:
                    ToggleReplayCommand();
                    break;
                case HotkeyAction.SaveReplay:
                    SaveReplayCommand();
                    break;
                case HotkeyAction.OcrRegion:
                    OcrRegionCommand();
                    break;
                case HotkeyAction.ColorPicker:
                    PickColor();
                    break;
                case HotkeyAction.PixelRuler:
                    OpenPixelRuler();
                    break;
            }
        });
    }

    public async void ToggleReplayCommand() => await ToggleReplayAsync();

    public async void SaveReplayCommand() => await SaveReplayAsync();

    private async void ReplayState_Click(object sender, RoutedEventArgs e) => await ToggleReplayAsync();

    private async void SaveReplay_Click(object sender, RoutedEventArgs e) => await SaveReplayAsync();

    private async Task ToggleReplayAsync()
    {
        var status = _services.Replay.GetStatus();
        switch (status.State)
        {
            case ReplayBufferState.Armed:
                SetStatus(_services.Replay.Pause().Message);
                break;
            case ReplayBufferState.Paused:
                SetStatus(_services.Replay.Resume().Message);
                break;
            case ReplayBufferState.Saving:
                SetStatus("Replay is saving a signed receipt and will return to its previous state when complete.");
                break;
            case ReplayBufferState.Error:
                await ArmReplayAsync();
                break;
            default:
                await ArmReplayAsync();
                break;
        }
    }

    private async Task ArmReplayAsync()
    {
        if (!_services.Settings.Replay.ConsentGranted)
        {
            var consent = System.Windows.MessageBox.Show(
                "Replay continuously captures the configured screen, window, or region while armed and keeps a bounded local buffer. Unsaved segments are ephemeral and are not signed evidence. Continue and remember this choice?",
                "Enable Receipts Replay",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (consent != MessageBoxResult.Yes)
            {
                SetStatus("Replay remains off.");
                return;
            }

            _services.Settings.Replay.ConsentGranted = true;
            _services.SaveSettings();
        }

        SetStatus("Arming Replay…");
        var result = await _services.Replay.ArmAsync();
        SetStatus(result.Message);
        UpdateReplayUi(_services.Replay.GetStatus());
    }

    private async Task SaveReplayAsync()
    {
        var status = _services.Replay.GetStatus();
        if (status.State is not (ReplayBufferState.Armed or ReplayBufferState.Paused))
        {
            SetStatus($"Replay cannot be saved while it is {status.State}.");
            return;
        }

        var receiptId = Guid.NewGuid().ToString("N");
        var destination = Path.Combine(
            _services.Paths.ReceiptsRoot,
            $"receipt-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{receiptId[..8]}");
        SetStatus("Saving a signed replay receipt while the rolling buffer continues…");
        var result = await _services.Replay.SaveAsync(new ReplaySaveRequest(
            destination,
            _services.Settings.Replay.SaveDuration,
            receiptId));
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.PackagePath))
        {
            SetStatus(result.Message);
            return;
        }

        try
        {
            var verification = await _services.ReceiptIntegrity.VerifyPackageAsync(
                result.PackagePath,
                Path.Combine(_services.Paths.SecretsRoot, ReceiptDeviceKeyService.DefaultKeyFileName));
            var manifest = ReceiptCanonicalJson.Deserialize(
                await File.ReadAllBytesAsync(Path.Combine(result.PackagePath, ReceiptIntegrityService.ManifestFileName)));
            var firstTrack = manifest.Tracks.First();
            var item = new CaptureItem
            {
                Id = receiptId,
                Kind = CaptureKind.ReplayReceipt,
                CreatedAt = manifest.FinalizedAtUtc.ToLocalTime(),
                FilePath = result.PackagePath,
                ThumbnailPath = Path.Combine(result.PackagePath, "thumbnail.png"),
                Width = firstTrack.Bounds.Width,
                Height = firstTrack.Bounds.Height,
                Bytes = Directory.EnumerateFiles(result.PackagePath, "*", SearchOption.AllDirectories)
                    .Sum(path => new FileInfo(path).Length),
                IsPrivate = false,
                ReceiptId = receiptId,
                ArtifactRole = "original-replay-receipt",
                IsOriginal = true,
                SourceAvailable = true,
                IntegrityStatus = ReceiptVerificationPresentation.FormatStatus(verification.Status),
                Notes = "Original device-signed replay receipt. Receipts will not overwrite original segments or the signed manifest. Verification proves integrity since local signing; it does not independently attest device time, remote service state, operator identity, or legal authenticity."
            };
            await _services.WorkspaceStore.UpdateItemAsync(item);
            AddCaptureToLibrary(item);
            SetStatus($"{result.Message} {item.IntegrityStatus}. Buffer continued: {(result.BufferContinued ? "yes" : "no")}.");

            if (_services.Settings.Replay.EnableSceneIndexing || _services.Settings.Replay.EnableLocalOcrIndexing)
            {
                _ = AnalyzeSavedReplayAsync(item);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Replay segments were saved, but the receipt could not be indexed: {ex.Message}");
        }
    }

    private async Task AnalyzeSavedReplayAsync(CaptureItem item)
    {
        try
        {
            await _services.ReceiptAnalysis.AnalyzeAsync(
                item.FilePath,
                new ReceiptAnalysisOptions(
                    _services.Settings.Replay.EnableSceneIndexing,
                    _services.Settings.Replay.EnableLocalOcrIndexing,
                    _services.Settings.Replay.AnalysisSensitivity));
            await Dispatcher.InvokeAsync(() =>
                SetStatus(_services.Settings.Replay.EnableLocalOcrIndexing
                    ? $"Configured local analysis is ready for receipt {item.ReceiptId}. OCR findings remain unconfirmed until reviewed in Frame Explorer."
                    : $"Local scene indexing is ready for receipt {item.ReceiptId}; OCR comparison was disabled."));
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
                SetStatus($"Receipt saved intact; optional local analysis failed: {ex.Message}"));
        }
    }

    private void Replay_StatusChanged(object? sender, ReplayRecordingStatusChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            UpdateReplayUi(e.Status);
            SetStatus(e.Message);
        });
    }

    private void UpdateReplayUi(ReplayBufferStatus status)
    {
        if (ReplayStateButtonText is null)
        {
            return;
        }

        var isSystemSuspended = status.SystemSuspended &&
            status.State is ReplayBufferState.Armed or ReplayBufferState.Saving;
        ReplayStateButtonText.Text = isSystemSuspended
            ? "Replay suspended"
            : status.State switch
        {
            ReplayBufferState.Armed => "Replay armed",
            ReplayBufferState.Paused => "Replay paused",
            ReplayBufferState.Saving => "Replay saving",
            ReplayBufferState.Error => "Replay error",
            _ => "Replay off"
        };
        ReplayStateDot.Fill = isSystemSuspended
            ? System.Windows.Media.Brushes.Gold
            : status.State switch
        {
            ReplayBufferState.Armed => System.Windows.Media.Brushes.LimeGreen,
            ReplayBufferState.Paused => System.Windows.Media.Brushes.Gold,
            ReplayBufferState.Saving => System.Windows.Media.Brushes.DeepSkyBlue,
            ReplayBufferState.Error => System.Windows.Media.Brushes.OrangeRed,
            _ => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(82, 102, 107))
        };
        SaveReplayButton.IsEnabled = status.State is ReplayBufferState.Armed or ReplayBufferState.Paused;
        RefreshReplaySaveHint();
        var visibleState = isSystemSuspended ? "Suspended by Windows" : status.State.ToString();
        ReplayFooterText.Text = $"Replay: {visibleState} · {status.BufferedDuration:mm\\:ss} · {status.TotalBytes / 1024d / 1024d:0.#} MB";
        ReplayStateButton.ToolTip = isSystemSuspended
            ? "Replay capture is temporarily suspended for the locked, sleeping, or changing Windows session; buffered history remains available"
            : status.State switch
        {
            ReplayBufferState.Armed => "Pause Replay; finalized buffered segments remain available to save",
            ReplayBufferState.Paused => "Resume Replay",
            ReplayBufferState.Error => status.LastError ?? "Retry Replay",
            _ => "Arm the bounded local Replay buffer"
        };
        _services.Tray?.UpdateReplayStatus(status);
    }

    private void LoadCaptures()
    {
        _allCaptures = _services.WorkspaceStore.Load()
            .Where(item => !item.IsPrivate && (File.Exists(item.FilePath) || Directory.Exists(item.FilePath)))
            .ToList();
        ApplyFilter();
    }

    private void ApplyFilter(CaptureItem? preferred = null, bool refreshSummary = true)
    {
        _searchTimer.Stop();
        var query = SearchBox.Text.Trim();
        var next = CaptureLibrary.Filter(_allCaptures, _libraryFilter, query, _services.WorkspaceIndex);
        if (refreshSummary)
        {
            RefreshWorkspaceSummary();
        }

        if (!_captures.SequenceEqual(next))
        {
            var selected = CaptureList.SelectedItems.OfType<CaptureItem>().Select(item => item.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _rebuildingCaptureList = true;
            try
            {
                // One reset, instead of a collection change and layout pass for every result.
                _captures.ReplaceAll(next);
                if (preferred is not null && next.Contains(preferred))
                {
                    CaptureList.SelectedItem = preferred;
                }
                else
                {
                    foreach (var item in next.Where(item => selected.Contains(item.Id)))
                    {
                        CaptureList.SelectedItems.Add(item);
                    }
                }

                if (CaptureList.SelectedIndex < 0 && next.Count > 0)
                {
                    CaptureList.SelectedIndex = 0;
                }
            }
            finally
            {
                _rebuildingCaptureList = false;
            }
            if (CaptureList.SelectedItem is CaptureItem anchor)
            {
                CaptureList.ScrollIntoView(anchor);
            }
        }

        RefreshRecentLabel();
        RefreshSelection();
    }

    private void RefreshRecentLabel()
    {
        var filtered = !string.IsNullOrWhiteSpace(SearchBox.Text) || _libraryFilter != "All";
        RecentLabel.Text = filtered ? $"RESULTS  ·  {_captures.Count:N0}" : $"RECENT  ·  {_captures.Count:N0}";
    }

    /// <summary>
    /// Puts a new or replaced capture at the front of the library and selects it. Without an
    /// active search this is one insert, not a rebuild of the whole list, which keeps the UI
    /// thread free right after a capture.
    /// </summary>
    private void AddCaptureToLibrary(CaptureItem item)
    {
        var replaced = _allCaptures.RemoveAll(existing =>
            existing.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) ||
            existing.FilePath.Equals(item.FilePath, StringComparison.OrdinalIgnoreCase));
        _allCaptures.Insert(0, item);
        if (replaced > 0 || !string.IsNullOrWhiteSpace(SearchBox?.Text))
        {
            ApplyFilter(item);
            return;
        }

        if (CaptureLibrary.MatchesCategory(item, _libraryFilter))
        {
            _captures.Insert(0, item);
            CaptureList.SelectedItem = item;
            CaptureList.ScrollIntoView(item);
        }

        RefreshRecentLabel();
        RefreshWorkspaceSummary(refreshProviders: false);
    }

    private void RefreshEmptyState()
    {
        var hasItems = _captures.Count > 0;
        var filtered = !string.IsNullOrWhiteSpace(SearchBox.Text) || _libraryFilter != "All";
        var hasSelection = CaptureList.SelectedItem is CaptureItem;
        Filmstrip.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        SelectionPanel.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        EditToolsPanel.Visibility = EditorToolbarActions.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;
        if (hasSelection)
        {
            return;
        }

        var noMatches = !hasItems && filtered;
        EmptyTitle.Text = hasItems ? "Select a capture" : noMatches ? "No matching captures" : "Your library is empty";
        EmptyIcon.Text = noMatches ? "\uE721" : "\uE722";
        EmptyGuidance.Visibility = hasItems || noMatches ? Visibility.Collapsed : Visibility.Visible;
        EmptyDescription.Visibility = hasItems || noMatches ? Visibility.Visible : Visibility.Collapsed;
        EmptyDescription.Text = hasItems
            ? "Choose a thumbnail below to see a preview."
            : "Try a different search or show all captures.";
        ResetFiltersButton.Visibility = noMatches ? Visibility.Visible : Visibility.Collapsed;
        StartCaptureButton.Visibility = hasItems || noMatches ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshWorkspaceSummary(bool refreshProviders = true)
    {
        if (AllCountText is null || ScreenshotCountText is null || VideoCountText is null || FooterSummaryText is null)
        {
            return;
        }

        var videoCount = _allCaptures.Count(CaptureLibrary.IsVideo);
        var screenshotCount = _allCaptures.Count(CaptureLibrary.IsScreenshot);
        AllCountText.Text = _allCaptures.Count.ToString(CultureInfo.InvariantCulture);
        ScreenshotCountText.Text = screenshotCount.ToString(CultureInfo.InvariantCulture);
        VideoCountText.Text = videoCount.ToString(CultureInfo.InvariantCulture);

        var totalBytes = _allCaptures.Sum(item => Math.Max(0, item.Bytes));
        var totalLabel = totalBytes < 1024 * 1024
            ? $"{totalBytes / 1024d:0.#} KB"
            : $"{totalBytes / 1024d / 1024d:0.#} MB";
        var aiLabel = _services.Settings.AiEnabled ? "on" : "off";
        var privacy = SharingPrivacyPresenter.Build(_services.Settings);
        FooterSummaryText.Text = $"Stored locally · {(privacy.UnattendedTransfersEnabled ? "Unattended transfers enabled · " : string.Empty)}AI {aiLabel} · {_allCaptures.Count} captures ({totalLabel})";
        FooterSummaryText.ToolTip = privacy.Summary;
        TransferPrivacyText.Text = privacy.Summary;
        TransferPrivacyText.Foreground = (System.Windows.Media.Brush)FindResource(privacy.UnattendedTransfersEnabled ? "WarnBrush" : "WorkspaceSecondaryTextBrush");

        if (AiStateText is not null)
        {
            AiStateText.Text = _services.Settings.AiEnabled ? "On · consent required" : "Off";
        }

        // Provider readiness never changes because of a capture, so the capture path skips it.
        if (refreshProviders && ImgurStatusText is not null && S3StatusText is not null)
        {
            var providers = _services.ProviderDiagnostics.GetDiagnostics();
            ImgurStatusText.Text = ProviderStatusLabel(providers.FirstOrDefault(record => record.ProviderName == "Imgur"));
            S3StatusText.Text = ProviderStatusLabel(providers.FirstOrDefault(record => record.ProviderName == "S3-compatible"));
        }
    }

    private static string ProviderStatusLabel(ProviderDiagnosticRecord? record)
    {
        if (record is null)
        {
            return "unavailable";
        }

        return record.Status switch
        {
            "Ready" => "ready",
            "Blocked by policy" => "policy blocked",
            "Roadmap" => "unavailable",
            _ => "not set up"
        };
    }

    private Task<CaptureItem?> CaptureRegionAsync(string? hotkeyProfile = null) =>
        CaptureWithWorkspaceHiddenAsync(() => _services.Screenshots.CaptureRegionAsync(this), hotkeyProfile);

    /// <summary>
    /// Hides the workspace before a capture so Receipts never photographs itself, then brings it
    /// back (in the same minimized/normal state) unless the capture gallery is taking over.
    /// </summary>
    private async Task<CaptureItem?> CaptureWithWorkspaceHiddenAsync(
        Func<Task<CapturedBitmap?>> capture,
        string? hotkeyProfile)
    {
        var wasVisible = IsVisible;
        var wasMinimized = WindowState == WindowState.Minimized;
        CaptureItem? item = null;
        if (wasVisible)
        {
            Hide();
            if (!wasMinimized)
            {
                // Give the compositor a frame or two to take the window off screen.
                await Task.Delay(120);
            }
        }

        try
        {
            item = await CaptureAndStoreAsync(capture, hotkeyProfile);
            return item;
        }
        finally
        {
            if (wasVisible && ShouldRestoreWorkspaceAfterCapture(item))
            {
                if (wasMinimized)
                {
                    Show();
                    WindowState = WindowState.Minimized;
                }
                else
                {
                    ShowWorkspaceCommand();
                }
            }
        }
    }

    private async Task<CaptureItem?> CaptureActiveWindowAsync(string? hotkeyProfile = null)
    {
        var wasVisible = IsVisible;
        CaptureItem? item = null;
        if (wasVisible)
        {
            SetStatus("Hiding Receipts before active-window capture...");
            Hide();
            await Task.Delay(220);
        }

        try
        {
            item = await CaptureAndStoreAsync(
                async () => await _services.Screenshots.CaptureActiveWindowAsync(),
                hotkeyProfile);
            return item;
        }
        finally
        {
            if (wasVisible && ShouldRestoreWorkspaceAfterCapture(item))
            {
                ShowWorkspaceCommand();
            }
        }
    }

    private async Task<CaptureItem?> CaptureAndStoreAsync(
        Func<Task<CapturedBitmap?>> capture,
        string? hotkeyProfile = null)
    {
        SetStatus("Capturing...");
        await ClosePostCapturePopupsAsync();

        CaptureItem item;
        bool copiedToClipboard;
        try
        {
            using var captured = await capture();
            if (captured is null)
            {
                SetStatus("Capture canceled.");
                return null;
            }

            // The clipboard gets its own pixel copy before the save takes the bitmap to a worker
            // thread, so the image can be pasted without waiting for PNG encoding and indexing.
            var clipboardDib = _services.Settings.AutoCopyImageAfterCapture ? TryCreateClipboardDib(captured) : null;
            var save = _services.WorkspaceStore.SaveCaptureAsync(
                captured,
                _services.Settings.PrivateCaptureMode,
                hotkeyProfile);
            copiedToClipboard = clipboardDib is not null && await TrySetClipboardDibAsync(clipboardDib);
            item = await save;
        }
        catch (Exception ex)
        {
            ReportCaptureFailure(ex);
            return null;
        }

        if (!item.IsPrivate)
        {
            AddCaptureToLibrary(item);
        }

        await _services.Automation.ProcessCaptureCreatedAsync(item);
        if (!item.IsPrivate)
        {
            _services.OcrIndexWorker.Nudge();
        }

        var status = item.IsPrivate
            ? "Private screenshot saved outside the library."
            : $"Captured {item.Kind}: {item.FileName}";
        if (_services.Settings.AutoCopyImageAfterCapture && !copiedToClipboard)
        {
            status += " The clipboard was busy, so the image was not copied.";
        }

        SetStatus(status);
        RunPostCaptureAction(item, copiedToClipboard);
        return item;
    }

    /// <summary>
    /// Removes the previous capture's popups before the next capture, including before the
    /// region overlay freezes the screen, so they never end up in the image.
    /// </summary>
    private async Task ClosePostCapturePopupsAsync()
    {
        var closedAny = false;
        if (_captureGalleryWindow is not null)
        {
            _captureGalleryWindow.Close();
            closedAny = true;
        }

        foreach (var window in _captureTaskWindows.ToList())
        {
            window.Close();
            closedAny = true;
        }

        if (closedAny)
        {
            await Task.Delay(120);
        }
    }

    private static byte[]? TryCreateClipboardDib(CapturedBitmap captured)
    {
        try
        {
            return ClipboardImageData.CreateDib(captured.Bitmap);
        }
        catch (Exception ex)
        {
            StartupTrace.Write($"Capture clipboard image could not be prepared: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Best effort by design: the capture is still saved when the clipboard cannot be written,
    /// and this must never throw while the save is using the bitmap on another thread.
    /// </summary>
    private static async Task<bool> TrySetClipboardDibAsync(byte[] dib)
    {
        try
        {
            await ClipboardInterop.SetDibAsync(dib);
            return true;
        }
        catch (Exception ex)
        {
            if (!CaptureFeedbackPolicy.IsRecoverableClipboardCopyFailure(ex))
            {
                StartupTrace.Write($"Capture clipboard copy failed: {ex}");
            }

            return false;
        }
    }

    private void ReportCaptureFailure(Exception exception)
    {
        StartupTrace.Write($"Capture failed: {exception}");
        var message = $"Capture failed: {exception.Message}";
        SetStatus(message);
        if (CaptureFeedbackPolicy.ShouldShowTrayNotification(IsVisible, WindowState == WindowState.Minimized))
        {
            _services.Tray?.ShowCaptureNotification(message);
        }
    }

    private void CaptureRegion_Click(object sender, RoutedEventArgs e) => CaptureRegionCommand();
    private void PrimaryRegionCapture_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedComboTag(DelayModeBox, "None") == "ThreeSeconds")
        {
            CaptureDelayed_Click(sender, e);
            return;
        }

        CaptureRegionCommand();
    }
    private void ScreenAction_Click(object sender, RoutedEventArgs e) => RunSelectedScreenCapture();
    private void CaptureWindow_Click(object sender, RoutedEventArgs e) => CaptureWindowCommand();
    private async void CaptureScrollingWindow_Click(object sender, RoutedEventArgs e) => await CaptureScrollingWindowAsync();
    private async void CaptureHorizontalScrollingWindow_Click(object sender, RoutedEventArgs e) => await CaptureScrollingWindowAsync(ScrollingCaptureAxis.Horizontal);
    private void CaptureFullscreen_Click(object sender, RoutedEventArgs e) => CaptureFullscreenCommand();
    private void CaptureMonitor_Click(object sender, RoutedEventArgs e) => CaptureMonitorCommand();
    private void CapturePreset1280x720_Click(object sender, RoutedEventArgs e) => CaptureFixedRegionCommand(1280, 720);
    private void CapturePreset1920x1080_Click(object sender, RoutedEventArgs e) => CaptureFixedRegionCommand(1920, 1080);
    private void CaptureLastRegion_Click(object sender, RoutedEventArgs e) => CaptureLastRegionCommand();

    private async void CaptureDelayed_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("Delayed capture starts in 3 seconds...");
        await Task.Delay(TimeSpan.FromSeconds(3));
        CaptureRegionCommand();
    }

    private async Task<CaptureItem?> CaptureScrollingWindowAsync(ScrollingCaptureAxis axis = ScrollingCaptureAxis.Vertical)
    {
        var options = ScrollingCaptureProfiles.For(axis == ScrollingCaptureAxis.Horizontal ? "table" : "browser");
        options.Axis = axis;
        var wasVisible = IsVisible;
        CaptureItem? item = null;
        if (wasVisible)
        {
            Hide();
        }

        var axisText = axis == ScrollingCaptureAxis.Horizontal ? "horizontal scrolling" : "scrolling";
        SetStatus($"Focus the {axisText} target window. Capture starts in 2 seconds with the {options.Profile} profile. If the target does not move, capture overlapping frames and use image stitch with the same profile.");
        await Task.Delay(TimeSpan.FromSeconds(2));

        try
        {
            item = await CaptureAndStoreAsync(async () => await _services.Screenshots.CaptureScrollingActiveWindowAsync(options));
            return item;
        }
        finally
        {
            if (wasVisible && ShouldRestoreWorkspaceAfterCapture(item))
            {
                ShowWorkspaceCommand();
            }
        }
    }

    private void Recording_Click(object sender, RoutedEventArgs e) => ToggleRecordingCommand();

    private async void VideoAction_Click(object sender, RoutedEventArgs e) => await RunSelectedVideoCaptureAsync();

    private void PauseRecording_Click(object sender, RoutedEventArgs e) => ToggleRecordingPauseCommand();

    private async void RecordMp4_Click(object sender, RoutedEventArgs e) => await RecordShortMp4Async(RecordingCaptureTarget.ActiveMonitor());

    private async void RecordAllMonitorsMp4_Click(object sender, RoutedEventArgs e) => await RecordShortMp4Async(RecordingCaptureTarget.AllMonitors());

    private void RunSelectedScreenCapture()
    {
        switch (SelectedComboTag(ScreenCaptureTypeBox, "Region"))
        {
            case "ActiveWindow":
                CaptureWindowCommand();
                break;
            case "ScrollingWindow":
                _ = CaptureScrollingWindowAsync();
                break;
            case "HorizontalScrolling":
                _ = CaptureScrollingWindowAsync(ScrollingCaptureAxis.Horizontal);
                break;
            case "Fullscreen":
                CaptureFullscreenCommand();
                break;
            case "AllMonitors":
                CaptureAllMonitorsCommand();
                break;
            case "ActiveMonitor":
                CaptureMonitorCommand();
                break;
            case "LastRegion":
                CaptureLastRegionCommand();
                break;
            case "DelayedRegion":
                CaptureDelayed_Click(this, new RoutedEventArgs());
                break;
            case "Preset1280":
                CaptureFixedRegionCommand(1280, 720);
                break;
            case "Preset1920":
                CaptureFixedRegionCommand(1920, 1080);
                break;
            default:
                CaptureRegionCommand();
                break;
        }
    }

    private async Task RunSelectedVideoCaptureAsync()
    {
        var mode = SelectedComboTag(VideoCaptureTypeBox, "GifMonitor");
        var target = await ResolveVideoTargetAsync(mode);
        if (target is null)
        {
            SetStatus("Video target selection canceled.");
            return;
        }

        if (mode.StartsWith("Mp4", StringComparison.OrdinalIgnoreCase))
        {
            await RecordShortMp4Async(target);
            return;
        }

        await ToggleRecordingAsync(target);
    }

    private async Task<RecordingCaptureTarget?> ResolveVideoTargetAsync(string mode)
    {
        return mode switch
        {
            "GifRegion" or "Mp4Region" => await SelectRecordingRegionTargetAsync(),
            "GifWindow" or "Mp4Window" => RecordingCaptureTarget.ActiveWindow(),
            "GifAllMonitors" or "Mp4AllMonitors" => RecordingCaptureTarget.AllMonitors(),
            _ => RecordingCaptureTarget.ActiveMonitor()
        };
    }

    private async Task<RecordingCaptureTarget?> SelectRecordingRegionTargetAsync()
    {
        var wasVisible = IsVisible;
        if (wasVisible)
        {
            Hide();
            await Task.Delay(120);
        }

        try
        {
            var bounds = await _services.Screenshots.SelectRegionBoundsAsync(this);
            return bounds is null ? null : RecordingCaptureTarget.Region(bounds);
        }
        finally
        {
            if (wasVisible)
            {
                ShowWorkspaceCommand();
            }
        }
    }

    private static string SelectedComboTag(System.Windows.Controls.ComboBox comboBox, string fallback)
    {
        return (comboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;
    }

    private void ApplyRecordingProfile_Click(object sender, RoutedEventArgs e)
    {
        if (RecordingProfileBox.SelectedItem is not ComboBoxItem { Tag: RecordingWorkflowProfile profile })
        {
            SetStatus("Select a recording profile first.");
            return;
        }

        _services.Settings.Recording = CloneRecordingSettings(profile.Settings);
        LoadRecordingControls();
        _services.SaveSettings();
        SetStatus($"Recording profile applied: {profile.Name}");
    }

    private void RecordingControl_Changed(object sender, RoutedEventArgs e)
    {
        if (!_recordingControlsReady)
        {
            return;
        }

        ReadRecordingSettingsFromControls();
        ValidateRecordingInputs();
        if (sender == RecordingWebcamBox && RecordingWebcamBox.IsChecked != true)
        {
            StopWebcamPreview("Preview stopped.");
        }
    }

    private void ToggleWebcamPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_webcamPreviewCts is not null)
        {
            StopWebcamPreview("Preview stopped.");
            return;
        }

        StartWebcamPreview();
    }

    private void StartWebcamPreview()
    {
        var settings = ReadRecordingSettingsFromControls();
        if (RecordingWebcamBox.IsChecked != true)
        {
            RecordingWebcamBox.IsChecked = true;
            settings.EnableWebcamOverlay = true;
            _services.SaveSettings();
        }

        var cts = new CancellationTokenSource();
        _webcamPreviewCts = cts;
        WebcamPreviewButton.Content = "Stop preview";
        WebcamPreviewStatusText.Text = "Starting camera preview...";
        WebcamPreviewImage.Source = null;
        SetStatus("Starting camera preview...");
        _webcamPreviewTask = RunWebcamPreviewAsync(cts, settings.WebcamDeviceId);
    }

    private void StopWebcamPreview(string? message = null)
    {
        var cts = _webcamPreviewCts;
        _webcamPreviewCts = null;
        if (cts is not null && !cts.IsCancellationRequested)
        {
            cts.Cancel();
        }

        if (WebcamPreviewButton is not null)
        {
            WebcamPreviewButton.Content = "Start preview";
        }

        if (WebcamPreviewImage is not null)
        {
            WebcamPreviewImage.Source = null;
        }

        if (!string.IsNullOrWhiteSpace(message) && WebcamPreviewStatusText is not null)
        {
            WebcamPreviewStatusText.Text = message;
            SetStatus(message);
        }
    }

    private async Task RunWebcamPreviewAsync(CancellationTokenSource owner, string deviceId)
    {
        var frameCount = 0;
        try
        {
            while (!owner.IsCancellationRequested)
            {
                using var result = await _services.CameraOverlay.CaptureFrameAsync(deviceId, owner.Token);
                if (result.Succeeded && result.Frame is not null)
                {
                    frameCount++;
                    var source = ImageInterop.ToBitmapSource(result.Frame);
                    var device = result.Device?.DisplayName ?? "selected camera";
                    await Dispatcher.InvokeAsync(() =>
                    {
                        var status = $"Previewing {device}; frame {frameCount}.";
                        WebcamPreviewImage.Source = source;
                        WebcamPreviewStatusText.Text = status;
                        SetStatus(status);
                    });
                    await Task.Delay(TimeSpan.FromMilliseconds(750), owner.Token);
                    continue;
                }

                var message = string.IsNullOrWhiteSpace(result.Message)
                    ? "Camera preview unavailable."
                    : result.Message;
                await Dispatcher.InvokeAsync(() =>
                {
                    WebcamPreviewStatusText.Text = message;
                    WebcamPreviewImage.Source = null;
                    SetStatus(message);
                });
                await Task.Delay(TimeSpan.FromSeconds(2), owner.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Stop requested by the user, tray hide, or app shutdown.
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                var status = $"Camera preview failed: {ex.GetType().Name}: {ex.Message}";
                WebcamPreviewStatusText.Text = status;
                WebcamPreviewImage.Source = null;
                SetStatus(status);
            });
        }
        finally
        {
            var ownsCurrent = ReferenceEquals(_webcamPreviewCts, owner);
            if (ownsCurrent)
            {
                _webcamPreviewCts = null;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (ownsCurrent)
                {
                    WebcamPreviewButton.Content = "Start preview";
                }

                if (owner.IsCancellationRequested && ownsCurrent)
                {
                    WebcamPreviewStatusText.Text = "Preview stopped.";
                    WebcamPreviewImage.Source = null;
                }
            });
            owner.Dispose();
        }
    }

    private async Task RecordShortMp4Async(RecordingCaptureTarget target)
    {
        if (_recordingMp4 || _savingGif || _services.Recording.IsRecording)
        {
            SetStatus(_recordingMp4 ? "An MP4 is already in progress." : "Finish the GIF before recording an MP4.");
            return;
        }

        var recordingSettings = ReadRecordingSettingsFromControls();
        _services.SaveSettings();

        _recordingMp4 = true;
        RefreshRecordingCommands();
        var wasVisible = IsVisible;
        if (wasVisible)
        {
            Hide();
        }

        try
        {
            if (recordingSettings.ShowCountdown)
            {
                SetStatus($"MP4 recording for {target.DisplayName} starts in 1 second...");
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
            else
            {
                SetStatus($"MP4 recording for {target.DisplayName} started...");
            }

            var result = await _services.Recording.RecordMp4Async(
                TimeSpan.FromSeconds(5),
                null,
                recordingSettings,
                target,
                addToWorkspace: true);

            if (result.Item is not null)
            {
                AddCaptureToLibrary(result.Item);
                await _services.Automation.ProcessRecordingCompletedAsync(result.Item);
            }

            SetStatus(result.Message);
            RefreshRecordingSetupText();
            if (!result.Succeeded)
            {
                System.Windows.MessageBox.Show(result.Message, "Receipts MP4 recording", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            _recordingMp4 = false;
            RefreshRecordingCommands();
            if (wasVisible)
            {
                ShowWorkspaceCommand();
            }
        }
    }

    private void LoadRecordingControls()
    {
        _recordingControlsReady = false;
        var settings = _services.Settings.Recording ??= new RecordingSettings();
        PopulateRecordingProfiles();
        SelectComboBoxItem(RecordingQualityBox, RecordingSettingsNormalizer.NormalizeQualityProfile(settings.QualityProfile));
        RecordingFpsBox.Text = settings.FramesPerSecond.ToString(CultureInfo.InvariantCulture);
        RecordingSizeBox.Text = settings.TargetWidth > 0 || settings.TargetHeight > 0
            ? $"{(settings.TargetWidth > 0 ? settings.TargetWidth.ToString(CultureInfo.InvariantCulture) : "auto")}x{(settings.TargetHeight > 0 ? settings.TargetHeight.ToString(CultureInfo.InvariantCulture) : "auto")}"
            : string.Empty;
        RecordingBitrateBox.Text = settings.BitrateKbps > 0
            ? $"{settings.BitrateKbps.ToString(CultureInfo.InvariantCulture)}k"
            : string.Empty;
        RecordingMicBox.IsChecked = settings.IncludeMicrophone;
        RecordingSystemAudioBox.IsChecked = settings.IncludeSystemAudio;
        RecordingWebcamBox.IsChecked = settings.EnableWebcamOverlay;
        RecordingCountdownBox.IsChecked = settings.ShowCountdown;
        RecordingBorderBox.IsChecked = settings.ShowRecordingBorder;
        RecordingTimerBox.IsChecked = settings.ShowRecordingTimer;
        RecordingKeystrokeBox.IsChecked = settings.ShowKeystrokeOverlay;
        _recordingControlsReady = true;
        RefreshRecordingSetupText();
        ValidateRecordingInputs();
    }

    private RecordingSettings ReadRecordingSettingsFromControls()
    {
        var settings = _services.Settings.Recording ??= new RecordingSettings();
        settings.QualityProfile = (RecordingQualityBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Balanced";
        settings.FramesPerSecond = int.TryParse(RecordingFpsBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fps)
            ? fps
            : settings.FramesPerSecond;
        var (width, height) = ParseRecordingSize(RecordingSizeBox.Text);
        settings.TargetWidth = width;
        settings.TargetHeight = height;
        settings.BitrateKbps = ParseRecordingBitrateKbps(RecordingBitrateBox.Text);
        settings.UseVariableBitrate = settings.BitrateKbps <= 0;
        settings.IncludeMicrophone = RecordingMicBox.IsChecked == true;
        settings.IncludeSystemAudio = RecordingSystemAudioBox.IsChecked == true;
        settings.EnableWebcamOverlay = RecordingWebcamBox.IsChecked == true;
        settings.ShowCountdown = RecordingCountdownBox.IsChecked != false;
        settings.ShowRecordingBorder = RecordingBorderBox.IsChecked == true;
        settings.ShowRecordingTimer = RecordingTimerBox.IsChecked == true;
        settings.ShowKeystrokeOverlay = RecordingKeystrokeBox.IsChecked == true;
        RefreshRecordingSetupText();
        return settings;
    }

    private void RefreshRecordingCommands()
    {
        var active = _services.Recording.IsRecording;
        var paused = _services.Recording.IsPaused;
        var busy = _savingGif || _recordingMp4;
        VideoCaptureButton.IsEnabled = !active && !busy;
        GifCaptureButton.IsEnabled = !busy;
        GifCaptureButton.Content = _savingGif ? "Saving…" : active ? "Stop GIF" : "GIF";
        var action = active ? "Stop and save GIF" : "Start GIF recording";
        GifCaptureButton.ToolTip = action + DescribeHotkey(HotkeyAction.ToggleRecording);
        AutomationProperties.SetName(GifCaptureButton, _savingGif ? "Saving GIF" : action);
        _services.Tray?.UpdateRecordingStatus(active, paused, busy);
    }

    private void RefreshRecordingSetupText()
    {
        RefreshRecordingCommands();
        if (RecordingSetupText is null)
        {
            return;
        }

        var enginePlan = BuildCurrentRecordingEnginePlan(out var capabilities);
        var confidence = enginePlan is not null && capabilities is not null
            ? RecordingConfidenceService.BuildEngineReport(_services.Settings.Recording, capabilities, enginePlan)
            : null;
        var snapshot = RecordingPanelPresenter.Build(
            _services.Settings.Recording,
            enginePlan,
            _services.Recording.IsRecording,
            _services.Recording.IsPaused,
            _services.Settings.RecordingProfiles.Count(profile => !string.IsNullOrWhiteSpace(profile.Name)),
            confidence: confidence);
        RecordingSetupText.Text = snapshot.ToStatusText();
    }

    private void PopulateRecordingProfiles()
    {
        RecordingProfileBox.Items.Clear();
        foreach (var profile in _services.Settings.RecordingProfiles
                     .Where(profile => !string.IsNullOrWhiteSpace(profile.Name))
                     .OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase))
        {
            RecordingProfileBox.Items.Add(new ComboBoxItem
            {
                Content = profile.Name,
                Tag = profile
            });
        }

        RecordingProfileBox.SelectedIndex = RecordingProfileBox.Items.Count > 0 ? 0 : -1;
    }

    private RecordingEnginePlan? BuildCurrentRecordingEnginePlan(out RecordingCapabilitySnapshot? capabilities)
    {
        capabilities = null;
        try
        {
            capabilities = RecordingCapabilityProbe.Probe();
            return RecordingEnginePlanner.BuildPlan(
                _services.Settings.Recording,
                capabilities,
                productionEngineImplemented: NativeMediaFoundationMp4Encoder.ProductionEngineImplemented,
                productionFrameCaptureImplemented: true,
                productionAudioMixingImplemented: NativeMediaFoundationMp4Encoder.ProductionAudioMixingImplemented,
                productionWebcamCompositorImplemented: NativeMediaFoundationMp4Encoder.ProductionWebcamCompositorImplemented);
        }
        catch
        {
            capabilities = null;
            return null;
        }
    }

    private static void SelectComboBoxItem(System.Windows.Controls.ComboBox comboBox, string value)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if ((item.Content?.ToString() ?? string.Empty).Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }

        comboBox.SelectedIndex = comboBox.Items.Count > 0 ? 0 : -1;
    }

    private static (int Width, int Height) ParseRecordingSize(string text)
    {
        text = text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return (0, 0);
        }

        var parts = text.Split('x', 'X');
        if (parts.Length != 2)
        {
            return (0, 0);
        }

        var width = ParseAutoDimension(parts[0]);
        var height = ParseAutoDimension(parts[1]);
        return (width, height);
    }

    private static int ParseAutoDimension(string text)
    {
        text = text.Trim();
        if (text.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : 0;
    }

    private static int ParseRecordingBitrateKbps(string text)
    {
        text = text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var multiplier = 1d;
        if (text.EndsWith("mbps", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1_000d;
            text = text[..^4];
        }
        else if (text.EndsWith('m') || text.EndsWith('M'))
        {
            multiplier = 1_000d;
            text = text[..^1];
        }
        else if (text.EndsWith("kbps", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^4];
        }
        else if (text.EndsWith('k') || text.EndsWith('K'))
        {
            text = text[..^1];
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? (int)Math.Round(parsed * multiplier)
            : 0;
    }

    private static RecordingSettings CloneRecordingSettings(RecordingSettings source)
    {
        return new RecordingSettings
        {
            PreferProductionCaptureEngine = source.PreferProductionCaptureEngine,
            PreferHevcEncoding = source.PreferHevcEncoding,
            QualityProfile = source.QualityProfile,
            FramesPerSecond = source.FramesPerSecond,
            TargetWidth = source.TargetWidth,
            TargetHeight = source.TargetHeight,
            BitrateKbps = source.BitrateKbps,
            UseVariableBitrate = source.UseVariableBitrate,
            IncludeMicrophone = source.IncludeMicrophone,
            IncludeSystemAudio = source.IncludeSystemAudio,
            MicrophoneDeviceId = source.MicrophoneDeviceId,
            SystemAudioDeviceId = source.SystemAudioDeviceId,
            MicrophoneGain = source.MicrophoneGain,
            SystemAudioGain = source.SystemAudioGain,
            NoiseGateThresholdDb = source.NoiseGateThresholdDb,
            MicrophoneMuted = source.MicrophoneMuted,
            SystemAudioMuted = source.SystemAudioMuted,
            EnableWebcamOverlay = source.EnableWebcamOverlay,
            WebcamDeviceId = source.WebcamDeviceId,
            WebcamOverlayPosition = source.WebcamOverlayPosition,
            WebcamOverlayShape = source.WebcamOverlayShape,
            MirrorWebcam = source.MirrorWebcam,
            ShowCountdown = source.ShowCountdown,
            ShowRecordingBorder = source.ShowRecordingBorder,
            ShowRecordingTimer = source.ShowRecordingTimer,
            ShowKeystrokeOverlay = source.ShowKeystrokeOverlay,
            RecordingTimerPosition = source.RecordingTimerPosition,
            KeystrokeOverlayPosition = source.KeystrokeOverlayPosition,
            RecordingOverlayBadgeFontSize = source.RecordingOverlayBadgeFontSize,
            RecordingOverlayStyle = source.RecordingOverlayStyle
        };
    }

    private async void StepRecorder_Click(object sender, RoutedEventArgs e) => await ToggleStepRecorderAsync();

    private async Task ToggleStepRecorderAsync()
    {
        if (!_services.StepRecorder.IsRecording)
        {
            try
            {
                _services.StepRecorder.Start();
                SetStatus("Step recorder armed. Click through the target workflow, then press this button again to export.");
            }
            catch (Exception ex)
            {
                SetStatus($"Step recorder failed to start: {ex.Message}");
                System.Windows.MessageBox.Show(ex.Message, "Receipts step recorder", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            return;
        }

        SetStatus("Stopping step recorder and exporting guide...");
        var result = await _services.StepRecorder.StopAndExportAsync();
        if (!result.Succeeded)
        {
            SetStatus(result.Message);
            System.Windows.MessageBox.Show(result.Message, "Receipts step recorder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var outputs = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.MarkdownPath))
        {
            outputs.Add(result.MarkdownPath);
        }

        if (!string.IsNullOrWhiteSpace(result.HtmlPath))
        {
            outputs.Add(result.HtmlPath);
        }

        if (outputs.Count > 0)
        {
            ClipboardInterop.SetFileDropList(outputs);
        }

        SetStatus($"{result.Message} Document files copied to clipboard.");
    }
    private async void RunOcr_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        await RecognizeAndStoreOcrAsync(item, copyText: true);
    }

    private async void RedactOcrSecrets_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(item.OcrText) || item.OcrWords.Count == 0 || item.OcrWords.Any(word => word.Length == 0))
        {
            var recognized = await RecognizeAndStoreOcrAsync(item, copyText: false);
            if (!recognized)
            {
                return;
            }
        }

        SetStatus("Creating flattened OCR redaction copy...");
        var result = await _services.VisualRedactions.RedactSensitiveOcrAsync(item);
        if (!result.Succeeded)
        {
            SetStatus(result.Message);
            System.Windows.MessageBox.Show(result.Message, "Receipts OCR redaction", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (result.Item is not null)
        {
            AddCaptureToLibrary(result.Item);
            await _services.Automation.ProcessCaptureEditedAsync(result.Item);
        }

        SetStatus(result.Message);
    }

    /// <summary>
    /// Clipboard-only text grab: nothing is added to the library, so the temp frame written for
    /// the file-based OCR engine is deleted no matter how recognition ends. Failures surface on
    /// the status line and balloon only — this fires while other apps own the foreground, so a
    /// modal error box would steal focus from whatever the user is reading.
    /// </summary>
    private async void OcrRegionCommand()
    {
        var wasVisible = IsVisible;
        var hadGallery = _captureGalleryWindow is not null;
        _captureGalleryWindow?.Close();
        if (wasVisible)
        {
            Hide();
        }
        if (wasVisible || hadGallery)
        {
            await Task.Delay(120);
        }

        string? tempPath = null;
        try
        {
            using var captured = await _services.Screenshots.CaptureRegionAsync(this);
            if (captured is null)
            {
                SetStatus("Text grab canceled.");
                return;
            }

            tempPath = Path.Combine(_services.Paths.TempRoot, $"text-grab-{Guid.NewGuid():N}.png");
            Directory.CreateDirectory(_services.Paths.TempRoot);
            captured.Bitmap.Save(tempPath, System.Drawing.Imaging.ImageFormat.Png);
            var payload = TextGrabPresenter.Compose(await _services.Ocr.RecognizeFileAsync(tempPath));
            if (payload.HasText)
            {
                ClipboardInterop.SetText(payload.ClipboardText);
            }

            SetStatus(payload.StatusMessage);
            if (!wasVisible)
            {
                _services.Tray?.ShowCaptureNotification(payload.StatusMessage);
            }
        }
        catch (Exception ex) when (CaptureFeedbackPolicy.IsRecoverableClipboardCopyFailure(ex))
        {
            // A busy clipboard or unreadable temp frame must never escalate to the global
            // error box this method exists to avoid — quiet feedback only.
            var message = $"Text grab failed: {ex.Message}";
            SetStatus(message);
            if (!wasVisible)
            {
                _services.Tray?.ShowCaptureNotification(message);
            }
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Temp cleanup is best-effort; the folder is purged on shutdown anyway.
                }
            }

            if (wasVisible)
            {
                ShowWorkspaceCommand();
            }
        }
    }

    private void OpenEditor_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        OpenEditorForItem(item);
    }

    private void OpenEditorForItem(CaptureItem item, AnnotationMode? initialTool = null)
    {
        if (item.Kind == CaptureKind.ReplayReceipt)
        {
            OpenFrameExplorer(item);
            return;
        }

        if (!File.Exists(item.FilePath) || !IsImageFile(item.FilePath))
        {
            SetStatus("The editor requires a local image file. Use Frame Explorer to extract a replay frame first.");
            return;
        }

        var editor = new EditorWindow(item, _services);
        if (initialTool is { } tool)
        {
            editor.SelectTool(tool);
        }
        editor.CaptureSaved += async (_, saved) =>
        {
            AddCaptureToLibrary(saved);
            SetStatus($"Edited copy saved: {saved.FileName}");
            await _services.Automation.ProcessCaptureEditedAsync(saved);
        };
        editor.Owner = this;
        editor.Show();
    }

    private void OpenEditorTool_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        if (sender is System.Windows.Controls.Button { Tag: string tag } && Enum.TryParse<AnnotationMode>(tag, out var tool))
        {
            OpenEditorForItem(item, tool);
        }
    }

    private void CaptureTask_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        ShowCaptureTaskWindow(item);
    }

    private async void ImportClipboard_Click(object sender, RoutedEventArgs e)
    {
        await ImportClipboardAsync();
    }

    private async void CombineSelected_Click(object sender, RoutedEventArgs e)
    {
        var selectedIds = CaptureList.SelectedItems
            .OfType<CaptureItem>()
            .Select(item => item.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var selectedImages = _captures
            .Where(item => selectedIds.Contains(item.Id) && IsImageFile(item.FilePath))
            .ToList();

        if (selectedImages.Count < 2)
        {
            SetStatus("Select at least two image captures to combine.");
            return;
        }

        SetStatus("Combining selected image captures...");
        var result = await _services.ImageLayouts.CombineAsync(
            selectedImages.Select(item => item.FilePath).ToList(),
            orientation: "vertical",
            addToWorkspace: true);

        HandleImageLayoutResult(result);
    }

    private void PinCapture_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        var pinned = new PinnedCaptureWindow(item)
        {
            Owner = this
        };
        pinned.Show();
        SetStatus($"Pinned capture: {item.FileName}");
    }

    private async void CopyImage_Click(object sender, RoutedEventArgs e)
    {
        await ShareSelectedAsync(ShareDestination.ClipboardImage);
    }

    private void SaveCopy_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        var extension = Path.GetExtension(item.FilePath);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = Path.GetFileNameWithoutExtension(item.FileName),
            DefaultExt = extension,
            AddExtension = true,
            Filter = string.IsNullOrWhiteSpace(extension)
                ? "All files (*.*)|*.*"
                : $"{extension.TrimStart('.').ToUpperInvariant()} file (*{extension})|*{extension}|All files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) != true)
        {
            SetStatus("Save copy canceled.");
            return;
        }

        try
        {
            File.Copy(item.FilePath, dialog.FileName, overwrite: true);
            SetStatus($"Saved a copy to {dialog.FileName}");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not save a copy: {ex.Message}");
        }
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = CaptureList.SelectedItems.OfType<CaptureItem>().ToList();
        if (selected.Count > 1)
        {
            await DeleteLocalCapturesWithConfirmationAsync(selected);
            return;
        }

        var item = SelectedCapture();
        if (item is not null)
        {
            await DeleteLocalCaptureWithConfirmationAsync(item);
        }
    }

    private void CaptureList_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Delete && DeleteCaptureButton.IsEnabled && CaptureList.SelectedItems.Count > 0)
        {
            e.Handled = true;
            DeleteSelected_Click(sender, e);
        }
    }

    private void OpenReceipt_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        OpenFrameExplorer(item);
    }

    private void OpenFrameExplorer(CaptureItem item)
    {
        if (item.Kind != CaptureKind.ReplayReceipt || !Directory.Exists(item.FilePath))
        {
            SetStatus("Select a replay receipt package first.");
            return;
        }

        var window = new FrameExplorerWindow(_services, item)
        {
            Owner = this
        };
        window.Show();
        SetStatus($"Opened Frame Explorer for receipt {item.ReceiptId ?? item.Id}.");
    }

    private async void CopyFile_Click(object sender, RoutedEventArgs e)
    {
        await ShareSelectedAsync(ShareDestination.ClipboardFile);
    }

    private async void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        await ShareSelectedAsync(ShareDestination.ClipboardPath);
    }

    private async void CopyMarkdown_Click(object sender, RoutedEventArgs e)
    {
        await ShareSelectedAsync(ShareDestination.MarkdownImageLink);
    }

    private void ShowInExplorer_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        Process.Start("explorer.exe", $"/select,\"{item.FilePath}\"");
    }

    private async void QuickShare_Click(object sender, RoutedEventArgs e)
    {
        await ShareSelectedAsync(_services.Sharing.ResolveDefaultDestination());
    }

    private void ShareHistory_Click(object sender, RoutedEventArgs e)
    {
        // Modeless so the operator can review share history while continuing to work in
        // the main window (e.g. copy a URL and reuse it elsewhere).
        if (_shareHistoryWindow is not null)
        {
            _shareHistoryWindow.Activate();
            return;
        }

        var window = new ShareHistoryWindow(_services)
        {
            Owner = this
        };
        _shareHistoryWindow = window;
        window.Closed += (_, _) =>
        {
            _shareHistoryWindow = null;
            if (window.QueueChanged)
            {
                _ = RefreshUploadQueueAsync();
                RefreshDiagnostics();
            }

            SetStatus("Share history closed.");
        };
        window.Show();
        SetStatus("Share history opened.");
    }

    private async void ExportBugReport_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        await ExportBugReportForItemAsync(item);
    }

    private async Task ExportBugReportForItemAsync(CaptureItem item)
    {
        SetStatus("Exporting bug report...");
        try
        {
            var result = await _services.BugReports.ExportAsync(item);
            if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Path))
            {
                SetStatus(result.Message);
                System.Windows.MessageBox.Show(result.Message, "Receipts bug report", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ClipboardInterop.SetFileDropList([result.Path]);
            SetStatus($"Bug report copied to clipboard: {result.Path}");
        }
        catch (Exception ex)
        {
            SetStatus($"Bug report export failed: {ex.Message}");
            System.Windows.MessageBox.Show(ex.Message, "Receipts bug report", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void AiExplain_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        await AiExplainItemAsync(item);
    }

    private async Task AiExplainItemAsync(CaptureItem item)
    {
        if (!_services.Settings.AiEnabled)
        {
            SetStatus("AI is disabled. Enable Gemini in Settings first.");
            return;
        }

        if (!IsImageFile(item.FilePath))
        {
            SetStatus("AI explain currently supports image captures only.");
            return;
        }

        if (IsAiDenied(item))
        {
            SetStatus($"AI blocked by denylist for source app: {item.SourceApp}");
            return;
        }

        if (_services.Settings.ConfirmBeforeAiRequest)
        {
            var confirm = System.Windows.MessageBox.Show(
                "This sends the selected image to Gemini for explanation. Continue?",
                "Confirm Gemini analysis",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                SetStatus("Gemini analysis canceled.");
                return;
            }
        }

        const string prompt = "Explain this screenshot for a bug report or support note. Summarize the visible UI, likely user action, important text, and any visible risk or sensitive data. Do not invent hidden context.";
        SetStatus("Sending screenshot to Gemini for explanation...");
        var model = _services.Settings.GeminiDefaultModelId;
        var result = await _services.Gemini.AnalyzeImageAsync(
            item.FilePath,
            prompt,
            model,
            CancellationToken.None);

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Text))
        {
            await _services.AiHistory.RecordAsync(
                AiActionKind.ImageAnalysis,
                item,
                model,
                prompt,
                succeeded: false,
                result.Message);
            SetStatus(result.Message);
            System.Windows.MessageBox.Show(result.Message, "Receipts AI explain", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var redacted = SensitiveTextDetector.Scan(result.Text).RedactedText.Trim();
        await _services.AiHistory.RecordAsync(
            AiActionKind.ImageAnalysis,
            item,
            model,
            prompt,
            succeeded: true,
            result.Message,
            textOutput: redacted);
        item.Notes = MergePrefixedNote(
            item.Notes,
            AiAnalysisNotePrefix,
            $"{AiAnalysisNotePrefix} {DateTimeOffset.Now.LocalDateTime:g}{Environment.NewLine}{redacted}");
        var saved = !item.IsPrivate && await SaveExistingCaptureAsync(item);
        ClipboardInterop.SetText(redacted);
        SetStatus(saved
            ? "Gemini explanation saved to notes and copied to clipboard."
            : "Gemini explanation copied to clipboard. No library entry was saved.");
        await _services.Automation.ProcessAiActionCompletedAsync(item);
    }

    private void AiHistory_Click(object sender, RoutedEventArgs e)
    {
        // Modeless: AI history is a review-while-working surface (copy a prompt to reuse).
        if (_aiHistoryWindow is not null)
        {
            _aiHistoryWindow.Activate();
            return;
        }

        var window = new AiHistoryWindow(_services)
        {
            Owner = this
        };
        _aiHistoryWindow = window;
        window.Closed += (_, _) =>
        {
            _aiHistoryWindow = null;
            SetStatus("AI review history closed.");
        };
        window.Show();
        SetStatus("AI review history opened.");
    }

    // ---- Command palette (Ctrl+K) --------------------------------------------------
    // Most tools live inside collapsed expanders; the palette makes every action
    // reachable by name from the keyboard without hunting through the rail.
    public static readonly System.Windows.Input.RoutedUICommand OpenCommandPaletteCommand =
        new("Open command palette", "OpenCommandPalette", typeof(MainWindow));

    private sealed record CommandPaletteEntry(string Name, string Group, Action Invoke)
    {
        public string Display => $"{Name}  ·  {Group}";
    }

    private List<CommandPaletteEntry>? _commandPaletteEntries;

    private List<CommandPaletteEntry> CommandPaletteEntries => _commandPaletteEntries ??= BuildCommandPaletteEntries();

    private List<CommandPaletteEntry> BuildCommandPaletteEntries()
    {
        var empty = new RoutedEventArgs();
        CommandPaletteEntry E(string name, string group, Action invoke) => new(name, group, invoke);
        return new List<CommandPaletteEntry>
        {
            E("Capture region", "Capture", () => CaptureRegion_Click(this, empty)),
            E("Capture active window", "Capture", () => CaptureWindow_Click(this, empty)),
            E("Capture scrolling window", "Capture", () => CaptureScrollingWindow_Click(this, empty)),
            E("Capture horizontal scrolling window", "Capture", () => CaptureHorizontalScrollingWindow_Click(this, empty)),
            E("Capture full screen (all monitors)", "Capture", () => CaptureFullscreen_Click(this, empty)),
            E("Capture active monitor", "Capture", () => CaptureMonitor_Click(this, empty)),
            E("Capture last region", "Capture", () => CaptureLastRegion_Click(this, empty)),
            E("Capture delayed region", "Capture", () => CaptureDelayed_Click(this, empty)),
            E("Import from clipboard", "Capture", () => ImportClipboard_Click(this, empty)),
            E("Start / stop GIF recording", "Record", () => Recording_Click(this, empty)),
            E("Pause / resume recording", "Record", () => PauseRecording_Click(this, empty)),
            E("Record quick MP4 (5s)", "Record", () => RecordMp4_Click(this, empty)),
            E("Record all monitors MP4 (5s)", "Record", () => RecordAllMonitorsMp4_Click(this, empty)),
            E("Start / stop step recorder", "Record", () => StepRecorder_Click(this, empty)),
            E("Open editor", "Workspace", () => OpenEditor_Click(this, empty)),
            E("Quick actions", "Workspace", () => CaptureTask_Click(this, empty)),
            E("Combine selected captures", "Workspace", () => CombineSelected_Click(this, empty)),
            E("Compare selected captures", "Workspace", () => CompareSelected_Click(this, empty)),
            E("Pin capture to screen", "Workspace", () => PinCapture_Click(this, empty)),
            E("Copy image", "Clipboard", () => CopyImage_Click(this, empty)),
            E("Copy file", "Clipboard", () => CopyFile_Click(this, empty)),
            E("Copy path", "Clipboard", () => CopyPath_Click(this, empty)),
            E("Copy markdown", "Clipboard", () => CopyMarkdown_Click(this, empty)),
            E("Show in Explorer", "Workspace", () => ShowInExplorer_Click(this, empty)),
            E("Quick share", "Share", () => QuickShare_Click(this, empty)),
            E("Share history", "Share", () => ShareHistory_Click(this, empty)),
            E("Export bug report", "Share", () => ExportBugReport_Click(this, empty)),
            E("Explain with AI", "AI", () => AiExplain_Click(this, empty)),
            E("AI history", "AI", () => AiHistory_Click(this, empty)),
            E("Export video frame", "Video", () => ExportVideoFrame_Click(this, empty)),
            E("Trim first 5s", "Video", () => TrimVideo_Click(this, empty)),
            E("Mute video", "Video", () => MuteVideo_Click(this, empty)),
            E("Set volume 150%", "Video", () => VolumeVideo_Click(this, empty)),
            E("Speed 2x", "Video", () => SpeedVideo_Click(this, empty)),
            E("Crop center 75%", "Video", () => CropVideo_Click(this, empty)),
            E("Resize to 720p", "Video", () => ResizeVideo_Click(this, empty)),
            E("Cut 2s from middle", "Video", () => CutVideo_Click(this, empty)),
            E("Convert to smooth GIF 60", "Video", () => ConvertVideo_Click(this, empty)),
            E("Generate person mask", "Video", () => GeneratePersonMask_Click(this, empty)),
            E("Strip metadata", "Privacy", () => StripMetadata_Click(this, empty)),
            E("File details", "Workspace", () => FileDetails_Click(this, empty)),
            E("Run OCR", "Analyze", () => RunOcr_Click(this, empty)),
            E("Redact OCR secrets", "Privacy", () => RedactOcrSecrets_Click(this, empty)),
            E("Scan for sensitive text", "Analyze", () => ScanText_Click(this, empty)),
            E("Decode QR / barcode", "Analyze", () => DecodeBarcode_Click(this, empty)),
            E("Pick color", "Analyze", () => ColorPicker_Click(this, empty)),
            E("Pixel ruler", "Analyze", () => PixelRuler_Click(this, empty)),
            E("Open settings", "App", () => Settings_Click(this, empty)),
            E("Open diagnostics", "App", () => Diagnostics_Click(this, empty)),
            E("Copy diagnostic bundle", "App", () => DiagnosticBundle_Click(this, empty))
        };
    }

    private void OpenCommandPalette_Executed(object sender, System.Windows.Input.ExecutedRoutedEventArgs e)
    {
        ShowCommandPalette();
    }

    private void ShowCommandPalette()
    {
        if (CommandPaletteOverlay is null)
        {
            return;
        }

        FilterCommandPalette(string.Empty);
        CommandPaletteOverlay.Visibility = Visibility.Visible;
        CommandPaletteSearch.Text = string.Empty;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            CommandPaletteSearch.Focus();
            System.Windows.Input.Keyboard.Focus(CommandPaletteSearch);
        }));
    }

    private void HideCommandPalette()
    {
        if (CommandPaletteOverlay is null)
        {
            return;
        }

        CommandPaletteOverlay.Visibility = Visibility.Collapsed;
    }

    private void FilterCommandPalette(string query)
    {
        query = query?.Trim() ?? string.Empty;
        IEnumerable<CommandPaletteEntry> matches = CommandPaletteEntries;
        if (query.Length > 0)
        {
            matches = matches.Where(entry =>
                entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Group.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        CommandPaletteList.ItemsSource = matches.ToList();
        if (CommandPaletteList.Items.Count > 0)
        {
            CommandPaletteList.SelectedIndex = 0;
        }
    }

    private void CommandPaletteOverlay_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Click on the dimmed backdrop (not the panel) closes the palette.
        if (ReferenceEquals(e.OriginalSource, CommandPaletteOverlay))
        {
            HideCommandPalette();
        }
    }

    private void CommandPaletteSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        FilterCommandPalette(CommandPaletteSearch.Text);
    }

    private void CommandPaletteSearch_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case System.Windows.Input.Key.Escape:
                HideCommandPalette();
                e.Handled = true;
                break;
            case System.Windows.Input.Key.Enter:
                ExecuteCommandPaletteSelection();
                e.Handled = true;
                break;
            case System.Windows.Input.Key.Down:
                if (CommandPaletteList.Items.Count > 0)
                {
                    CommandPaletteList.SelectedIndex = Math.Min(
                        CommandPaletteList.SelectedIndex + 1,
                        CommandPaletteList.Items.Count - 1);
                    CommandPaletteList.ScrollIntoView(CommandPaletteList.SelectedItem);
                }

                e.Handled = true;
                break;
            case System.Windows.Input.Key.Up:
                if (CommandPaletteList.Items.Count > 0)
                {
                    CommandPaletteList.SelectedIndex = Math.Max(CommandPaletteList.SelectedIndex - 1, 0);
                    CommandPaletteList.ScrollIntoView(CommandPaletteList.SelectedItem);
                }

                e.Handled = true;
                break;
        }
    }

    private void CommandPaletteList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        ExecuteCommandPaletteSelection();
    }

    private void ExecuteCommandPaletteSelection()
    {
        var entry = CommandPaletteList.SelectedItem as CommandPaletteEntry
            ?? CommandPaletteList.Items.OfType<CommandPaletteEntry>().FirstOrDefault();
        if (entry is null)
        {
            return;
        }

        HideCommandPalette();
        try
        {
            entry.Invoke();
        }
        catch (Exception ex)
        {
            SetStatus($"Command failed: {ex.Message}");
        }
    }

    // ---- Recording input validation ------------------------------------------------
    private void ValidateRecordingInputs()
    {
        if (RecordingValidationText is null)
        {
            return;
        }

        var hints = new List<string>();
        var fpsValid = IsFpsInputValid(RecordingFpsBox.Text);
        var sizeValid = IsSizeInputValid(RecordingSizeBox.Text);
        var bitrateValid = IsBitrateInputValid(RecordingBitrateBox.Text);

        SetFieldInvalid(RecordingFpsBox, !fpsValid);
        SetFieldInvalid(RecordingSizeBox, !sizeValid);
        SetFieldInvalid(RecordingBitrateBox, !bitrateValid);

        if (!fpsValid)
        {
            hints.Add("FPS must be a whole number like 30.");
        }

        if (!sizeValid)
        {
            hints.Add("Size must be WIDTHxHEIGHT like 1280x720, 'auto', or blank.");
        }

        if (!bitrateValid)
        {
            hints.Add("Bitrate must look like 6000k or 8M, or be blank.");
        }

        if (hints.Count == 0)
        {
            RecordingValidationText.Visibility = Visibility.Collapsed;
            RecordingValidationText.Text = string.Empty;
        }
        else
        {
            RecordingValidationText.Text = string.Join(" ", hints);
            RecordingValidationText.Visibility = Visibility.Visible;
        }
    }

    private void SetFieldInvalid(System.Windows.Controls.TextBox box, bool invalid)
    {
        box.BorderBrush = (System.Windows.Media.Brush)FindResource(invalid ? "WarnBrush" : "BorderBrush");
        box.BorderThickness = new Thickness(invalid ? 1.5 : 1);
    }

    private static bool IsFpsInputValid(string text)
    {
        text = text.Trim();
        return !string.IsNullOrEmpty(text) &&
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
            value > 0;
    }

    private static bool IsSizeInputValid(string text)
    {
        text = text.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        var parts = text.Split('x', 'X');
        return parts.Length == 2 && IsDimensionToken(parts[0]) && IsDimensionToken(parts[1]);
    }

    private static bool IsDimensionToken(string text)
    {
        text = text.Trim();
        return text.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
            (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0);
    }

    private static bool IsBitrateInputValid(string text)
    {
        return string.IsNullOrWhiteSpace(text) || ParseRecordingBitrateKbps(text) > 0;
    }

    private async void ExportVideoFrame_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Exporting video frame at 1 second...");
        var result = await _services.VideoTools.ExportFrameAsync(
            item,
            TimeSpan.FromSeconds(1),
            addToWorkspace: true);

        HandleVideoToolResult(result);
    }

    private async void TrimVideo_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Trimming first 5 seconds...");
        var result = await _services.VideoTools.TrimAsync(
            item,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(5),
            addToWorkspace: true);

        HandleVideoToolResult(result);
    }

    private async void MuteVideo_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Exporting muted video copy...");
        var result = await _services.VideoTools.MuteAsync(
            item,
            addToWorkspace: true);

        HandleVideoToolResult(result);
    }

    private async void VolumeVideo_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Exporting 150% volume video copy...");
        var result = await _services.VideoTools.ChangeVolumeAsync(
            item,
            1.5d,
            addToWorkspace: true);

        HandleVideoToolResult(result);
    }

    private async void SpeedVideo_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Exporting 2x speed video copy...");
        var result = await _services.VideoTools.ChangeSpeedAsync(
            item,
            2d,
            addToWorkspace: true);

        HandleVideoToolResult(result);
    }

    private async void CropVideo_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Exporting centered cropped video copy...");
        var result = await _services.VideoTools.CropCenterAsync(
            item,
            0.75d,
            addToWorkspace: true);

        HandleVideoToolResult(result);
    }

    private async void ResizeVideo_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Exporting resized 720p video copy...");
        var result = await _services.VideoTools.ResizeAsync(
            item,
            1280,
            720,
            "balanced",
            crf: null,
            bitrate: null,
            fps: null,
            addToWorkspace: true);

        HandleVideoToolResult(result);
    }

    private async void CutVideo_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Exporting middle-cut video copy...");
        var result = await _services.VideoTools.CutMiddleAsync(
            item,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(2),
            addToWorkspace: true);

        HandleVideoToolResult(result);
    }

    private async void ConvertVideo_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Converting selected video to smooth 60 fps GIF...");
        var result = await _services.VideoTools.ConvertAsync(
            item,
            "gif",
            animationOptions: new AnimationExportOptions
            {
                FrameRate = 60,
                GifTimingMode = "Smooth",
                Quality = "High"
            },
            addToWorkspace: true);

        HandleVideoToolResult(result);
    }

    private async void GeneratePersonMask_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Generating a local person mask with the bundled ONNX model. This can take several minutes...");
        var result = await _services.VideoTools.GeneratePersonSegmentationMaskAsync(
            item,
            new PersonSegmentationMaskGenerationOptions(),
            addToWorkspace: true);
        HandleVideoToolResult(result);
    }

    private void HandleVideoToolResult(VideoToolResult result)
    {
        if (!result.Succeeded)
        {
            SetStatus(result.Message);
            System.Windows.MessageBox.Show(result.Message, "Receipts video tools", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (result.Item is not null)
        {
            AddCaptureToLibrary(result.Item);
        }

        if (!string.IsNullOrWhiteSpace(result.OutputPath))
        {
            ClipboardInterop.SetFileDropList([result.OutputPath]);
        }

        SetStatus($"{result.Message} Output copied to clipboard.");
    }

    private void HandleImageLayoutResult(ImageLayoutResult result)
    {
        if (!result.Succeeded)
        {
            SetStatus(result.Message);
            System.Windows.MessageBox.Show(result.Message, "Receipts image tools", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        foreach (var item in result.Items.AsEnumerable().Reverse())
        {
            _allCaptures.RemoveAll(existing => existing.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
            _allCaptures.Insert(0, item);
        }

        ApplyFilter(result.Items.FirstOrDefault());

        if (result.OutputPaths.Count > 0)
        {
            ClipboardInterop.SetFileDropList(result.OutputPaths);
        }

        SetStatus($"{result.Message} Output copied to clipboard.");
    }

    private async void StripMetadata_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Stripping image metadata...");
        var saved = await _services.Metadata.StripImageMetadataAsync(item, _services.WorkspaceStore);
        AddCaptureToLibrary(saved);
        SetStatus($"Metadata-stripped copy saved: {saved.FileName}");
    }

    private async void FileDetails_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        try
        {
            SetStatus("Inspecting file metadata and hashes...");
            var result = await _services.FileInspector.InspectAsync(item.FilePath);
            var report = FileInspectorService.FormatReport(result);
            ClipboardInterop.SetText(report);
            SetStatus($"File details copied: {item.FileName}");
            System.Windows.MessageBox.Show(report, "Receipts file details", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            SetStatus($"File inspection failed: {ex.Message}");
            System.Windows.MessageBox.Show(ex.Message, "Receipts file details", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ImportClipboardAsync()
    {
        SetStatus("Importing from Windows clipboard...");
        try
        {
            var result = await _services.ClipboardImports.ImportAsync();
            if (!result.Succeeded || result.Items.Count == 0)
            {
                SetStatus(result.Message);
                System.Windows.MessageBox.Show(result.Message, "Receipts clipboard import", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            foreach (var item in result.Items.AsEnumerable().Reverse())
            {
                _allCaptures.RemoveAll(existing => existing.FilePath.Equals(item.FilePath, StringComparison.OrdinalIgnoreCase));
                _allCaptures.Insert(0, item);
            }

            ApplyFilter(result.Items[0]);
            SetStatus(result.Message);
        }
        catch (Exception ex)
        {
            SetStatus($"Clipboard import failed: {ex.Message}");
            System.Windows.MessageBox.Show(ex.Message, "Receipts clipboard import", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ScanText_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        var dialog = new InputDialog(
            "Paste OCR/plain text from this capture. Receipts stores it locally and copies a redacted version when sensitive data is found.",
            item.OcrText ?? string.Empty)
        {
            Owner = this,
            Width = 560,
            Height = 360,
            ResizeMode = ResizeMode.CanResize
        };

        if (dialog.ShowDialog() != true)
        {
            SetStatus("Text scan canceled.");
            return;
        }

        item.OcrText = dialog.ResponseText;
        var scan = SensitiveTextDetector.Scan(item.OcrText);
        item.Notes = MergeSensitiveScanNote(item.Notes, $"{SensitiveScanNotePrefix} {scan.Summary}");
        if (!await SaveExistingCaptureAsync(item))
        {
            return;
        }

        if (scan.Findings.Count > 0)
        {
            ClipboardInterop.SetText(scan.RedactedText);
            SetStatus($"{scan.Summary} Redacted text copied to clipboard.");
            return;
        }

        SetStatus("No sensitive data detected in stored text.");
    }

    private async Task<bool> SaveExistingCaptureAsync(CaptureItem item)
    {
        var applied = await _services.WorkspaceStore.UpdateItemsAsync([item], insertMissing: false);
        if (applied.Count == 0)
        {
            SetStatus("This capture is no longer in the library.");
            return false;
        }

        RefreshMetadata(item);
        return true;
    }

    private void RefreshMetadata(CaptureItem item)
    {
        if (!string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            ApplyFilter(refreshSummary: false);
        }
        else if (ReferenceEquals(CaptureList.SelectedItem, item))
        {
            UpdateCaptureDetails(item);
        }
    }

    private async Task<bool> RecognizeAndStoreOcrAsync(CaptureItem item, bool copyText)
    {
        SetStatus("Running local Windows OCR...");
        var result = await _services.Ocr.RecognizeFileAsync(item.FilePath);
        if (!result.Succeeded)
        {
            SetStatus(result.Message);
            System.Windows.MessageBox.Show(result.Message, "Receipts OCR", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        item.OcrText = result.Text;
        item.OcrLanguageTag = result.LanguageTag;
        item.OcrRecognizedAt = DateTimeOffset.Now;
        item.OcrWords = result.Words.ToList();

        var scan = SensitiveTextDetector.Scan(item.OcrText);
        item.Notes = MergeSensitiveScanNote(item.Notes, $"{SensitiveScanNotePrefix} {scan.Summary}");
        if (!item.IsPrivate && !await SaveExistingCaptureAsync(item))
        {
            return false;
        }

        await _services.Automation.ProcessOcrCompletedAsync(item);

        if (!copyText || string.IsNullOrWhiteSpace(result.Text))
        {
            SetStatus(result.Message);
            return true;
        }

        if (scan.Findings.Count > 0)
        {
            ClipboardInterop.SetText(scan.RedactedText);
            SetStatus($"{result.Message} {scan.Summary} Redacted OCR text copied to clipboard.");
            return true;
        }

        ClipboardInterop.SetText(result.Text);
        SetStatus($"{result.Message} OCR text copied to clipboard.");
        return true;
    }

    private async void DecodeBarcode_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        SetStatus("Decoding QR/barcode values...");
        try
        {
            var result = await _services.Barcodes.DecodeFileAsync(item.FilePath);
            if (!result.Succeeded)
            {
                SetStatus(result.Message);
                return;
            }

            var first = result.Items[0];
            ClipboardInterop.SetText(first.Text);
            var message = string.Join(
                $"{Environment.NewLine}{Environment.NewLine}",
                result.Items.Select((decoded, index) =>
                    $"{index + 1}. {decoded.Format}{Environment.NewLine}{decoded.Text}"));

            if (first.IsHttpUrl)
            {
                var open = System.Windows.MessageBox.Show(
                    $"{message}{Environment.NewLine}{Environment.NewLine}The first value was copied to the clipboard. Open it in your default browser?",
                    "Decoded QR/barcode",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (open == MessageBoxResult.Yes)
                {
                    Process.Start(new ProcessStartInfo(first.Text) { UseShellExecute = true });
                }
            }
            else
            {
                System.Windows.MessageBox.Show(
                    $"{message}{Environment.NewLine}{Environment.NewLine}The first value was copied to the clipboard.",
                    "Decoded QR/barcode",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }

            SetStatus($"{result.Message} First value copied to clipboard.");
        }
        catch (Exception ex)
        {
            SetStatus($"QR/barcode decode failed: {ex.Message}");
        }
    }

    private void ColorPicker_Click(object sender, RoutedEventArgs e)
    {
        PickColor();
    }

    private void PixelRuler_Click(object sender, RoutedEventArgs e)
    {
        OpenPixelRuler();
    }

    private async void Settings_Click(object sender, RoutedEventArgs e) => await OpenSettingsAsync();

    private void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        RefreshDiagnostics();
        System.Windows.MessageBox.Show(DiagnosticsText.Text, "Receipts diagnostics", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void DiagnosticBundle_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("Creating diagnostic bundle...");
        try
        {
            var result = await _services.DiagnosticBundles.CreateAsync();
            if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Path))
            {
                SetStatus(result.Message);
                System.Windows.MessageBox.Show(result.Message, "Receipts diagnostic bundle", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ClipboardInterop.SetFileDropList([result.Path]);
            SetStatus($"Diagnostic bundle copied to clipboard: {result.Path}");
        }
        catch (Exception ex)
        {
            SetStatus($"Diagnostic bundle failed: {ex.Message}");
            System.Windows.MessageBox.Show(ex.Message, "Receipts diagnostic bundle", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void RefreshQueue_Click(object sender, RoutedEventArgs e)
    {
        await RefreshUploadQueueAsync();
        SetStatus("Upload queue refreshed.");
    }

    private async void ProcessQueue_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("Processing due upload queue items...");
        var result = await _services.UploadQueue.ProcessDueAsync(
            _services.Sharing,
            Math.Max(1, _services.Settings.UploadQueue.MaxConcurrentUploads),
            CancellationToken.None);
        await NotifyUploadQueueCompletionsAsync(result);
        await RefreshUploadQueueAsync();
        RefreshDiagnostics();
        SetStatus(result.Message);
    }

    private async void CancelQueueItem_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedQueueItem();
        if (item is null)
        {
            return;
        }

        var updated = await _services.UploadQueue.CancelAsync(item.Id, CancellationToken.None);
        await RefreshUploadQueueAsync();
        RefreshDiagnostics();
        SetStatus(updated is null ? $"Queue item not found: {item.Id}" : $"{updated.FileName}: {updated.LastMessage}");
    }

    private async void RetryQueueItem_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedQueueItem();
        if (item is null)
        {
            return;
        }

        var updated = await _services.UploadQueue.RetryAsync(item.Id, CancellationToken.None);
        await RefreshUploadQueueAsync();
        RefreshDiagnostics();
        SetStatus(updated is null ? $"Queue item not found: {item.Id}" : $"{updated.FileName}: {updated.LastMessage}");
    }

    private void Workspace_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (CommandPaletteOverlay.Visibility == Visibility.Visible)
        {
            return;
        }

        var modifiers = System.Windows.Input.Keyboard.Modifiers;
        if ((e.Key == System.Windows.Input.Key.F && modifiers == System.Windows.Input.ModifierKeys.Control) ||
            (e.Key == System.Windows.Input.Key.OemQuestion && modifiers == System.Windows.Input.ModifierKeys.None &&
             e.OriginalSource is not System.Windows.Controls.Primitives.TextBoxBase))
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == System.Windows.Input.Key.Escape && SearchBox.IsKeyboardFocusWithin)
        {
            if (SearchBox.Text.Length > 0)
            {
                SearchBox.Clear();
            }
            else
            {
                CaptureList.Focus();
            }
            e.Handled = true;
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void ResetFilters_Click(object sender, RoutedEventArgs e)
    {
        _rebuildingCaptureList = true;
        try
        {
            SearchBox.Clear();
            AllCapturesNavButton.IsChecked = true;
        }
        finally
        {
            _rebuildingCaptureList = false;
        }
        ApplyFilter(refreshSummary: false);
        SearchBox.Focus();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized)
        {
            return;
        }

        var empty = SearchBox.Text.Length == 0;
        SearchPlaceholderText.Visibility = SearchShortcut.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        _searchTimer.Stop();
        if (_rebuildingCaptureList)
        {
            return;
        }
        if (empty)
        {
            ApplyFilter(refreshSummary: false);
        }
        else
        {
            _searchTimer.Start();
        }
    }

    private void LibraryFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || sender is not System.Windows.Controls.RadioButton { Tag: string filter })
        {
            return;
        }

        _libraryFilter = filter;
        if (!_rebuildingCaptureList)
        {
            ApplyFilter(refreshSummary: false);
        }
    }

    private async Task RefreshUploadQueueAsync()
    {
        var items = await _services.UploadQueue.ListAsync(CancellationToken.None);
        _uploadQueueItems.Clear();
        foreach (var item in items.Take(25))
        {
            _uploadQueueItems.Add(item);
        }

        QueueStatusText.Text = $"{_services.UploadQueue.GetStatusSummary()} Showing {_uploadQueueItems.Count} most recent item(s).";
    }

    private void CaptureList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_rebuildingCaptureList)
        {
            RefreshSelection();
        }
    }

    private void RefreshSelection()
    {
        if (CaptureList.SelectedItem is not CaptureItem item)
        {
            ShowNoSelection();
        }
        else
        {
            UpdateCaptureDetails(item);
        }
        RefreshEmptyState();
    }

    private void ShowNoSelection()
    {
        SetSelectionActionsEnabled(false);
        ClearPreview();
        PreviewSurface.Width = double.NaN;
        PreviewSurface.Height = double.NaN;
        ClearPreviewTextOverlay();
        _previewLiveTextEnabled = false;
        DetailsText.Text = "No capture selected.";
        PreviewHint.Text = string.Empty;
        SelectedFileNameText.Text = "No capture selected";
        SelectedCreatedText.Text = "—";
        SelectedBytesText.Text = "—";
        SelectedDimensionsText.Text = "—";
        EmptyState.Visibility = Visibility.Visible;
        OpenReceiptButton.Visibility = Visibility.Collapsed;
    }

    private void CaptureList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (CaptureList.SelectedItem is CaptureItem { Kind: CaptureKind.ReplayReceipt } item)
        {
            OpenFrameExplorer(item);
            e.Handled = true;
        }
    }

    private void UpdateCaptureDetails(CaptureItem item)
    {
        SetSelectionActionsEnabled(true, item);
        ShowPreview(item);
        PreviewHint.Text = item.FileName;
        EmptyState.Visibility = Visibility.Collapsed;
        SelectedFileNameText.Text = item.FileName;
        SelectedCreatedText.Text = item.CreatedAt.LocalDateTime.ToString("g", CultureInfo.CurrentCulture);
        SelectedBytesText.Text = item.BytesLabel;
        SelectedDimensionsText.Text = item.SizeLabel;
        OpenReceiptButton.Visibility = item.Kind == CaptureKind.ReplayReceipt
            ? Visibility.Visible
            : Visibility.Collapsed;
        DetailsText.Text =
            $"Kind: {item.Kind}{Environment.NewLine}" +
            $"Created: {item.CreatedAt.LocalDateTime:g}{Environment.NewLine}" +
            $"Size: {item.SizeLabel}{Environment.NewLine}" +
            $"Bytes: {item.BytesLabel}{Environment.NewLine}" +
            $"Bounds: {item.Bounds?.Display ?? "n/a"}{Environment.NewLine}" +
            $"Storage: {(item.IsPrivate ? "temporary private file" : "workspace index")}{Environment.NewLine}" +
            $"Source app: {OcrValue(item.SourceApp)}{Environment.NewLine}" +
            $"Source window: {OcrSummary(item.SourceWindowTitle)}{Environment.NewLine}" +
            $"Source URL: {OcrValue(item.SourceUrl)}{Environment.NewLine}" +
            $"Monitor: {OcrValue(item.SourceMonitorName)}{Environment.NewLine}" +
            $"Receipt ID: {OcrValue(item.ReceiptId)}{Environment.NewLine}" +
            $"Source receipt: {OcrValue(item.SourceReceiptId)}{Environment.NewLine}" +
            $"Artifact role: {OcrValue(item.ArtifactRole)}{Environment.NewLine}" +
            $"Original: {(item.IsOriginal ? "yes" : "no")}{Environment.NewLine}" +
            $"Integrity: {OcrValue(item.IntegrityStatus)}{Environment.NewLine}" +
            $"Path: {item.FilePath}{Environment.NewLine}{Environment.NewLine}" +
            $"OCR text: {OcrSummary(item.OcrText)}{Environment.NewLine}" +
            $"OCR language: {OcrValue(item.OcrLanguageTag)}{Environment.NewLine}" +
            $"OCR words: {item.OcrWords.Count}{Environment.NewLine}" +
            $"OCR recognized: {(item.OcrRecognizedAt?.LocalDateTime.ToString("g") ?? "n/a")}{Environment.NewLine}{Environment.NewLine}" +
            $"{item.Notes}";
    }

    private void SetSelectionActionsEnabled(bool enabled, CaptureItem? item = null)
    {
        var hasLocalFile = enabled && item is not null && File.Exists(item.FilePath);
        var hasLocalImage = hasLocalFile && IsImageFile(item!.FilePath);
        if (EditorToolbarActions is not null)
        {
            EditorToolbarActions.IsEnabled = hasLocalImage;
        }

        if (SelectionActionBar is not null)
        {
            SelectionActionBar.IsEnabled = enabled;
        }

        if (CopySelectedButton is not null)
        {
            CopySelectedButton.IsEnabled = hasLocalImage;
        }

        if (SaveCopyButton is not null)
        {
            SaveCopyButton.IsEnabled = hasLocalFile;
        }

        if (QuickShareButton is not null)
        {
            QuickShareButton.IsEnabled = hasLocalFile;
        }

        if (ExtractTextButton is not null)
        {
            ExtractTextButton.IsEnabled = hasLocalImage;
        }

        if (CompareButton is not null)
        {
            var count = CaptureList.SelectedItems.Count;
            CompareButton.IsEnabled = enabled && count == 2 && SelectedImageCaptures().Count == 2;
            var includesReceipt = count > 1 && CaptureList.SelectedItems.OfType<CaptureItem>()
                .Any(selected => selected.Kind == CaptureKind.ReplayReceipt);
            DeleteCaptureButton.IsEnabled = enabled && count > 0 && !includesReceipt;
            DeleteCaptureButton.ToolTip = includesReceipt
                ? "Select a replay receipt by itself to delete it"
                : "Move selected captures to the Recycle Bin after confirmation (Delete)";
            SelectionHelpText.Text = count switch
            {
                0 => "Select a capture to copy, share, or edit.",
                2 when CompareButton.IsEnabled => "Two images selected · Compare is ready.",
                > 1 => $"{count} captures selected · Select exactly two images to compare.",
                _ when item?.Kind == CaptureKind.ReplayReceipt => "Open Frame Explorer to inspect and export this receipt.",
                _ when hasLocalImage => "Ctrl+click a second image to compare.",
                _ => "Use Ctrl+K for more actions."
            };
        }

        if (PrivacyReviewButton is not null)
        {
            PrivacyReviewButton.IsEnabled = hasLocalImage;
        }
    }

    private List<CaptureItem> SelectedImageCaptures()
    {
        return CaptureList?.SelectedItems.OfType<CaptureItem>()
            .Where(item => IsImageFile(item.FilePath))
            .ToList() ?? [];
    }

    private async void CompareSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedImageCaptures();
        if (CaptureList.SelectedItems.Count != 2 || selected.Count != 2)
        {
            SetStatus("Select exactly two image captures to compare.");
            return;
        }

        var ordered = selected.OrderBy(item => item.CreatedAt).ToList();
        foreach (var item in ordered)
        {
            if (item.OcrWords.Count == 0 && item.OcrRecognizedAt is null &&
                !await RecognizeAndStoreOcrAsync(item, copyText: false))
            {
                return;
            }
        }

        var before = ordered[0];
        var after = ordered[1];
        SetStatus("Comparing captures...");
        var pixelDiff = await Task.Run(() => PixelGridDiff.TryComputeFromFiles(before.FilePath, after.FilePath));
        var comparison = CaptureComparisonService.Compare(
            before.OcrText,
            before.OcrWords,
            after.OcrText,
            after.OcrWords,
            pixelDiff);
        try
        {
            new CompareWindow(before, after, comparison) { Owner = this }.Show();
        }
        catch (Exception ex) when (CaptureFeedbackPolicy.IsRecoverableClipboardCopyFailure(ex) || ex is ArgumentException)
        {
            SetStatus("Could not open both images. Check that the files are still readable.");
            return;
        }
        SetStatus($"Compared {before.FileName} with {after.FileName}.");
    }

    private CaptureItem? SelectedCapture()
    {
        if (CaptureList.SelectedItem is CaptureItem item)
        {
            return item;
        }

        SetStatus("Select a capture first.");
        return null;
    }

    private UploadQueueItem? SelectedQueueItem()
    {
        if (QueueList.SelectedItem is UploadQueueItem item)
        {
            return item;
        }

        SetStatus("Select an upload queue item first.");
        return null;
    }

    private async Task NotifyUploadQueueCompletionsAsync(UploadQueueProcessResult result)
    {
        if (result.Succeeded == 0)
        {
            return;
        }

        var byId = _services.WorkspaceStore.Load()
            .Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var queued in result.Items.Where(item => item.Status.Equals("Succeeded", StringComparison.OrdinalIgnoreCase)))
        {
            if (!string.IsNullOrWhiteSpace(queued.CaptureItemId) &&
                byId.TryGetValue(queued.CaptureItemId, out var capture))
            {
                await _services.Automation.ProcessUploadCompletedAsync(capture);
            }
        }
    }

    private static bool TryCopyImageToClipboard(CaptureItem item)
    {
        try
        {
            ClipboardInterop.SetImage(ImageInterop.LoadBitmapImage(item.FilePath));
            return true;
        }
        catch (Exception ex) when (CaptureFeedbackPolicy.IsRecoverableClipboardCopyFailure(ex) || ex is ArgumentException)
        {
            return false;
        }
    }

    private async Task ShareSelectedAsync(ShareDestination destination)
    {
        var item = SelectedCapture();
        if (item is null)
        {
            return;
        }

        await ShareItemAsync(item, destination);
    }

    private async Task ShareItemAsync(CaptureItem item, ShareDestination destination)
    {
        if (ShareTaskWindowModels.ShouldConfirm(_services.Settings, destination))
        {
            var confirmWindow = new UploadConfirmationWindow(
                ShareTaskWindowModels.BuildConfirmation(item, destination))
            {
                Owner = this
            };

            if (confirmWindow.ShowDialog() != true)
            {
                SetStatus("Share canceled.");
                return;
            }
        }

        var retry = true;
        while (retry)
        {
            retry = false;
            SetStatus($"Sharing via {destination}...");
            var result = await _services.Sharing.ShareAsync(item, destination);
            SetStatus(result.Message);
            if (result.Succeeded)
            {
                await _services.Automation.ProcessUploadCompletedAsync(item);
            }

            if (ShouldShowShareResultWindow(destination, result))
            {
                var qrPath = await GenerateShareQrCodeAsync(item, destination, result);
                var resultWindow = new UploadResultWindow(
                    ShareTaskWindowModels.BuildResult(item, destination, result, qrPath))
                {
                    Owner = this
                };
                retry = resultWindow.ShowDialog() == true;
            }
        }
    }

    /// <summary>
    /// What happens once a capture is saved. The gallery shows history first; image controls
    /// appear only after an explicit choice. Existing post-capture preferences remain available.
    /// </summary>
    private void RunPostCaptureAction(CaptureItem item, bool copiedToClipboard)
    {
        if (_auditMode)
        {
            return;
        }

        switch (PostCaptureActionCatalog.Parse(_services.Settings.PostCaptureAction))
        {
            case PostCaptureAction.ShowGallery:
                ShowCaptureGallery(item);
                break;
            case PostCaptureAction.ShowActionsWindow:
                ShowCaptureTaskWindow(item);
                break;
            case PostCaptureAction.OpenEditor:
                OpenEditorForItem(item);
                break;
            default:
                NotifyQuietCapture(item, copiedToClipboard);
                break;
        }
    }

    private bool ShouldRestoreWorkspaceAfterCapture(CaptureItem? item) =>
        item is null || PostCaptureActionCatalog.Parse(_services.Settings.PostCaptureAction) != PostCaptureAction.ShowGallery;

    private void ShowCaptureGallery(CaptureItem item)
    {
        if (_captureGalleryWindow is null)
        {
            var window = new CaptureGalleryWindow(_services.Settings.CaptureActionsAutoDismissSeconds);
            _captureGalleryWindow = window;
            window.CaptureRequested += (_, selected) => ShowCaptureTaskWindow(selected);
            window.LibraryRequested += (_, _) => ShowWorkspaceCommand();
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_captureGalleryWindow, window))
                {
                    _captureGalleryWindow = null;
                }
            };
        }

        _captureGalleryWindow.UpdateCaptures(_allCaptures, item);
        _captureGalleryWindow.ShowNearPointer();
    }

    /// <summary>
    /// Quiet mode shows nothing while the workspace is open, because the status line already said
    /// what happened. With the workspace hidden there would otherwise be no confirmation at all.
    /// </summary>
    private void NotifyQuietCapture(CaptureItem item, bool copiedToClipboard)
    {
        if (!CaptureFeedbackPolicy.ShouldShowTrayNotification(IsVisible, WindowState == WindowState.Minimized))
        {
            return;
        }

        // The balloon is quiet mode's escape hatch: clicking it opens the full actions window for
        // exactly this capture without turning the popup back on for every capture.
        _services.Tray?.ShowCaptureNotification(
            CaptureFeedbackPolicy.DescribeQuietCapture(copiedToClipboard, item.FileName),
            () => ShowCaptureTaskWindow(item));
    }

    private void ShowCaptureTaskWindow(CaptureItem item)
    {
        if (_auditMode)
        {
            return;
        }

        var window = new CaptureTaskWindow(
            CaptureTaskWindowModels.Build(item, _services.Settings),
            _services.Settings.CaptureActionsAutoDismissSeconds)
        {
            Owner = this
        };
        window.ActionRequested += async (_, action) => await HandleCaptureTaskActionAsync(item, action);
        _captureTaskWindows.Add(window);
        window.Closed += (_, _) => _captureTaskWindows.Remove(window);
        window.Show();
        SetStatus($"Capture actions available: {item.FileName}");
    }

    private async Task HandleCaptureTaskActionAsync(CaptureItem item, CaptureTaskActionKind action)
    {
        CaptureList.SelectedItem = item;
        switch (action)
        {
            case CaptureTaskActionKind.OpenFile:
                Process.Start(new ProcessStartInfo(item.FilePath) { UseShellExecute = true });
                SetStatus($"Opened capture: {item.FileName}");
                break;
            case CaptureTaskActionKind.OpenEditor:
                OpenEditorForItem(item);
                break;
            case CaptureTaskActionKind.Copy:
                if (IsImageFile(item.FilePath))
                {
                    SetStatus(TryCopyImageToClipboard(item)
                        ? $"Image copied: {item.FileName}"
                        : "Could not copy the image. Check the file and clipboard, then try again.");
                }
                else
                {
                    ClipboardInterop.SetFileDropList([item.FilePath]);
                    SetStatus($"File copied: {item.FileName}");
                }

                break;
            case CaptureTaskActionKind.Share:
                await ShareItemAsync(item, _services.Sharing.ResolveDefaultDestination());
                break;
            case CaptureTaskActionKind.AiExplain:
                await AiExplainItemAsync(item);
                break;
            case CaptureTaskActionKind.ExportDocument:
                await ExportBugReportForItemAsync(item);
                break;
            case CaptureTaskActionKind.DryRunScript:
                ShowWorkflowDryRunPlan(_services.WorkflowDryRuns.PlanCustomScript(item), "Custom script dry run");
                break;
            case CaptureTaskActionKind.DryRunWebhook:
                ShowWorkflowDryRunPlan(_services.WorkflowDryRuns.PlanCustomWebhook(item), "Custom webhook dry run");
                break;
            case CaptureTaskActionKind.DeleteLocalFile:
                await DeleteLocalCaptureWithConfirmationAsync(item);
                break;
        }
    }

    private void ShowWorkflowDryRunPlan(WorkflowActionDryRunPlan plan, string title)
    {
        var details = $"{plan.Message}{Environment.NewLine}{Environment.NewLine}" +
            $"Target: {plan.Target}{Environment.NewLine}" +
            $"Would execute: {plan.WouldExecute}{Environment.NewLine}" +
            $"Payload: {plan.PayloadSummary}{Environment.NewLine}{Environment.NewLine}" +
            $"{plan.ResolvedCommand}";
        SetStatus(plan.Message);
        System.Windows.MessageBox.Show(details, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task DeleteLocalCaptureWithConfirmationAsync(CaptureItem item)
    {
        var derivatives = item.Kind == CaptureKind.ReplayReceipt && !string.IsNullOrWhiteSpace(item.ReceiptId)
            ? _services.WorkspaceStore.Load()
                .Where(candidate => candidate.SourceReceiptId?.Equals(item.ReceiptId, StringComparison.OrdinalIgnoreCase) == true)
                .ToArray()
            : [];
        var derivativeWarning = derivatives.Length > 0
            ? $"{Environment.NewLine}{Environment.NewLine}{derivatives.Length} derivative(s) depend on this original. They will remain, but will be marked source unavailable."
            : string.Empty;
        var noun = item.Kind == CaptureKind.ReplayReceipt ? "original signed receipt" : "capture";
        // Private captures are meant to leave no trace, so they are not kept in the Recycle Bin.
        var question = item.IsPrivate
            ? $"Permanently delete this private {noun}?"
            : $"Move this {noun} to the Recycle Bin and remove it from the library?";
        var confirm = System.Windows.MessageBox.Show(
            $"{question}{derivativeWarning}{Environment.NewLine}{Environment.NewLine}{item.FilePath}",
            item.Kind == CaptureKind.ReplayReceipt ? "Delete original receipt" : "Delete local capture",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
        {
            SetStatus("Delete canceled.");
            return;
        }

        if (await RemoveCaptureAsync(item) is { } error)
        {
            SetStatus($"Could not complete deletion of {item.FileName}. {error}");
            return;
        }

        if (item.Kind == CaptureKind.ReplayReceipt && !string.IsNullOrWhiteSpace(item.ReceiptId))
        {
            foreach (var derivative in _allCaptures.Where(candidate =>
                candidate.SourceReceiptId?.Equals(item.ReceiptId, StringComparison.OrdinalIgnoreCase) == true))
            {
                derivative.SourceAvailable = false;
            }
        }

        RemoveFromLibrary([item]);
        SetStatus(item.Kind == CaptureKind.ReplayReceipt
            ? $"Moved the original receipt package to the Recycle Bin. {derivatives.Length} derivative(s) were retained and marked source unavailable."
            : item.IsPrivate
                ? $"Deleted private capture: {item.FileName}"
                : $"Moved to the Recycle Bin: {item.FileName}");
    }

    private async Task DeleteLocalCapturesWithConfirmationAsync(IReadOnlyList<CaptureItem> items)
    {
        if (items.Any(item => item.Kind == CaptureKind.ReplayReceipt))
        {
            SetStatus("Replay receipts are deleted one at a time. Select only the receipt to delete it.");
            return;
        }

        var confirm = System.Windows.MessageBox.Show(
            $"Move {items.Count} captures to the Recycle Bin and remove them from the library?",
            "Delete local captures",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
        {
            SetStatus("Delete canceled.");
            return;
        }

        var removed = new List<CaptureItem>();
        foreach (var item in items)
        {
            if (await RemoveCaptureAsync(item) is { } error)
            {
                RemoveFromLibrary(removed);
                SetStatus($"Moved {removed.Count} of {items.Count} captures to the Recycle Bin. Stopped at {item.FileName}. {error}");
                return;
            }

            removed.Add(item);
        }

        RemoveFromLibrary(removed);
        SetStatus($"Moved {removed.Count} captures to the Recycle Bin.");
    }

    private async Task<string?> RemoveCaptureAsync(CaptureItem item)
    {
        try
        {
            await _services.WorkspaceStore.DeleteItemAsync(item, deleteFile: true, recycle: !item.IsPrivate);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            return ex.Message;
        }
    }

    private void RemoveFromLibrary(IReadOnlyCollection<CaptureItem> removed)
    {
        _allCaptures.RemoveAll(existing => removed.Any(item =>
            existing.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) ||
            existing.FilePath.Equals(item.FilePath, StringComparison.OrdinalIgnoreCase)));
        ApplyFilter();
    }

    private static bool ShouldShowShareResultWindow(ShareDestination destination, ShareResult result)
    {
        return ShareService.IsExternalDestination(destination) || !string.IsNullOrWhiteSpace(result.Url);
    }

    private async Task<string?> GenerateShareQrCodeAsync(
        CaptureItem item,
        ShareDestination destination,
        ShareResult result)
    {
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Url))
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(_services.Paths.TempRoot);
            var destinationName = string.Join(
                "-",
                destination.ToString()
                    .Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries))
                .ToLowerInvariant();
            var output = Path.Combine(
                _services.Paths.TempRoot,
                $"{item.Id}-{destinationName}-share-qr.png");
            return await _services.Barcodes.GenerateQrCodeAsync(result.Url, output);
        }
        catch (Exception ex)
        {
            SetStatus($"{result.Message} QR generation failed: {ex.Message}");
            return null;
        }
    }

    private void PickColor()
    {
        var picked = _services.ColorPicker.PickUnderCursor();
        ClipboardInterop.SetText(picked.Hex);
        SetStatus($"Picked color {picked.Display}; hex copied to clipboard.");
    }

    private void OpenPixelRuler()
    {
        var ruler = new PixelRulerWindow
        {
            Owner = this
        };
        ruler.Show();
        SetStatus("Pixel ruler open.");
    }

    private async Task OpenSettingsAsync(string? sectionKey = null)
    {
        SetStatus("Opening settings...");
        var settings = TakeSettingsWindow();
        settings.Owner = this;
        settings.SelectSection(sectionKey);
        try
        {
            if (settings.ShowDialog() != true)
            {
                SetStatus("Settings unchanged.");
                return;
            }

            var wasReplayStatusSubscribed = _replayStatusSubscribed;
            if (wasReplayStatusSubscribed)
            {
                UnsubscribeReplayStatus();
            }

            ReplayReconfigurationResult replayUpdate;
            try
            {
                replayUpdate = await _services.ReconfigureReplayIfNeededAsync();
            }
            finally
            {
                if (wasReplayStatusSubscribed)
                {
                    SubscribeReplayStatus();
                }
            }

            UpdateReplayUi(_services.Replay.GetStatus());
            _services.Tray?.UpdateReplayStatus(_services.Replay.GetStatus());
            SetStatus(replayUpdate.Message);
        }
        finally
        {
            _services.WatchFolders.Restart();
            _services.UploadQueueWorker.Restart();
            _services.OcrIndexWorker.Restart();
            RefreshDiagnostics();
            RefreshWorkspaceSummary();
            QueueSettingsPrewarm();
        }
    }

    private void SubscribeReplayStatus()
    {
        if (_replayStatusSubscribed)
        {
            return;
        }

        _services.Replay.StatusChanged += Replay_StatusChanged;
        _replayStatusSubscribed = true;
    }

    private void UnsubscribeReplayStatus()
    {
        if (!_replayStatusSubscribed)
        {
            return;
        }

        _services.Replay.StatusChanged -= Replay_StatusChanged;
        _replayStatusSubscribed = false;
    }

    private SettingsWindow TakeSettingsWindow()
    {
        if (_prewarmedSettingsWindow is { } settings)
        {
            _prewarmedSettingsWindow = null;
            return settings;
        }

        return new SettingsWindow(_services);
    }

    private void QueueSettingsPrewarm()
    {
        if (_auditMode || _settingsPrewarmQueued || _prewarmedSettingsWindow is not null)
        {
            return;
        }

        _settingsPrewarmQueued = true;
        _ = Dispatcher.BeginInvoke(() =>
        {
            _settingsPrewarmQueued = false;
            if (_prewarmedSettingsWindow is not null)
            {
                return;
            }

            try
            {
                _prewarmedSettingsWindow = new SettingsWindow(_services)
                {
                    Owner = this
                };
                _prewarmedSettingsWindow.Closed += (_, _) =>
                {
                    _prewarmedSettingsWindow = null;
                };
            }
            catch (Exception ex)
            {
                SetStatus($"Settings prewarm failed: {ex.Message}");
            }
        }, DispatcherPriority.ApplicationIdle);
    }

    private void RefreshDiagnostics()
    {
        var snapshot = _services.Diagnostics.GetSnapshot();
        DiagnosticsText.Text =
            $"{snapshot.CaptureEngine}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.RecordingEngine}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.OcrStatus}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.AiStatus}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.PolicyStatus}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.StartupStatus}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.MetadataIndexStatus}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.UploadQueueStatus}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.PrintImportStatus}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.PluginStatus}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.BrowserBridgeStatus}{Environment.NewLine}{Environment.NewLine}" +
            $"{snapshot.SharingStatus}";
    }

    private void SetStatus(string message)
    {
        StatusText.Text = message;
    }

    private static string OcrSummary(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "not indexed";
        }

        var normalized = text.ReplaceLineEndings(" ").Trim();
        return normalized.Length <= 140 ? normalized : $"{normalized[..140]}...";
    }

    private static string OcrValue(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? "n/a" : value;
    }

    private bool IsAiDenied(CaptureItem item)
    {
        if (string.IsNullOrWhiteSpace(item.SourceApp))
        {
            return false;
        }

        return _services.Settings.AiDenylistProcesses
            .Where(rule => !string.IsNullOrWhiteSpace(rule))
            .Select(rule => rule.Trim())
            .Any(rule =>
                item.SourceApp.Equals(rule, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(item.SourceApp).Equals(rule, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsImageFile(string path) => CaptureLibrary.IsImageFile(path);

    private static BitmapImage? LoadPreviewImage(CaptureItem item)
    {
        // Avoid passing a video or a receipt directory to the image decoder.
        var paths = IsImageFile(item.FilePath)
            ? new[] { item.FilePath, item.ThumbnailPath }
            : new[] { item.ThumbnailPath };
        foreach (var path in paths)
        {
            try
            {
                if (File.Exists(path))
                {
                    return ImageInterop.LoadBitmapImage(path);
                }
            }
            catch (Exception ex) when (CaptureFeedbackPolicy.IsRecoverableClipboardCopyFailure(ex) || ex is ArgumentException)
            {
                // Both the original and thumbnail may have been moved or damaged.
            }
        }
        return null;
    }

    /// <summary>
    /// Shows the capture in the preview. Decoding a full-resolution image happens on a worker
    /// thread, is skipped while the workspace is hidden in the tray (it runs when the window is
    /// shown), and is skipped entirely when the same unchanged file is already on screen, so
    /// detail refreshes such as a finished OCR pass do not decode the image again.
    /// </summary>
    private void ShowPreview(CaptureItem item)
    {
        var key = PreviewKey(item);
        if (key is not null && key == _previewKey)
        {
            ConfigurePreviewLiveText(item);
            return;
        }

        var version = ++_previewLoadVersion;
        _previewKey = null;
        PreviewImage.Source = null;
        ConfigurePreviewLiveText(item);
        if (!IsVisible)
        {
            _pendingPreviewItem = item;
            return;
        }

        _pendingPreviewItem = null;
        _previewKey = key;
        _ = LoadPreviewAsync(item, version);
    }

    private async Task LoadPreviewAsync(CaptureItem item, int version)
    {
        BitmapSource? image = null;
        try
        {
            image = await Task.Run(() => LoadPreviewImage(item));
        }
        catch (Exception ex)
        {
            // Nothing awaits this load, so any decode failure just leaves the preview empty.
            StartupTrace.Write($"Preview could not be loaded for {item.FileName}: {ex.Message}");
        }

        if (version != _previewLoadVersion)
        {
            return;
        }

        if (image is null)
        {
            // Retry on the next selection instead of remembering a failed load as current.
            _previewKey = null;
        }

        PreviewImage.Source = image;
        PreviewHint.Text = image is null ? $"Preview unavailable · {item.FileName}" : item.FileName;
        ConfigurePreviewLiveText(item);
    }

    private void ClearPreview()
    {
        _previewLoadVersion++;
        _previewKey = null;
        _pendingPreviewItem = null;
        PreviewImage.Source = null;
    }

    private static string? PreviewKey(CaptureItem item)
    {
        try
        {
            var info = new FileInfo(item.FilePath);
            return info.Exists
                ? $"{item.Id}|{info.FullName}|{info.LastWriteTimeUtc.Ticks}|{info.Length}"
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private void MainWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible || _pendingPreviewItem is not { } pending)
        {
            return;
        }

        _pendingPreviewItem = null;
        if (ReferenceEquals(CaptureList.SelectedItem, pending))
        {
            ShowPreview(pending);
        }
    }

    /// <summary>
    /// Sizes the preview surface to the displayed bitmap's pixels and decides whether live text
    /// is safe. LoadPreviewImage can silently fall back to the thumbnail, whose pixels no longer
    /// line up with the stored OCR word boxes — the dimension check catches exactly that.
    /// </summary>
    private void ConfigurePreviewLiveText(CaptureItem item)
    {
        ClearPreviewTextOverlay();
        if (PreviewImage.Source is BitmapSource source)
        {
            PreviewSurface.Width = source.PixelWidth;
            PreviewSurface.Height = source.PixelHeight;
            _previewLiveTextEnabled = source.PixelWidth == item.Width &&
                source.PixelHeight == item.Height &&
                IsImageFile(item.FilePath);
        }
        else
        {
            PreviewSurface.Width = double.NaN;
            PreviewSurface.Height = double.NaN;
            _previewLiveTextEnabled = false;
        }

        PreviewTextOverlay.Cursor = _previewLiveTextEnabled
            ? System.Windows.Input.Cursors.IBeam
            : System.Windows.Input.Cursors.Arrow;
    }

    private void PreviewTextOverlay_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_previewLiveTextEnabled || CaptureList.SelectedItem is not CaptureItem item)
        {
            return;
        }

        if (item.OcrWords.Count == 0)
        {
            if (item.OcrRecognizedAt is null)
            {
                EnsurePreviewOcr(item);
            }
            else
            {
                SetStatus("No selectable text found. Use Extract text to run OCR again.");
            }
            return;
        }

        _previewSelectionItem = item;
        _previewSelectionStart = e.GetPosition(PreviewTextOverlay);
        ClearPreviewTextOverlay();
        _previewSelectionRectangle = CreatePreviewOverlayRectangle(
            System.Windows.Media.Color.FromRgb(0x7F, 0xE0, 0xFF),
            "Live text selection");
        PreviewTextOverlay.Children.Add(_previewSelectionRectangle);
        PreviewTextOverlay.CaptureMouse();
    }

    private void PreviewTextOverlay_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_previewSelectionStart is not { } start ||
            _previewSelectionRectangle is null ||
            e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
        {
            return;
        }

        var current = e.GetPosition(PreviewTextOverlay);
        System.Windows.Controls.Canvas.SetLeft(_previewSelectionRectangle, Math.Min(start.X, current.X));
        System.Windows.Controls.Canvas.SetTop(_previewSelectionRectangle, Math.Min(start.Y, current.Y));
        _previewSelectionRectangle.Width = Math.Abs(current.X - start.X);
        _previewSelectionRectangle.Height = Math.Abs(current.Y - start.Y);
    }

    private void PreviewTextOverlay_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_previewSelectionStart is not { } start)
        {
            return;
        }

        PreviewTextOverlay.ReleaseMouseCapture();
        _previewSelectionStart = null;
        var end = e.GetPosition(PreviewTextOverlay);
        ClearPreviewTextOverlay();
        var item = _previewSelectionItem;
        _previewSelectionItem = null;

        // The drag's coordinates live in the pixel space of the item it started on. If arrow-key
        // navigation switched the selection mid-drag, resolving against the new item would copy
        // the wrong text — abandon the gesture instead.
        if (item is null || !ReferenceEquals(CaptureList.SelectedItem, item))
        {
            return;
        }

        var selection = OcrWordSelectionService.Resolve(
            item.OcrWords,
            Math.Min(start.X, end.X),
            Math.Min(start.Y, end.Y),
            Math.Abs(end.X - start.X),
            Math.Abs(end.Y - start.Y));
        if (selection.Words.Count == 0)
        {
            return;
        }

        try
        {
            ClipboardInterop.SetText(selection.Text);
            SetStatus($"Copied {selection.Words.Count} word(s) from the preview.");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            SetStatus("The clipboard was busy; the selected text was not copied.");
            return;
        }

        FlashPreviewWords(selection.Words);
    }

    /// <summary>One background OCR pass for a not-yet-indexed item the user tried to select in.</summary>
    private async void EnsurePreviewOcr(CaptureItem item)
    {
        if (!_previewOcrInFlight.Add(item.Id))
        {
            return;
        }

        try
        {
            SetStatus("Recognizing text in the capture...");
            if (await RecognizeAndStoreOcrAsync(item, copyText: false) && ReferenceEquals(CaptureList.SelectedItem, item))
            {
                ConfigurePreviewLiveText(item);
                SetStatus(item.OcrWords.Count > 0
                    ? "Text recognized. Drag over the preview to copy it."
                    : "No text was recognized in this capture.");
            }
        }
        finally
        {
            _previewOcrInFlight.Remove(item.Id);
        }
    }

    private void FlashPreviewWords(IReadOnlyList<OcrRecognizedWord> words)
    {
        var tone = System.Windows.Media.Color.FromRgb(0xFF, 0xBE, 0x5C);
        foreach (var word in words)
        {
            var overlay = CreatePreviewOverlayRectangle(tone, $"Copied text: {word.Text}");
            overlay.Width = Math.Max(1, word.Width + 4);
            overlay.Height = Math.Max(1, word.Height + 4);
            System.Windows.Controls.Canvas.SetLeft(overlay, word.X - 2);
            System.Windows.Controls.Canvas.SetTop(overlay, word.Y - 2);
            PreviewTextOverlay.Children.Add(overlay);
            _previewFlashOverlays.Add(overlay);
        }

        _previewFlashTimer?.Stop();
        _previewFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _previewFlashTimer.Tick += (_, _) => ClearPreviewTextOverlay();
        _previewFlashTimer.Start();
    }

    private System.Windows.Shapes.Rectangle CreatePreviewOverlayRectangle(
        System.Windows.Media.Color tone,
        string automationName)
    {
        var stroke = new System.Windows.Media.SolidColorBrush(tone);
        var fill = new System.Windows.Media.SolidColorBrush(tone) { Opacity = 0.18 };
        stroke.Freeze();
        fill.Freeze();
        var surfaceWidth = PreviewSurface.Width;
        var rectangle = new System.Windows.Shapes.Rectangle
        {
            Stroke = stroke,
            // Width is NaN when no bitmap is displayed; Math.Max would propagate it into the
            // stroke and silently hide the rectangle.
            StrokeThickness = double.IsNaN(surfaceWidth) ? 2d : Math.Max(2d, surfaceWidth / 800d),
            StrokeDashArray = [4d, 3d],
            Fill = fill,
            IsHitTestVisible = false
        };
        System.Windows.Automation.AutomationProperties.SetName(rectangle, automationName);
        return rectangle;
    }

    private void ClearPreviewTextOverlay()
    {
        _previewFlashTimer?.Stop();
        _previewFlashTimer = null;
        _previewFlashOverlays.Clear();
        _previewSelectionRectangle = null;
        PreviewTextOverlay.Children.Clear();
    }

    private static string MergeSensitiveScanNote(string? notes, string scanNote)
    {
        return MergePrefixedNote(notes, SensitiveScanNotePrefix, scanNote);
    }

    private static string MergePrefixedNote(string? notes, string prefix, string note)
    {
        var lines = (notes ?? string.Empty)
            .ReplaceLineEndings(Environment.NewLine)
            .Split(Environment.NewLine, StringSplitOptions.None)
            .Where(line => !line.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        lines.Add(note);
        return string.Join(Environment.NewLine, lines);
    }

    private void Service_StatusChanged(object? sender, string message)
    {
        Dispatcher.Invoke(() =>
        {
            SetStatus(message);
            if (sender is UploadQueueWorkerService)
            {
                _ = RefreshUploadQueueAsync();
                RefreshDiagnostics();
            }
        });
    }

    private void Automation_CaptureImported(object? sender, CaptureItem item)
    {
        Dispatcher.Invoke(() => AddCaptureToLibrary(item));
    }

    /// <summary>
    /// Copies background OCR results onto the in-memory item. Unlike an import, indexing must
    /// never steal the selection or reorder the list — the user did not ask for anything.
    /// </summary>
    private void OcrIndexWorker_ItemIndexed(object? sender, CaptureItem indexed)
    {
        Dispatcher.Invoke(() =>
        {
            var existing = _allCaptures.FirstOrDefault(item =>
                item.Id.Equals(indexed.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                return;
            }

            existing.OcrText = indexed.OcrText;
            existing.OcrLanguageTag = indexed.OcrLanguageTag;
            existing.OcrRecognizedAt = indexed.OcrRecognizedAt;
            existing.OcrWords = indexed.OcrWords;
            existing.Notes = indexed.Notes;
            RefreshMetadata(existing);
        });
    }

    private void StepRecorder_StepCaptured(object? sender, StepRecordingStep step)
    {
        Dispatcher.Invoke(() =>
        {
            var item = _services.WorkspaceStore.Load()
                .FirstOrDefault(item => item.Id.Equals(step.CaptureItemId, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                return;
            }

            AddCaptureToLibrary(item);
        });
    }
}
