using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskSplit.Core.Contracts;
using Microsoft.Win32;

namespace DeskSplit.App;

/// <summary>
/// Lightweight, hardware-accelerated local media player owned by DeskSplit so Windows
/// can exclude it from screen capture via documented WDA_EXCLUDEFROMCAPTURE without
/// impacting game performance or injecting into third-party players.
/// </summary>
public partial class PrivatePlayerWindow : Window
{
    private static readonly SolidColorBrush GreenBadgeBackground = CreateFrozenBrush(0xDC, 0xFC, 0xE7);
    private static readonly SolidColorBrush GreenBadgeBorder = CreateFrozenBrush(0x86, 0xEF, 0xAC);
    private static readonly SolidColorBrush GreenBadgeForeground = CreateFrozenBrush(0x16, 0x65, 0x34);

    private static readonly SolidColorBrush AmberBadgeBackground = CreateFrozenBrush(0xFE, 0xF3, 0xC7);
    private static readonly SolidColorBrush AmberBadgeBorder = CreateFrozenBrush(0xFC, 0xD3, 0x4D);
    private static readonly SolidColorBrush AmberBadgeForeground = CreateFrozenBrush(0x92, 0x40, 0x0E);

    private readonly IVirtualDesktopService _virtualDesktopService;
    private readonly IDeskSplitLogger _logger;
    private readonly DispatcherTimer _positionTimer;

    private nint _hwnd;
    private bool _isInitialized;
    private bool _isPlaying;
    private bool _hasMediaLoaded;
    private bool _isUserScrubbing;
    private bool _suppressSeekValueChanged;
    private TimeSpan _mediaDuration = TimeSpan.Zero;

    public PrivatePlayerWindow(IVirtualDesktopService virtualDesktopService, IDeskSplitLogger logger)
    {
        _virtualDesktopService = virtualDesktopService ?? throw new ArgumentNullException(nameof(virtualDesktopService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        InitializeComponent();

        _positionTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _positionTimer.Tick += OnPositionTimerTick;

        SeekSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnSeekDragStarted));
        SeekSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnSeekDragCompleted));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        _isInitialized = true;

        Topmost = AlwaysOnTopCheckBox.IsChecked == true;
        ApplyCaptureExclusion();
    }

    protected override void OnClosed(EventArgs e)
    {
        _positionTimer.Stop();
        _positionTimer.Tick -= OnPositionTimerTick;
        _isPlaying = false;
        _hasMediaLoaded = false;

        try
        {
            MediaPlayer.Stop();
            MediaPlayer.Close();
            MediaPlayer.Source = null;
        }
        catch (Exception ex)
        {
            _logger.Warning("PrivatePlayer", $"Error releasing MediaElement on close: {ex.Message}");
        }

        base.OnClosed(e);
    }

    private void ApplyCaptureExclusion()
    {
        if (!_isInitialized || _hwnd == 0)
        {
            return;
        }

        bool exclude = HideFromCaptureCheckBox.IsChecked == true;
        OperationResult result = _virtualDesktopService.SetOwnWindowExcludeFromCapture(_hwnd, exclude);

        if (exclude)
        {
            if (result.Success)
            {
                SetCaptureBadge(
                    isProtected: true,
                    "✓ Hidden from Screen Capture (Phone won't see this window)");
                _logger.Info("PrivatePlayer", "Capture exclusion enabled (WDA_EXCLUDEFROMCAPTURE).");
            }
            else
            {
                SetCaptureBadge(
                    isProtected: false,
                    $"⚠ Capture hiding unavailable: {result.Message}");
                _logger.Warning("PrivatePlayer", $"Failed to enable capture exclusion: {result.Message}");
            }
        }
        else
        {
            if (result.Success)
            {
                SetCaptureBadge(
                    isProtected: false,
                    "⚠ Visible to Screen Capture — check \"Hide From Screen Capture\" to hide from phone");
                _logger.Info("PrivatePlayer", "Capture exclusion disabled by user.");
            }
            else
            {
                SetCaptureBadge(
                    isProtected: false,
                    $"⚠ {result.Message}");
            }
        }
    }

    private void SetCaptureBadge(bool isProtected, string text)
    {
        CaptureStatusBadge.Background = isProtected ? GreenBadgeBackground : AmberBadgeBackground;
        CaptureStatusBadge.BorderBrush = isProtected ? GreenBadgeBorder : AmberBadgeBorder;
        CaptureStatusText.Foreground = isProtected ? GreenBadgeForeground : AmberBadgeForeground;
        CaptureStatusText.Text = text;
    }

    private void OnOpenVideoClick(object sender, RoutedEventArgs e)
    {
        OpenVideoFile();
    }

    private void OpenVideoFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open Video or Audio File",
            Filter = "Video & Audio Files|*.mp4;*.m4v;*.mov;*.wmv;*.avi;*.mkv;*.mp3;*.wav;*.aac|All Files|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        HideErrorBanner();

        try
        {
            _positionTimer.Stop();
            _isPlaying = false;
            if (_hasMediaLoaded)
            {
                MediaPlayer.Stop();
                MediaPlayer.Close();
            }

            _mediaDuration = TimeSpan.Zero;
            SetSeekValueSilently(0);
            SeekSlider.Maximum = 1;
            SeekSlider.IsEnabled = false;
            UpdateTimeLabel(TimeSpan.Zero, TimeSpan.Zero);

            MediaPlayer.Volume = Math.Clamp(VolumeSlider.Value / 100.0, 0.0, 1.0);
            MediaPlayer.Source = new Uri(dialog.FileName, UriKind.Absolute);

            _hasMediaLoaded = true;
            EmptyStateOverlay.Visibility = Visibility.Collapsed;
            LoadedFileText.Text = Path.GetFileName(dialog.FileName);
            StopButton.IsEnabled = true;

            StartPlayback();
            _logger.Info("PrivatePlayer", $"Opened media file: {Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex)
        {
            _logger.Error("PrivatePlayer", "Failed to open media file.", ex);
            ShowErrorBanner(
                "Could not open the selected file",
                $"Windows reported: {ex.Message}\n\n" +
                "Supported formats depend on installed Windows Media Foundation codecs (MP4 H.264/AAC works out of the box). For exotic MKV/HEVC tracks, try an MP4 file or use VLC on a 2nd screen / HDMI dummy plug.");
        }
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (!_hasMediaLoaded || MediaPlayer.Source is null)
        {
            OpenVideoFile();
            return;
        }

        if (_isPlaying)
        {
            PausePlayback();
        }
        else
        {
            StartPlayback();
        }
    }

    private void OnStopClick(object sender, RoutedEventArgs e)
    {
        StopPlayback();
    }

    private void StartPlayback()
    {
        if (!_hasMediaLoaded || MediaPlayer.Source is null)
        {
            return;
        }

        MediaPlayer.Play();
        _isPlaying = true;
        PlayPauseButton.Content = "Pause";
        _positionTimer.Start();
    }

    private void PausePlayback()
    {
        _positionTimer.Stop();
        MediaPlayer.Pause();
        _isPlaying = false;
        PlayPauseButton.Content = "Play";
    }

    private void StopPlayback()
    {
        _positionTimer.Stop();
        MediaPlayer.Stop();
        _isPlaying = false;
        PlayPauseButton.Content = "Play";
        SetSeekValueSilently(0);
        UpdateTimeLabel(TimeSpan.Zero, _mediaDuration);
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        HideErrorBanner();
        EmptyStateOverlay.Visibility = Visibility.Collapsed;

        if (MediaPlayer.NaturalDuration.HasTimeSpan)
        {
            _mediaDuration = MediaPlayer.NaturalDuration.TimeSpan;
            SeekSlider.Maximum = Math.Max(1.0, _mediaDuration.TotalSeconds);
            SeekSlider.IsEnabled = true;
        }
        else
        {
            _mediaDuration = TimeSpan.Zero;
            SeekSlider.Maximum = 1.0;
            SeekSlider.IsEnabled = false;
        }

        UpdateTimeLabel(MediaPlayer.Position, _mediaDuration);
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        _positionTimer.Stop();
        MediaPlayer.Stop();
        _isPlaying = false;
        PlayPauseButton.Content = "Play";
        SetSeekValueSilently(0);
        UpdateTimeLabel(TimeSpan.Zero, _mediaDuration);
    }

    private void OnMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        _positionTimer.Stop();
        _isPlaying = false;
        _hasMediaLoaded = false;
        PlayPauseButton.Content = "Play";
        StopButton.IsEnabled = false;
        SeekSlider.IsEnabled = false;
        SetSeekValueSilently(0);
        UpdateTimeLabel(TimeSpan.Zero, TimeSpan.Zero);
        EmptyStateOverlay.Visibility = Visibility.Visible;

        string detailReason = e.ErrorException?.Message ?? "Unsupported video/audio codec or damaged file.";
        _logger.Warning("PrivatePlayer", $"Media playback failed: {detailReason}");

        ShowErrorBanner(
            "Windows' built-in player could not decode this file",
            $"Details: {detailReason}\n\n" +
            "Why this happens: DeskSplit's Capture-Hidden Private Player uses Windows' native hardware-accelerated Media Foundation engine (no extra CPU load), which supports standard MP4 (H.264/AAC), WMV, MOV, MP3, and WAV out of the box. " +
            "Exotic formats (some MKV, HEVC/H.265, or DTS audio files) may need the free Microsoft video extensions from the Microsoft Store, or you can play them in VLC on a 2nd screen / HDMI dummy plug.");
    }

    private void OnPositionTimerTick(object? sender, EventArgs e)
    {
        if (!_isPlaying || _isUserScrubbing || !MediaPlayer.NaturalDuration.HasTimeSpan)
        {
            return;
        }

        TimeSpan position = MediaPlayer.Position;
        double seconds = Math.Clamp(position.TotalSeconds, 0, SeekSlider.Maximum);
        SetSeekValueSilently(seconds);
        UpdateTimeLabel(position, _mediaDuration);
    }

    private void OnSeekDragStarted(object sender, DragStartedEventArgs e)
    {
        _isUserScrubbing = true;
    }

    private void OnSeekDragCompleted(object sender, DragCompletedEventArgs e)
    {
        CommitUserSeek();
    }

    private void OnSeekSliderMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isUserScrubbing = true;
    }

    private void OnSeekSliderMouseUp(object sender, MouseButtonEventArgs e)
    {
        CommitUserSeek();
    }

    private void OnSeekSliderLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isUserScrubbing)
        {
            CommitUserSeek();
        }
    }

    private void OnSeekSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSeekValueChanged || !_hasMediaLoaded || !MediaPlayer.NaturalDuration.HasTimeSpan)
        {
            return;
        }

        var targetPosition = TimeSpan.FromSeconds(Math.Clamp(e.NewValue, 0, _mediaDuration.TotalSeconds));
        UpdateTimeLabel(targetPosition, _mediaDuration);

        if (!_isUserScrubbing)
        {
            MediaPlayer.Position = targetPosition;
        }
    }

    private void CommitUserSeek()
    {
        if (!_isUserScrubbing)
        {
            return;
        }

        _isUserScrubbing = false;

        if (!_hasMediaLoaded || !MediaPlayer.NaturalDuration.HasTimeSpan)
        {
            return;
        }

        var targetPosition = TimeSpan.FromSeconds(Math.Clamp(SeekSlider.Value, 0, _mediaDuration.TotalSeconds));
        MediaPlayer.Position = targetPosition;
        UpdateTimeLabel(targetPosition, _mediaDuration);
    }

    private void SetSeekValueSilently(double seconds)
    {
        _suppressSeekValueChanged = true;
        try
        {
            SeekSlider.Value = Math.Clamp(seconds, SeekSlider.Minimum, SeekSlider.Maximum);
        }
        finally
        {
            _suppressSeekValueChanged = false;
        }
    }

    private void OnVolumeSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double percent = Math.Clamp(Math.Round(e.NewValue), 0, 100);
        if (VolumePercentText is not null)
        {
            VolumePercentText.Text = $"{(int)percent}%";
        }

        if (MediaPlayer is not null)
        {
            MediaPlayer.Volume = percent / 100.0;
        }
    }

    private void OnAlwaysOnTopChanged(object sender, RoutedEventArgs e)
    {
        Topmost = AlwaysOnTopCheckBox.IsChecked == true;
    }

    private void OnHideFromCaptureChanged(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _hwnd == 0)
        {
            return;
        }

        ApplyCaptureExclusion();
    }

    private void OnRouteAudioClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:apps-volume")
            {
                UseShellExecute = true
            });
            _logger.Info("PrivatePlayer", "Opened Windows App Volume and Device Preferences (ms-settings:apps-volume).");
        }
        catch (Exception ex)
        {
            _logger.Error("PrivatePlayer", "Failed to open ms-settings:apps-volume.", ex);
            ShowErrorBanner(
                "Could not open Windows Sound Mixer automatically",
                $"Error: {ex.Message}\n\nYou can open it manually via Windows Settings -> System -> Sound -> Volume mixer, then set DeskSplit to your Headphones.");
        }
    }

    private void OnDismissErrorClick(object sender, RoutedEventArgs e)
    {
        HideErrorBanner();
    }

    private void ShowErrorBanner(string title, string detail)
    {
        MediaErrorTitleText.Text = title;
        MediaErrorDetailText.Text = detail;
        MediaErrorBanner.Visibility = Visibility.Visible;
    }

    private void HideErrorBanner()
    {
        MediaErrorBanner.Visibility = Visibility.Collapsed;
    }

    private void UpdateTimeLabel(TimeSpan current, TimeSpan total)
    {
        TimeLabel.Text = $"{FormatDuration(current)} / {FormatDuration(total)}";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return duration.TotalHours >= 1.0
            ? duration.ToString(@"hh\:mm\:ss")
            : duration.ToString(@"mm\:ss");
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
