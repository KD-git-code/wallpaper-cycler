using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using WallpaperCycle.Services;
using Forms = System.Windows.Forms;

namespace WallpaperCycle.Views;

internal sealed class WallpaperListItem : INotifyPropertyChanged
{
    private BitmapImage? _thumbnail;

    public required string Path { get; init; }
    public required string Name { get; init; }

    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value))
                return;
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class BucketImageItem
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public bool IsIncluded { get; set; }
}

internal partial class SettingsWindow : Window
{
    private const int ThumbnailDecodeWidth = 96;
    private const string AllWallpapersLabel = "All Wallpapers";
    private static readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, BitmapImage Thumbnail)> ThumbnailCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly WallpaperScheduler _scheduler;
    private bool _suppressChipSync;
    private bool _suppressBucketSync;
    private bool _suppressBucketCheckSync;
    private DateTime _popupClosedUtc;
    private bool _previewAnimating;
    private bool _isClosed;
    private string? _displayedPreviewPath;
    private UpdateInfo? _availableUpdate;
    private CancellationTokenSource? _thumbnailLoadCts;
    private readonly ObservableCollection<WallpaperListItem> _listItems = new();
    private readonly ObservableCollection<BucketImageItem> _bucketImageItems = new();

    public SettingsWindow(WallpaperScheduler scheduler)
    {
        _scheduler = scheduler;
        InitializeComponent();
        WallpaperList.ItemsSource = _listItems;
        BucketImagesList.ItemsSource = _bucketImageItems;
        InitializeChoiceBoxes();
        SelectorPopup.Closed += SelectorPopup_Closed;
        LoadFromSettings();
        RestoreWindowPlacement();
        RefreshCurrentPreview(_scheduler.Settings.LastWallpaperPath);
        _scheduler.AnimationStarted += OnSchedulerAnimationStarted;
        Closed += OnClosed;
    }

    private void InitializeChoiceBoxes()
    {
        TransitionTypeBox.ItemsSource = Enum.GetValues<TransitionType>();
        TransitionOriginBox.ItemsSource = Enum.GetValues<TransitionOrigin>();
        GalleryStyleBox.ItemsSource = new[]
        {
            new KeyValuePair<GalleryStyle, string>(GalleryStyle.Slideshow, "Slideshow Carousel"),
            new KeyValuePair<GalleryStyle, string>(GalleryStyle.Grid, "Searchable Grid")
        };
        GalleryStyleBox.DisplayMemberPath = "Value";
        GalleryStyleBox.SelectedValuePath = "Key";
    }

    public void UpdateStatus(SchedulerStatus status)
    {
        var next = status.NextChangeLocal is { } time
            ? " Next change at " + time.ToString("t") + "."
            : string.Empty;
        var file = string.IsNullOrWhiteSpace(status.CurrentWallpaper)
            ? "none"
            : Path.GetFileName(status.CurrentWallpaper);
        StatusText.Text = status.Message + next + " Current: " + file;

        UpdateFolderFeedback(status.WallpaperCount, FolderBox.Text);
        UpdatePinUi(status.IsPinned);
        RefreshCurrentPreview(status.CurrentWallpaper);
    }

    private void LoadFromSettings()
    {
        var s = _scheduler.Settings;
        FolderBox.Text = s.WallpaperFolder;
        IntervalSlider.Value = s.IntervalMinutes;
        DurationSlider.Value = s.AnimationDurationMs;
        TransitionTypeBox.SelectedItem = s.TransitionType;
        TransitionOriginBox.SelectedItem = s.TransitionOrigin;
        WipeAngleSlider.Value = s.WipeAngleDegrees;
        WipeAngleLabel.Text = $"{(int)Math.Round(s.WipeAngleDegrees)}°";
        UpdateWipeAngleVisibility(s.TransitionType);
        IndependentMonitorsBox.IsChecked = s.IndependentMonitors;
        GalleryStyleBox.SelectedValue = s.GalleryStyle;
        FullscreenBox.IsChecked = s.PauseOnFullscreen;
        PauseOnBatteryBox.IsChecked = s.PauseOnBattery;
        ShuffleBox.IsChecked = s.Shuffle;
        GlobalHotkeysBox.IsChecked = s.GlobalHotkeysEnabled;
        StartupBox.IsChecked = s.StartWithWindows;
        IntervalLabel.Text = s.IntervalMinutes + " min";
        DurationLabel.Text = (s.AnimationDurationMs / 1000.0).ToString("0.00") + " s";
        SyncChipsFromInterval(s.IntervalMinutes);
        RefreshBucketSelector();
        UpdateFolderFeedback(CountImagesInFolder(s.WallpaperFolder), s.WallpaperFolder);
        UpdatePinUi(s.IsPinned);
    }

    private void TransitionTypeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TransitionTypeBox.SelectedItem is TransitionType type)
            UpdateWipeAngleVisibility(type);
    }

    private void UpdateWipeAngleVisibility(TransitionType type)
    {
        if (WipeAnglePanel is null) return;
        WipeAnglePanel.Visibility = type is TransitionType.Wipe or TransitionType.Wave
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void WipeAngle_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (WipeAngleLabel is null) return;
        WipeAngleLabel.Text = $"{(int)Math.Round(e.NewValue)}°";
    }

    private void Interval_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IntervalLabel is null) return;
        var mins = (int)e.NewValue;
        IntervalLabel.Text = mins + " min";
        if (!_suppressChipSync)
            SyncChipsFromInterval(mins);
    }

    private void Duration_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DurationLabel is null) return;
        DurationLabel.Text = (e.NewValue / 1000.0).ToString("0.00") + " s";
    }

    private void ChipTest_Click(object sender, RoutedEventArgs e)
    {
        _suppressChipSync = true;
        ChipTest.IsChecked = true;
        ChipDaily.IsChecked = false;
        IntervalSlider.Value = 1;
        _suppressChipSync = false;
    }

    private void ChipDaily_Click(object sender, RoutedEventArgs e)
    {
        _suppressChipSync = true;
        ChipDaily.IsChecked = true;
        ChipTest.IsChecked = false;
        IntervalSlider.Value = 35;
        _suppressChipSync = false;
    }

    private void SyncChipsFromInterval(int minutes)
    {
        ChipTest.IsChecked = minutes == 1;
        ChipDaily.IsChecked = minutes == 35;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "Choose the folder that contains wallpaper images",
            SelectedPath = Directory.Exists(FolderBox.Text) ? FolderBox.Text : @"C:\Wallpapers",
            UseDescriptionForTitle = true
        };
        if (dialog.ShowDialog() == Forms.DialogResult.OK)
        {
            FolderBox.Text = dialog.SelectedPath;
            UpdateFolderFeedback(CountImagesInFolder(dialog.SelectedPath), dialog.SelectedPath);
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        var path = FolderBox.Text.Trim();
        UpdateFolderFeedback(CountImagesInFolder(path), path);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var s = _scheduler.Settings;
        var folder = FolderBox.Text.Trim();
        FolderBox.Text = folder;
        s.WallpaperFolder = folder;
        s.IntervalMinutes = (int)IntervalSlider.Value;
        s.AnimationDurationMs = (int)DurationSlider.Value;
        if (TransitionTypeBox.SelectedItem is TransitionType transitionType)
            s.TransitionType = transitionType;
        if (TransitionOriginBox.SelectedItem is TransitionOrigin transitionOrigin)
            s.TransitionOrigin = transitionOrigin;
        s.WipeAngleDegrees = WipeAngleSlider.Value;
        s.IndependentMonitors = IndependentMonitorsBox.IsChecked == true;
        if (GalleryStyleBox.SelectedValue is GalleryStyle galleryStyle)
            s.GalleryStyle = galleryStyle;
        s.PauseOnFullscreen = FullscreenBox.IsChecked == true;
        s.PauseOnBattery = PauseOnBatteryBox.IsChecked == true;
        s.Shuffle = ShuffleBox.IsChecked == true;
        s.GlobalHotkeysEnabled = GlobalHotkeysBox.IsChecked == true;
        s.StartWithWindows = StartupBox.IsChecked == true;
        PersistWindowPlacement(s);
        _scheduler.ApplySettings();
        RefreshBucketSelector();
        UpdateFolderFeedback(CountImagesInFolder(s.WallpaperFolder), s.WallpaperFolder);
    }

    private async void Previous_Click(object sender, RoutedEventArgs e)
    {
        PreviousButton.IsEnabled = false;
        try
        {
            await _scheduler.PreviousAsync();
        }
        finally
        {
            if (!_isClosed)
                PreviousButton.IsEnabled = true;
        }
    }

    private void OpenGallery_Click(object sender, RoutedEventArgs e)
    {
        if (GalleryStyleBox.SelectedValue is GalleryStyle galleryStyle)
            _scheduler.Settings.GalleryStyle = galleryStyle;
        new GalleryWindow(_scheduler).Show();
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        UpdateStatusText.Text = "Checking for updates…";
        try
        {
            var info = await UpdateChecker.CheckForUpdateAsync();
            if (_isClosed) return;

            if (info is not null)
            {
                _availableUpdate = info;
                UpdateStatusText.Text = $"Update available: {info.TagName}";
                InstallUpdateButton.Visibility = info.InstallerUrl is not null
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            else
            {
                _availableUpdate = null;
                UpdateStatusText.Text = "You are up to date.";
            }
        }
        catch
        {
            if (!_isClosed)
                UpdateStatusText.Text = "Could not check for updates.";
        }
        finally
        {
            if (!_isClosed)
                CheckUpdatesButton.IsEnabled = true;
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null) return;
        InstallUpdateButton.IsEnabled = false;
        CheckUpdatesButton.IsEnabled = false;
        try
        {
            var progress = new Progress<double>(p =>
            {
                if (!_isClosed)
                    UpdateStatusText.Text = $"Downloading update… {Math.Clamp(p * 100, 0, 100):0}%";
            });
            await UpdateChecker.DownloadAndInstallAsync(_availableUpdate, progress);
            if (!_isClosed)
                UpdateStatusText.Text = "Launching installer…";
        }
        catch
        {
            if (!_isClosed)
            {
                UpdateStatusText.Text = "Failed to download or launch the update.";
                InstallUpdateButton.IsEnabled = true;
                CheckUpdatesButton.IsEnabled = true;
            }
        }
    }

    private void RefreshBucketSelector()
    {
        if (BucketBox is null) return;
        _suppressBucketSync = true;
        try
        {
            var names = new List<string> { AllWallpapersLabel };
            foreach (var bucket in _scheduler.Settings.Buckets)
            {
                if (!string.IsNullOrWhiteSpace(bucket.Name))
                    names.Add(bucket.Name);
            }

            BucketBox.ItemsSource = names;

            var active = _scheduler.Settings.ActiveBucketName;
            var match = string.IsNullOrWhiteSpace(active)
                ? AllWallpapersLabel
                : names.FirstOrDefault(n => string.Equals(n, active, StringComparison.OrdinalIgnoreCase)) ?? AllWallpapersLabel;

            BucketBox.SelectedItem = match;
            UpdateBucketControls(GetActiveBucket());
        }
        finally
        {
            _suppressBucketSync = false;
        }
    }

    private WallpaperBucket? GetActiveBucket()
    {
        var active = _scheduler.Settings.ActiveBucketName;
        if (string.IsNullOrWhiteSpace(active))
            return null;
        return _scheduler.Settings.Buckets.FirstOrDefault(
            b => string.Equals(b.Name, active, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateBucketControls(WallpaperBucket? bucket)
    {
        var hasBucket = bucket is not null;
        DeleteBucketButton.IsEnabled = hasBucket;
        ManageBucketButton.IsEnabled = hasBucket;

        if (!hasBucket)
        {
            BucketImagesPanel.Visibility = Visibility.Collapsed;
            BucketInfoText.Text = "Using all images in the wallpaper folder.";
        }
        else
        {
            BucketInfoText.Text = $"{bucket!.Paths.Count} image(s) in \"{bucket.Name}\".";
            if (BucketImagesPanel.Visibility == Visibility.Visible)
                PopulateBucketImages(bucket);
        }
    }

    private void BucketBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBucketSync || BucketBox.SelectedItem is not string selected)
            return;

        var nextName = string.Equals(selected, AllWallpapersLabel, StringComparison.Ordinal)
            ? null
            : selected;
        _scheduler.SetActiveBucket(nextName);
        UpdateBucketControls(GetActiveBucket());
    }

    private void NewBucket_Click(object sender, RoutedEventArgs e)
    {
        NewBucketPanel.Visibility = NewBucketPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (NewBucketPanel.Visibility == Visibility.Visible)
        {
            NewBucketNameBox.Text = string.Empty;
            NewBucketNameBox.Focus();
        }
    }

    private void CancelNewBucket_Click(object sender, RoutedEventArgs e)
    {
        NewBucketPanel.Visibility = Visibility.Collapsed;
        NewBucketNameBox.Text = string.Empty;
    }

    private void CreateBucket_Click(object sender, RoutedEventArgs e)
    {
        var name = NewBucketNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.Equals(name, AllWallpapersLabel, StringComparison.OrdinalIgnoreCase))
            return;

        var existing = _scheduler.Settings.Buckets.FirstOrDefault(
            b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new WallpaperBucket { Name = name };
            _scheduler.Settings.Buckets.Add(existing);
        }

        NewBucketPanel.Visibility = Visibility.Collapsed;
        NewBucketNameBox.Text = string.Empty;
        _scheduler.SetActiveBucket(existing.Name);
        RefreshBucketSelector();
        BucketImagesPanel.Visibility = Visibility.Visible;
        PopulateBucketImages(existing);
    }

    private void DeleteBucket_Click(object sender, RoutedEventArgs e)
    {
        var bucket = GetActiveBucket();
        if (bucket is null) return;

        _scheduler.Settings.Buckets.Remove(bucket);
        _scheduler.SetActiveBucket(null);
        BucketImagesPanel.Visibility = Visibility.Collapsed;
        RefreshBucketSelector();
    }

    private void ManageBucket_Click(object sender, RoutedEventArgs e)
    {
        var bucket = GetActiveBucket();
        if (bucket is null) return;

        if (BucketImagesPanel.Visibility == Visibility.Visible)
        {
            BucketImagesPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            PopulateBucketImages(bucket);
            BucketImagesPanel.Visibility = Visibility.Visible;
        }
    }

    private void PopulateBucketImages(WallpaperBucket bucket)
    {
        _suppressBucketCheckSync = true;
        try
        {
            _bucketImageItems.Clear();
            var included = new HashSet<string>(bucket.Paths, StringComparer.OrdinalIgnoreCase);
            foreach (var path in _scheduler.Library.GetAllInFolder())
            {
                _bucketImageItems.Add(new BucketImageItem
                {
                    Path = path,
                    Name = Path.GetFileName(path),
                    IsIncluded = included.Contains(path)
                });
            }
        }
        finally
        {
            _suppressBucketCheckSync = false;
        }
    }

    private void BucketImageCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressBucketCheckSync) return;
        var bucket = GetActiveBucket();
        if (bucket is null) return;

        bucket.Paths = _bucketImageItems
            .Where(i => i.IsIncluded)
            .Select(i => i.Path)
            .ToList();

        _scheduler.SetActiveBucket(bucket.Name);
        BucketInfoText.Text = $"{bucket.Paths.Count} image(s) in \"{bucket.Name}\".";
    }

    private async void ChangeNow_Click(object sender, RoutedEventArgs e)
    {
        ChangeNowButton.IsEnabled = false;
        try
        {
            await _scheduler.ChangeNowAsync();
        }
        finally
        {
            if (!_isClosed)
                ChangeNowButton.IsEnabled = true;
        }
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        var next = !_scheduler.Settings.IsPinned;
        _scheduler.SetPinned(next);
        UpdatePinUi(next);
    }

    private void UpdatePinUi(bool pinned)
    {
        if (PinButtonLabel is null || PinButton is null) return;
        PinButtonLabel.Text = pinned ? "Unpin" : "Pin";
        PinButton.ToolTip = pinned
            ? "Unpin — resume auto-rotation"
            : "Pin this wallpaper (stops auto-rotation)";

        if (pinned)
        {
            var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
            PinButton.Background = (System.Windows.Media.Brush)FindResource("ChipSelectedBg");
            PinButton.BorderBrush = accent;
            PinButton.BorderThickness = new Thickness(1);
            PinButton.Foreground = accent;
            PinButtonLabel.Foreground = accent;
        }
        else
        {
            var text = (System.Windows.Media.Brush)FindResource("TextBrush");
            PinButton.Background = (System.Windows.Media.Brush)FindResource("ButtonBrush");
            PinButton.BorderBrush = System.Windows.Media.Brushes.Transparent;
            PinButton.BorderThickness = new Thickness(0);
            PinButton.Foreground = text;
            PinButtonLabel.Foreground = text;
        }
    }

    private void Selector_Click(object sender, RoutedEventArgs e)
    {
        // StaysOpen=False closes the popup on the same click that hits this button,
        // which would immediately reopen it. Ignore opens that follow a close by <200ms.
        if (SelectorPopup.IsOpen)
        {
            SelectorPopup.IsOpen = false;
            return;
        }

        if ((DateTime.UtcNow - _popupClosedUtc).TotalMilliseconds < 200)
            return;

        var pending = RebuildWallpaperList();
        SelectorPopup.IsOpen = true;
        StartThumbnailLoading(pending);
    }

    private void SelectorPopup_Closed(object? sender, EventArgs e)
    {
        _popupClosedUtc = DateTime.UtcNow;
    }

    private async void WallpaperItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string path)
            return;

        SelectorPopup.IsOpen = false;

        if (WallpaperLibrary.PathsEqual(path, _scheduler.Settings.LastWallpaperPath))
            return;

        ChangeNowButton.IsEnabled = false;
        SelectorButton.IsEnabled = false;
        try
        {
            await _scheduler.ChangeToAsync(path);
        }
        finally
        {
            if (!_isClosed)
            {
                ChangeNowButton.IsEnabled = true;
                SelectorButton.IsEnabled = true;
            }
        }
    }

    private List<WallpaperListItem> RebuildWallpaperList()
    {
        CancelThumbnailLoading();

        var paths = _scheduler.Library.GetAll();
        var listChanged = paths.Count != _listItems.Count;
        if (!listChanged)
        {
            for (var i = 0; i < paths.Count; i++)
            {
                if (!WallpaperLibrary.PathsEqual(paths[i], _listItems[i].Path))
                {
                    listChanged = true;
                    break;
                }
            }
        }

        if (listChanged)
        {
            _listItems.Clear();
            foreach (var path in paths)
            {
                ThumbnailCache.TryGetValue(path, out var cached);
                _listItems.Add(new WallpaperListItem
                {
                    Path = path,
                    Name = Path.GetFileName(path),
                    Thumbnail = cached.Thumbnail
                });
            }
        }

        var pending = new List<WallpaperListItem>();
        foreach (var item in _listItems)
        {
            if (item.Thumbnail is null)
                pending.Add(item);
        }
        return pending;
    }

    private void StartThumbnailLoading(List<WallpaperListItem> pending)
    {
        if (pending.Count == 0 || _isClosed)
            return;

        var cts = new CancellationTokenSource();
        _thumbnailLoadCts = cts;
        var ct = cts.Token;

        _ = Task.Run(() =>
        {
            var options = new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2)
            };

            try
            {
                Parallel.ForEach(pending, options, item =>
                {
                    if (ct.IsCancellationRequested)
                        return;

                    var bmp = GetOrLoadThumbnail(item.Path, ThumbnailDecodeWidth);
                    if (bmp is null || ct.IsCancellationRequested)
                        return;

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (ct.IsCancellationRequested || _isClosed)
                            return;
                        item.Thumbnail = bmp;
                    });
                });
            }
            catch (OperationCanceledException)
            {
                // Expected when rebuilding the list or closing the window.
            }
        }, ct);
    }

    private void CancelThumbnailLoading()
    {
        var cts = _thumbnailLoadCts;
        _thumbnailLoadCts = null;
        if (cts is null)
            return;

        try { cts.Cancel(); }
        catch { /* ignore */ }
        cts.Dispose();
    }

    private static BitmapImage? GetOrLoadThumbnail(string path, int decodeWidth)
    {
        try
        {
            var lastWriteUtc = File.GetLastWriteTimeUtc(path);
            if (ThumbnailCache.TryGetValue(path, out var cached) && cached.LastWriteUtc == lastWriteUtc)
                return cached.Thumbnail;

            var bmp = TryLoadThumbnail(path, decodeWidth);
            if (bmp is not null)
                ThumbnailCache[path] = (lastWriteUtc, bmp);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void RefreshCurrentPreview(string? path)
    {
        if (_isClosed || _previewAnimating)
            return;
        if (CurrentNameText is null || PreviewImage is null || PreviewPlaceholder is null)
            return;

        if (!string.IsNullOrWhiteSpace(path)
            && WallpaperLibrary.PathsEqual(path, _displayedPreviewPath)
            && PreviewImage.Source is not null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _displayedPreviewPath = null;
            CurrentNameText.Text = "No wallpaper selected";
            PreviewImage.Clip = null;
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewPlaceholder.Text = "No wallpaper";
            PreviewPlaceholder.Visibility = Visibility.Visible;
            if (PreviewImageOld is not null)
            {
                PreviewImageOld.Source = null;
                PreviewImageOld.Visibility = Visibility.Collapsed;
            }
            return;
        }

        CurrentNameText.Text = Path.GetFileName(path);
        var bmp = TryLoadThumbnail(path, 480);
        if (bmp is null)
        {
            _displayedPreviewPath = null;
            PreviewImage.Clip = null;
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewPlaceholder.Text = "Preview unavailable";
            PreviewPlaceholder.Visibility = Visibility.Visible;
            return;
        }

        _displayedPreviewPath = path;
        PreviewImage.Clip = null;
        PreviewImage.Source = bmp;
        PreviewImage.Visibility = Visibility.Visible;
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
        if (PreviewImageOld is not null)
        {
            PreviewImageOld.Source = null;
            PreviewImageOld.Visibility = Visibility.Collapsed;
        }
    }


    private void OnSchedulerAnimationStarted(string? oldPath, string newPath, int durationMs)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosed) return;
            _ = PlayPreviewIrisAsync(oldPath, newPath, durationMs);
        });
    }

    /// <summary>
    /// Renders the exact configured transition type, origin, and wipe angle in the preview box
    /// using TransitionCompositor + WriteableBitmap synced to CompositionTarget.Rendering.
    /// </summary>
    private async Task PlayPreviewIrisAsync(string? oldPath, string newPath, int durationMs)
    {
        if (_isClosed || PreviewImage is null || PreviewFrame is null)
            return;

        _previewAnimating = true;
        var displayedNew = false;
        EventHandler? renderHandler = null;
        try
        {
            PreviewFrame.UpdateLayout();
            var pxW = Math.Clamp((int)Math.Round(PreviewFrame.ActualWidth), 240, 560);
            var pxH = Math.Clamp((int)Math.Round(PreviewFrame.ActualHeight), 120, 320);

            var (oldPx, newPx) = await Task.Run(() =>
            {
                var o = string.IsNullOrWhiteSpace(oldPath) ? null : ImageLoader.LoadCoverBgra32(oldPath, pxW, pxH);
                var n = ImageLoader.LoadCoverBgra32(newPath, pxW, pxH);
                o ??= ImageLoader.CreateSolidBgra32(pxW, pxH);
                return (o, n);
            }).ConfigureAwait(true);

            if (newPx is null || _isClosed)
                return;

            var settings = _scheduler.Settings;
            var type = TransitionCompositor.ResolveType(settings.TransitionType);
            var (originX, originY) = TransitionCompositor.ResolveOrigin(settings.TransitionOrigin, pxW, pxH);
            var angle = settings.WipeAngleDegrees;

            var compositor = new TransitionCompositor(pxW, pxH);
            var frameBuf = new uint[pxW * pxH];
            var wb = new WriteableBitmap(pxW, pxH, 96, 96, PixelFormats.Bgra32, null);
            var dirtyRect = new Int32Rect(0, 0, pxW, pxH);
            var stride = pxW * 4;

            compositor.Render(oldPx, newPx, frameBuf, type, 0.0, originX, originY, angle);
            wb.WritePixels(dirtyRect, frameBuf, stride, 0);

            if (PreviewImageOld is not null)
            {
                PreviewImageOld.Source = null;
                PreviewImageOld.Visibility = Visibility.Collapsed;
            }

            PreviewImage.Clip = null;
            PreviewImage.Source = wb;
            PreviewImage.Visibility = Visibility.Visible;
            if (PreviewPlaceholder is not null)
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
            displayedNew = true;

            var duration = Math.Max(250.0, durationMs);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            renderHandler = (_, _) =>
            {
                if (_isClosed)
                {
                    tcs.TrySetResult();
                    return;
                }

                var t = Math.Clamp(sw.Elapsed.TotalMilliseconds / duration, 0.0, 1.0);
                var eased = 1.0 - Math.Pow(1.0 - t, 3.0);

                compositor.Render(oldPx, newPx, frameBuf, type, eased, originX, originY, angle);
                wb.WritePixels(dirtyRect, frameBuf, stride, 0);

                if (t >= 1.0)
                    tcs.TrySetResult();
            };

            CompositionTarget.Rendering += renderHandler;
            await tcs.Task.ConfigureAwait(true);
        }
        catch
        {
            // Preview is best-effort; desktop transition is authoritative.
        }
        finally
        {
            if (renderHandler is not null)
                CompositionTarget.Rendering -= renderHandler;

            _previewAnimating = false;
            if (!_isClosed)
            {
                if (displayedNew)
                {
                    PreviewImage.Clip = null;
                    if (PreviewImageOld is not null)
                    {
                        PreviewImageOld.Source = null;
                        PreviewImageOld.Visibility = Visibility.Collapsed;
                    }
                    _displayedPreviewPath = newPath;
                    if (CurrentNameText is not null)
                        CurrentNameText.Text = Path.GetFileName(newPath);
                }
                else
                {
                    RefreshCurrentPreview(newPath);
                }
            }
        }
    }

    private static BitmapImage? TryLoadThumbnail(string path, int decodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left)
            return;
        if (e.ClickCount == 2)
            return;
        try { DragMove(); }
        catch { /* ignore */ }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        CancelThumbnailLoading();
        _scheduler.AnimationStarted -= OnSchedulerAnimationStarted;
        SelectorPopup.IsOpen = false;
        PersistWindowPlacement(_scheduler.Settings);
        SettingsStore.Save(_scheduler.Settings);
    }

    private void UpdateFolderFeedback(int count, string folder)
    {
        CountText.Text = count + " image(s) found";

        if (string.IsNullOrWhiteSpace(folder))
        {
            ShowEmptyState("No folder selected",
                "Choose a folder that contains wallpaper images.");
            return;
        }

        if (!Directory.Exists(folder))
        {
            ShowEmptyState("Folder not found",
                "The path does not exist or is not accessible. Choose a different location.");
            CountText.Text = "Folder inaccessible";
            CountText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            return;
        }

        CountText.Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush");

        if (count == 0)
        {
            ShowEmptyState("No images found",
                "Add JPG, PNG, BMP, WebP or TIFF files to this folder, or choose a different location.");
        }
        else
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowEmptyState(string title, string message)
    {
        EmptyStateTitle.Text = title;
        EmptyStateMessage.Text = message;
        EmptyStatePanel.Visibility = Visibility.Visible;
    }

    private static int CountImagesInFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return 0;

        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".bmp", ".jfif", ".webp", ".tif", ".tiff"
        };

        try
        {
            return Directory.EnumerateFiles(folder)
                .Count(p => extensions.Contains(Path.GetExtension(p)));
        }
        catch
        {
            return 0;
        }
    }

    private void RestoreWindowPlacement()
    {
        var s = _scheduler.Settings;
        if (s.WindowWidth > 200 && s.WindowHeight > 200)
        {
            Width = s.WindowWidth;
            Height = s.WindowHeight;
        }
        if (s.WindowLeft is double left && s.WindowTop is double top)
        {
            var onScreen = Forms.Screen.AllScreens.Any(sc =>
                sc.WorkingArea.Contains((int)left + 20, (int)top + 20));
            if (onScreen)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }
    }

    private void PersistWindowPlacement(AppSettings s)
    {
        if (WindowState == WindowState.Normal)
        {
            s.WindowLeft = Left;
            s.WindowTop = Top;
            s.WindowWidth = Width;
            s.WindowHeight = Height;
        }
    }
}
