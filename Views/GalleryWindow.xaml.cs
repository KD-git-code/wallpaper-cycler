using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using WallpaperCycle.Native;
using WallpaperCycle.Services;
using Forms = System.Windows.Forms;
using WpfImage = System.Windows.Controls.Image;

namespace WallpaperCycle.Views;

internal partial class GalleryWindow : Window
{
    private const int SlideshowSlotRadius = 4; // 4 cards left + 1 center + 4 cards right = 9 visible strips
    private const int SlideshowDecodeHeight = 600; // Height-based decode so portrait strips are never upscaled/pixelated
    private const int GridDecodeWidth = 420;
    private const int GridColumns = 3;
    private const double GridCardWidth = 240;
    private const double GridCardHeight = 140;

    private static readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, BitmapImage Image)> GalleryCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly WallpaperScheduler _scheduler;
    private readonly GalleryStyle _style;
    private readonly List<string> _allPaths = new();
    private readonly List<string> _filteredPaths = new();
    private readonly CancellationTokenSource _cts = new();

    // Slideshow visual slots (offset -4 .. +4)
    private readonly Dictionary<int, (Border Card, WpfImage Img, TranslateTransform Translate, ScaleTransform Scale)> _slots = new();
    // Grid card references
    private readonly List<(Border Card, WpfImage Img, string Path)> _gridCards = new();

    private double _carouselStepX = 132.0;
    private int _selectedIndex;
    private bool _closing;

    public GalleryWindow(WallpaperScheduler scheduler)
    {
        _scheduler = scheduler;
        _style = scheduler.Settings.GalleryStyle;
        InitializeComponent();

        PositionOnCursorMonitor();
        LoadPaths();

        Loaded += OnLoaded;
        Closed += (_, _) => _cts.Cancel();
    }

    private void PositionOnCursorMonitor()
    {
        var screen = Forms.Screen.PrimaryScreen;
        if (NativeMethods.GetCursorPos(out var pt))
        {
            screen = Forms.Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y));
        }

        if (screen is null)
            return;

        // Convert physical screen bounds to WPF DIPs cleanly on Loaded; start full-screen on target monitor.
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = screen.Bounds.Left / dpi.DpiScaleX;
        Top = screen.Bounds.Top / dpi.DpiScaleY;
        Width = screen.Bounds.Width / dpi.DpiScaleX;
        Height = screen.Bounds.Height / dpi.DpiScaleY;
    }

    private void LoadPaths()
    {
        _allPaths.Clear();
        _allPaths.AddRange(_scheduler.Library.GetAll());
        _filteredPaths.Clear();
        _filteredPaths.AddRange(_allPaths);

        var current = _scheduler.Settings.LastWallpaperPath;
        _selectedIndex = 0;
        if (!string.IsNullOrWhiteSpace(current))
        {
            var idx = _filteredPaths.FindIndex(p => WallpaperLibrary.PathsEqual(p, current));
            if (idx >= 0)
                _selectedIndex = idx;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Activate();
        Focus();

        if (_allPaths.Count == 0)
        {
            EmptyOverlay.Visibility = Visibility.Visible;
            AnimateWindowIn(null);
            return;
        }

        if (_style == GalleryStyle.Slideshow)
        {
            SlideshowContainer.Visibility = Visibility.Visible;
            BuildSlideshowSlots();
            UpdateSlideshowDisplay(animateCascade: true);
            AnimateWindowIn(SlideshowScale);
        }
        else
        {
            GridContainer.Visibility = Visibility.Visible;
            BuildGridCards(animateCascade: true);
            AnimateWindowIn(GridScale);
            SearchBox.Focus();
        }
    }

    private void AnimateWindowIn(ScaleTransform? scale)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
        BeginAnimation(OpacityProperty, fade);

        if (scale is not null)
        {
            var sx = new DoubleAnimation(0.95, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
            var sy = new DoubleAnimation(0.95, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
        }
    }

    private void CloseAnimated()
    {
        if (_closing)
            return;
        _closing = true;
        _cts.Cancel();

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }

    private void ApplySelectedAndClose()
    {
        if (_closing || _filteredPaths.Count == 0)
            return;

        var path = _filteredPaths[Math.Clamp(_selectedIndex, 0, _filteredPaths.Count - 1)];
        CloseAnimated();
        _ = _scheduler.ChangeToAsync(path);
    }

    // ═══════════════════════ SLIDESHOW CAROUSEL MODE ═══════════════════════

    private void BuildSlideshowSlots()
    {
        CarouselCanvas.Children.Clear();
        _slots.Clear();

        // Scale carousel proportionally if monitor is smaller than 1480px wide.
        var canvasW = Math.Min(1480.0, Math.Max(900.0, Width * 0.86));
        var canvasH = Math.Min(540.0, Math.Max(360.0, Height * 0.56));
        CarouselCanvas.Width = canvasW;
        CarouselCanvas.Height = canvasH;

        var centerW = canvasW * 0.255;
        var centerH = canvasH * 0.90;
        var stripW = canvasW * 0.082;
        var stripH = canvasH * 0.66;
        var gap = canvasW * 0.009;
        var centerX = canvasW / 2.0;
        var centerY = canvasH / 2.0;
        _carouselStepX = stripW + gap;

        for (var offset = -SlideshowSlotRadius; offset <= SlideshowSlotRadius; offset++)
        {
            var isCenter = offset == 0;
            var w = isCenter ? centerW : stripW;
            var h = isCenter ? centerH : stripH;

            double x;
            if (isCenter)
            {
                x = centerX - centerW / 2.0;
            }
            else if (offset < 0)
            {
                var steps = -offset;
                x = (centerX - centerW / 2.0) - steps * (stripW + gap);
            }
            else
            {
                var steps = offset;
                x = (centerX + centerW / 2.0) + gap + (steps - 1) * (stripW + gap);
            }

            var y = centerY - h / 2.0;

            var img = new WpfImage
            {
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            var scale = new ScaleTransform(1.0, 1.0);
            var translate = new TranslateTransform(0, 0);
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(new SkewTransform(6.0, 0));
            group.Children.Add(translate);

            var dist = Math.Abs(offset);
            var baseOpacity = isCenter ? 1.0 : Math.Max(0.48, 0.82 - (dist - 1) * 0.09);

            var card = new Border
            {
                Width = w,
                Height = h,
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 26, 36)),
                BorderBrush = isCenter
                    ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 205, 255))
                    : new SolidColorBrush(System.Windows.Media.Color.FromArgb(90, 255, 255, 255)),
                BorderThickness = isCenter ? new Thickness(2) : new Thickness(1),
                ClipToBounds = true,
                Cursor = System.Windows.Input.Cursors.Hand,
                Opacity = baseOpacity,
                Child = img,
                RenderTransform = group,
                RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                Tag = offset
            };

            if (isCenter)
            {
                card.Effect = new DropShadowEffect
                {
                    Color = System.Windows.Media.Color.FromRgb(96, 205, 255),
                    BlurRadius = 26,
                    ShadowDepth = 0,
                    Opacity = 0.45
                };
            }

            System.Windows.Controls.Panel.SetZIndex(card, isCenter ? 20 : 10 - dist);
            Canvas.SetLeft(card, x);
            Canvas.SetTop(card, y);

            var capturedOffset = offset;
            card.MouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                if (capturedOffset == 0)
                {
                    ApplySelectedAndClose();
                }
                else
                {
                    MoveSelection(capturedOffset);
                }
            };

            CarouselCanvas.Children.Add(card);
            _slots[offset] = (card, img, translate, scale);
        }
    }

    private void UpdateSlideshowDisplay(bool animateCascade, int slideDirection = 0)
    {
        var count = _filteredPaths.Count;
        if (count == 0)
            return;

        _selectedIndex = ((_selectedIndex % count) + count) % count;
        var selectedPath = _filteredPaths[_selectedIndex];
        SlideshowTitle.Text = Path.GetFileName(selectedPath);
        SlideshowCounter.Text = $"{_selectedIndex + 1} / {count}";

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        for (var offset = -SlideshowSlotRadius; offset <= SlideshowSlotRadius; offset++)
        {
            if (!_slots.TryGetValue(offset, out var slot))
                continue;

            var idx = ((_selectedIndex + offset) % count + count) % count;
            var path = _filteredPaths[idx];

            // Hide duplicate wraparound strips if folder has fewer items than visible slots.
            if (count < 2 * SlideshowSlotRadius + 1 && Math.Abs(offset) > (count - 1) / 2)
            {
                slot.Card.Visibility = Visibility.Collapsed;
                continue;
            }

            slot.Card.Visibility = Visibility.Visible;
            LoadImageIntoAsync(slot.Img, path, SlideshowDecodeHeight, byHeight: true);

            var targetOpacity = offset == 0 ? 1.0 : Math.Max(0.48, 0.82 - (Math.Abs(offset) - 1) * 0.09);

            if (animateCascade)
            {
                var delay = TimeSpan.FromMilliseconds(Math.Abs(offset) * 32);
                slot.Card.Opacity = 0;
                slot.Translate.Y = 30;

                slot.Card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, targetOpacity, TimeSpan.FromMilliseconds(260))
                {
                    BeginTime = delay,
                    EasingFunction = ease
                });
                slot.Translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(30, 0, TimeSpan.FromMilliseconds(280))
                {
                    BeginTime = delay,
                    EasingFunction = ease
                });
            }
            else if (slideDirection != 0)
            {
                // Smooth carousel glide: cards slide in from the direction they came from,
                // while the new center card expands subtly into focus.
                var fromX = slideDirection * _carouselStepX;
                var slideDur = TimeSpan.FromMilliseconds(210);

                slot.Translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, 0, slideDur)
                {
                    EasingFunction = ease
                });

                if (offset == 0)
                {
                    slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.91, 1.0, slideDur) { EasingFunction = ease });
                    slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.91, 1.0, slideDur) { EasingFunction = ease });
                    slot.Card.BeginAnimation(OpacityProperty, new DoubleAnimation(0.75, 1.0, slideDur) { EasingFunction = ease });
                }
                else if (offset == -slideDirection)
                {
                    // Outgoing center card shrinks smoothly back to strip proportions.
                    slot.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.08, 1.0, slideDur) { EasingFunction = ease });
                    slot.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.08, 1.0, slideDur) { EasingFunction = ease });
                    slot.Card.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, targetOpacity, slideDur) { EasingFunction = ease });
                }
                else
                {
                    slot.Card.BeginAnimation(OpacityProperty, null);
                    slot.Card.Opacity = targetOpacity;
                }
            }
        }
    }

    // ═══════════════════════ SEARCHABLE GRID MODE ═══════════════════════

    private void BuildGridCards(bool animateCascade)
    {
        GridCardsPanel.Children.Clear();
        _gridCards.Clear();
        GridCountText.Text = $"{_filteredPaths.Count} wallpaper(s)";

        if (_filteredPaths.Count == 0)
            return;

        _selectedIndex = Math.Clamp(_selectedIndex, 0, _filteredPaths.Count - 1);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        for (var i = 0; i < _filteredPaths.Count; i++)
        {
            var path = _filteredPaths[i];
            var idx = i;

            var img = new WpfImage
            {
                Stretch = Stretch.UniformToFill
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            var nameBar = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(185, 10, 14, 22)),
                Padding = new Thickness(8, 4, 8, 4),
                Child = new TextBlock
                {
                    Text = Path.GetFileName(path),
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(235, 240, 248)),
                    FontSize = 11.5,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };

            var innerGrid = new Grid
            {
                Clip = new RectangleGeometry(new Rect(0, 0, GridCardWidth - 4, GridCardHeight - 4), 8, 8)
            };
            innerGrid.Children.Add(img);
            innerGrid.Children.Add(nameBar);

            var translate = new TranslateTransform(0, 0);
            var card = new Border
            {
                Width = GridCardWidth,
                Height = GridCardHeight,
                Margin = new Thickness(0, 0, 10, 12),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 27, 40)),
                BorderThickness = new Thickness(2),
                SnapsToDevicePixels = true,
                Cursor = System.Windows.Input.Cursors.Hand,
                Child = innerGrid,
                RenderTransform = translate
            };

            card.MouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                _selectedIndex = idx;
                UpdateGridSelectionVisuals();
                ApplySelectedAndClose();
            };

            card.MouseEnter += (_, _) =>
            {
                _selectedIndex = idx;
                UpdateGridSelectionVisuals();
            };

            GridCardsPanel.Children.Add(card);
            _gridCards.Add((card, img, path));
            LoadImageIntoAsync(img, path, GridDecodeWidth, byHeight: false);

            if (animateCascade && i < 18)
            {
                var delay = TimeSpan.FromMilliseconds(i * 22);
                card.Opacity = 0;
                translate.Y = 18;

                card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
                {
                    BeginTime = delay,
                    EasingFunction = ease
                });
                translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(240))
                {
                    BeginTime = delay,
                    EasingFunction = ease
                });
            }
        }

        UpdateGridSelectionVisuals();
    }

    private void UpdateGridSelectionVisuals()
    {
        var accent = new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 205, 255));
        var subtle = new SolidColorBrush(System.Windows.Media.Color.FromArgb(45, 255, 255, 255));

        for (var i = 0; i < _gridCards.Count; i++)
        {
            var isSelected = i == _selectedIndex;
            var card = _gridCards[i].Card;
            card.BorderBrush = isSelected ? accent : subtle;
            if (isSelected)
                card.BringIntoView();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var query = SearchBox.Text.Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;

        _filteredPaths.Clear();
        if (string.IsNullOrEmpty(query))
        {
            _filteredPaths.AddRange(_allPaths);
        }
        else
        {
            foreach (var p in _allPaths)
            {
                if (Path.GetFileName(p).Contains(query, StringComparison.OrdinalIgnoreCase))
                    _filteredPaths.Add(p);
            }
        }

        _selectedIndex = 0;
        BuildGridCards(animateCascade: false);
    }

    // ═══════════════════════ INPUT & NAVIGATION ═══════════════════════

    private void MoveSelection(int delta)
    {
        if (_filteredPaths.Count == 0)
            return;

        if (_style == GalleryStyle.Slideshow)
        {
            _selectedIndex = ((_selectedIndex + delta) % _filteredPaths.Count + _filteredPaths.Count) % _filteredPaths.Count;
            UpdateSlideshowDisplay(animateCascade: false, slideDirection: Math.Sign(delta));
        }
        else
        {
            _selectedIndex = Math.Clamp(_selectedIndex + delta, 0, _filteredPaths.Count - 1);
            UpdateGridSelectionVisuals();
        }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_style != GalleryStyle.Slideshow || _filteredPaths.Count == 0)
            return;

        // Scroll up -> go left (-1), scroll down -> go right (+1)
        MoveSelection(e.Delta > 0 ? -1 : 1);
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                CloseAnimated();
                e.Handled = true;
                break;

            case Key.Enter:
                ApplySelectedAndClose();
                e.Handled = true;
                break;

            case Key.Left:
                if (_style == GalleryStyle.Slideshow || !SearchBox.IsFocused || string.IsNullOrEmpty(SearchBox.Text))
                {
                    MoveSelection(-1);
                    e.Handled = true;
                }
                break;

            case Key.Right:
                if (_style == GalleryStyle.Slideshow || !SearchBox.IsFocused || string.IsNullOrEmpty(SearchBox.Text))
                {
                    MoveSelection(1);
                    e.Handled = true;
                }
                break;

            case Key.Up:
                if (_style == GalleryStyle.Grid)
                {
                    MoveSelection(-GridColumns);
                    e.Handled = true;
                }
                break;

            case Key.Down:
                if (_style == GalleryStyle.Grid)
                {
                    MoveSelection(GridColumns);
                    e.Handled = true;
                }
                break;
        }
    }

    private void Backdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CloseAnimated();
    }

    private void ModalSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Prevent clicks inside the Grid modal from dismissing the backdrop.
        e.Handled = true;
    }

    // ═══════════════════════ ASYNC CACHED THUMBNAILS ═══════════════════════

    private void LoadImageIntoAsync(WpfImage target, string path, int decodePixels, bool byHeight = false)
    {
        var cacheKey = $"{(byHeight ? "H" : "W")}{decodePixels}|{path}";
        target.Tag = cacheKey;

        if (GalleryCache.TryGetValue(cacheKey, out var cached))
        {
            target.Source = cached.Image;
            return;
        }

        target.Source = null;
        var ct = _cts.Token;

        _ = Task.Run(() =>
        {
            if (ct.IsCancellationRequested)
                return;

            var bmp = DecodeFrozen(path, decodePixels, byHeight, out var lastWriteUtc);
            if (bmp is null || ct.IsCancellationRequested)
                return;

            GalleryCache[cacheKey] = (lastWriteUtc, bmp);

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!ct.IsCancellationRequested && Equals(target.Tag, cacheKey))
                    target.Source = bmp;
            });
        }, ct);
    }

    private static BitmapImage? DecodeFrozen(string path, int decodePixels, bool byHeight, out DateTime lastWriteUtc)
    {
        lastWriteUtc = default;
        try
        {
            if (!File.Exists(path))
                return null;

            lastWriteUtc = File.GetLastWriteTimeUtc(path);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (byHeight)
                bmp.DecodePixelHeight = decodePixels;
            else
                bmp.DecodePixelWidth = decodePixels;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
