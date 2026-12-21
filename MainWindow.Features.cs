using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using MomoView.Services;

namespace MomoView;

/// <summary>v0.7 追加功能：旋转显示、设为壁纸、幻灯片、复制图片/文件、
/// 另存为、EXIF 文件名改名。旋转只改显示不改原文件。</summary>
public partial class MainWindow
{
    // ---------- 旋转（只看不改原文件） ----------

    private void RotateRight_Click(object sender, RoutedEventArgs e) => RotateImage(90);
    private void RotateLeft_Click(object sender, RoutedEventArgs e) => RotateImage(-90);

    private void RotateImage(int delta)
    {
        if (_isVideo || PhotoImage.Source == null || _originalWidth <= 0) return;
        _rotation = ((_rotation + delta) % 360 + 360) % 360;
        if (_fitMode)
        {
            FitImage(); // 按旋转后宽高重新适配，百分比随之重算
        }
        else
        {
            // 非适配模式保持缩放比例，旋转后包围盒重新居中
            _offsetX = (ViewerBorder.ActualWidth - DisplayWidth * _scale) / 2;
            _offsetY = (ViewerBorder.ActualHeight - DisplayHeight * _scale) / 2;
            ClampPanOffset(); // 按旋转后包围盒钳制
            ApplyTransform();
        }
        SetStatus(_rotation == 0 ? "已转回正向" : $"已旋转 {_rotation}°（只改显示，不改原文件）");
    }

    /// <summary>取当前画面全分辨率位图（动图取当前帧，RAW 取内嵌预览全尺寸），
    /// 并应用当前旋转。复制/壁纸/另存为共用。</summary>
    private async Task<BitmapSource?> GetCurrentBitmapAsync()
    {
        var path = CurrentPath;
        if (path == null || _isVideo) return null;
        BitmapSource? bitmap;
        if (_animation != null)
        {
            bitmap = PhotoImage.Source as BitmapSource;
        }
        else
        {
            var decoded = await Task.Run(() => ImageService.DecodeStatic(path, 0));
            if (CurrentPath != path) return null;
            bitmap = decoded.Source;
        }
        if (bitmap == null) return null;
        if (_rotation != 0)
        {
            var rotated = new TransformedBitmap(bitmap, new RotateTransform(_rotation));
            rotated.Freeze();
            bitmap = rotated;
        }
        return bitmap;
    }

    private static void EncodeBitmap(BitmapSource bitmap, string filePath, bool jpeg)
    {
        BitmapEncoder encoder = jpeg
            ? new JpegBitmapEncoder { QualityLevel = 92 }
            : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write);
        encoder.Save(fs);
    }

    // ---------- 设为壁纸 ----------

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfo(int action, int param, string value, int flags);

    private async void SetWallpaper_Click(object sender, RoutedEventArgs e)
    {
        var path = CurrentPath;
        if (path == null || _isVideo)
        {
            SetStatus("设为壁纸只对图片可用");
            return;
        }
        try
        {
            string wallpaperPath;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (_rotation == 0 && ext is ".jpg" or ".jpeg" or ".jfif" or ".jpe" or ".bmp")
            {
                wallpaperPath = Path.GetFullPath(path);
            }
            else
            {
                // HEIC/AVIF/WebP/PNG/RAW 预览/旋转后画面：先转存 JPG
                var bitmap = await GetCurrentBitmapAsync()
                    ?? throw new InvalidOperationException("没能取到当前画面");
                wallpaperPath = Path.Combine(AppPaths.DataDir, "wallpaper.jpg");
                await Task.Run(() => EncodeBitmap(bitmap, wallpaperPath, jpeg: true));
            }
            const int SPI_SETDESKWALLPAPER = 0x0014;
            const int SPIF_UPDATEINIFILE = 0x01, SPIF_SENDCHANGE = 0x02;
            if (!SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, wallpaperPath,
                    SPIF_UPDATEINIFILE | SPIF_SENDCHANGE))
                throw new InvalidOperationException(
                    $"系统拒绝设置壁纸（错误码 {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}）");
            SetStatus("已设为桌面壁纸");
            Log.Write($"设为壁纸: {wallpaperPath}");
        }
        catch (Exception ex)
        {
            Log.Error("设为壁纸失败", ex);
            SetStatus($"设为壁纸失败：{ex.Message}");
        }
    }

    // ---------- 幻灯片 ----------

    private readonly DispatcherTimer _slideshowTimer = new();
    private bool _slideshow;
    private bool _slideshowAdvancing;
    private static readonly int[] SlideshowSteps = { 2, 3, 5, 10 };

    private void SlideshowMenu_Click(object sender, RoutedEventArgs e)
        => ToggleSlideshow(SlideshowMenu.IsChecked == true);

    private void ToggleSlideshow(bool on)
    {
        if (on)
        {
            if (_isVideo || CurrentPath == null
                || !_files.Any(f => MediaTypes.KindOf(f) == MediaKind.Image))
            {
                SetStatus("幻灯片只放图片，当前没有可放的图片");
                SlideshowMenu.IsChecked = false;
                return;
            }
            _slideshow = true;
            _slideshowTimer.Interval = TimeSpan.FromSeconds(
                SlideshowSteps.Contains(_settings.SlideshowSeconds)
                    ? _settings.SlideshowSeconds : 3);
            _slideshowTimer.Tick -= SlideshowTimer_Tick;
            _slideshowTimer.Tick += SlideshowTimer_Tick;
            _slideshowTimer.Start();
            SetStatus($"幻灯片放映中（每 {_slideshowTimer.Interval.TotalSeconds:0} 秒，Esc 停止）");
        }
        else StopSlideshow();
        SlideshowMenu.IsChecked = _slideshow;
    }

    private void StopSlideshow()
    {
        if (!_slideshow) return;
        _slideshow = false;
        _slideshowTimer.Stop();
        SlideshowMenu.IsChecked = false;
        SetStatus("幻灯片已停止");
    }

    private void SlideshowTimer_Tick(object? sender, EventArgs e)
    {
        if (!_slideshow || _files.Count == 0) { StopSlideshow(); return; }
        // 只在图片间走，跳过视频，到末尾循环
        for (var step = 1; step <= _files.Count; step++)
        {
            var next = (_index + step) % _files.Count;
            if (MediaTypes.KindOf(_files[next]) != MediaKind.Image) continue;
            _slideshowAdvancing = true;
            try
            {
                _index = next;
                OpenCurrent();
            }
            finally { _slideshowAdvancing = false; }
            return;
        }
        StopSlideshow();
    }

    private void RebuildSlideshowIntervalItems(ItemCollection items)
    {
        items.Clear();
        foreach (var seconds in SlideshowSteps)
        {
            var item = MakeMenuItem($"{seconds} 秒", null, () =>
            {
                _settings.SlideshowSeconds = seconds;
                _settings.Save();
                if (_slideshow)
                {
                    _slideshowTimer.Interval = TimeSpan.FromSeconds(seconds);
                    SetStatus($"幻灯片间隔 {seconds} 秒");
                }
            }, checkable: true, isChecked: _settings.SlideshowSeconds == seconds);
            items.Add(item);
        }
    }

    /// <summary>右键菜单里的幻灯片子菜单：开关 + 间隔。</summary>
    private MenuItem BuildSlideshowSubMenu()
    {
        var menu = new MenuItem { Header = "幻灯片" };
        menu.Items.Add(MakeMenuItem(_slideshow ? "停止幻灯片" : "开始幻灯片", null,
            () => ToggleSlideshow(!_slideshow), checkable: true, isChecked: _slideshow));
        menu.Items.Add(new Separator());
        foreach (var seconds in SlideshowSteps)
        {
            var captured = seconds;
            menu.Items.Add(MakeMenuItem($"{captured} 秒", null, () =>
            {
                _settings.SlideshowSeconds = captured;
                _settings.Save();
                if (_slideshow) _slideshowTimer.Interval = TimeSpan.FromSeconds(captured);
            }, checkable: true, isChecked: _settings.SlideshowSeconds == captured));
        }
        return menu;
    }

    // ---------- 复制 ----------

    private async void CopyImage_Click(object sender, RoutedEventArgs e)
    {
        if (_isVideo || CurrentPath == null)
        {
            SetStatus("复制图片只对图片可用");
            return;
        }
        try
        {
            var bitmap = await GetCurrentBitmapAsync()
                ?? throw new InvalidOperationException("没能取到当前画面");
            Clipboard.SetImage(bitmap);
            SetStatus("已复制图片（当前画面，可粘贴到聊天/文档）");
        }
        catch (Exception ex)
        {
            Log.Error("复制图片失败", ex);
            SetStatus($"复制图片失败：{ex.Message}");
        }
    }

    private void CopyFile_Click(object sender, RoutedEventArgs e)
    {
        var path = CurrentPath;
        if (path == null) return;
        try
        {
            var data = new DataObject();
            data.SetFileDropList(new StringCollection { Path.GetFullPath(path) });
            Clipboard.SetDataObject(data, copy: true);
            SetStatus("已复制文件（可粘贴到资源管理器）");
        }
        catch (Exception ex)
        {
            Log.Error("复制文件失败", ex);
            SetStatus($"复制文件失败：{ex.Message}");
        }
    }

    // ---------- 另存为 ----------

    private async void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        var path = CurrentPath;
        if (path == null) return;
        try
        {
            if (_isVideo)
            {
                var ext = Path.GetExtension(path);
                var dialog = new SaveFileDialog
                {
                    Title = _isAudio ? "另存为音乐副本（不转码）" : "另存为视频副本（不转码）",
                    FileName = Path.GetFileName(path),
                    Filter = $"{(_isAudio ? "音乐" : "视频")}文件|*{ext}|所有文件|*.*",
                    DefaultExt = ext
                };
                if (dialog.ShowDialog(this) != true) return;
                if (string.Equals(Path.GetFullPath(dialog.FileName), Path.GetFullPath(path),
                        StringComparison.OrdinalIgnoreCase))
                {
                    SetStatus("另存为不能覆盖原文件，请换个名字或位置");
                    return;
                }
                await Task.Run(() => File.Copy(path, dialog.FileName, overwrite: true));
                SetStatus($"已另存为副本：{dialog.FileName}");
                return;
            }

            var imageDialog = new SaveFileDialog
            {
                Title = "另存为图片",
                FileName = Path.GetFileNameWithoutExtension(path) + ".jpg",
                Filter = "JPEG 图片|*.jpg|PNG 图片|*.png",
                DefaultExt = ".jpg"
            };
            if (imageDialog.ShowDialog(this) != true) return;
            if (string.Equals(Path.GetFullPath(imageDialog.FileName), Path.GetFullPath(path),
                    StringComparison.OrdinalIgnoreCase))
            {
                SetStatus("另存为不能覆盖原文件，请换个名字或位置");
                return;
            }
            var bitmap = await GetCurrentBitmapAsync()
                ?? throw new InvalidOperationException("没能取到当前画面");
            var jpeg = !Path.GetExtension(imageDialog.FileName)
                .Equals(".png", StringComparison.OrdinalIgnoreCase);
            await Task.Run(() => EncodeBitmap(bitmap, imageDialog.FileName, jpeg));
            SetStatus($"已另存为：{imageDialog.FileName}" +
                      (RawPreview.IsRaw(path) ? "（存的是内嵌预览图）" : ""));
        }
        catch (Exception ex)
        {
            Log.Error("另存为失败", ex);
            SetStatus($"另存为失败：{ex.Message}");
        }
    }

    // ---------- EXIF 文件名改名 ----------

    private double? _pendingSeekSeconds;
    private bool _pendingSeekPaused;

    /// <summary>EXIF 顶部文件名行：文件名 + 铅笔按钮，点击变文本框改名。
    /// 文本框预填全名并选中主名部分；只许改主名，扩展名禁止改。</summary>
    private FrameworkElement BuildFileNameRow(string fileName)
    {
        var muted = (Brush)FindResource("MutedBrush");
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = fileName, FontSize = 13, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        };
        var editButton = new Button
        {
            ToolTip = "改文件名（只改主名，扩展名不能改）",
            Style = (Style)FindResource("IconButton"),
            Width = 28, Height = 28, MinHeight = 28
        };
        editButton.Content = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("IconStroke"),
            Width = 14, Height = 14,
            Data = (Geometry)FindResource("IconPencil")
        };
        Grid.SetColumn(editButton, 1);
        grid.Children.Add(label);
        grid.Children.Add(editButton);

        editButton.Click += (_, _) =>
        {
            var path = CurrentPath;
            if (path == null) return;
            var box = new TextBox
            {
                Text = Path.GetFileName(path),
                FontSize = 13,
                Background = (Brush)FindResource("PanelHoverBrush"),
                Foreground = (Brush)FindResource("TextBrush"),
                BorderBrush = (Brush)FindResource("BrassBrush"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 4, 6, 4)
            };
            grid.Children.Clear();
            grid.Children.Add(box);
            Grid.SetColumnSpan(box, 2);
            box.Focus();
            var mainLength = Path.GetFileNameWithoutExtension(path).Length;
            box.Select(0, mainLength); // 选中主名部分，扩展名保留
            var done = false;
            async void Commit(bool save)
            {
                if (done) return;
                done = true;
                if (save) await RenameCurrentAsync(box.Text);
                // 无论成败都按当前文件重刷 EXIF 面板，恢复显示态
                if (CurrentPath != null)
                    SetExifText(ExifService.Describe(CurrentPath,
                        _isVideo ? null : _originalWidth,
                        _isVideo ? null : _originalHeight));
            }
            box.KeyDown += (_, args) =>
            {
                if (args.Key == Key.Enter) { args.Handled = true; Commit(true); }
                else if (args.Key == Key.Escape) { args.Handled = true; Commit(false); }
            };
            box.LostFocus += (_, _) => Commit(true);
        };
        return grid;
    }

    private async Task RenameCurrentAsync(string newFullName)
    {
        var path = CurrentPath;
        if (path == null) return;
        var ext = Path.GetExtension(path);
        var trimmed = newFullName.Trim();
        if (trimmed.Length == 0) { SetStatus("文件名不能为空"); return; }
        if (!Path.GetExtension(trimmed).Equals(ext, StringComparison.OrdinalIgnoreCase))
        {
            SetStatus($"不能改扩展名（{ext} 要保留），只改前面的主名");
            return;
        }
        var mainName = Path.GetFileNameWithoutExtension(trimmed).TrimEnd('.', ' ');
        if (mainName.Length == 0) { SetStatus("文件名不能为空"); return; }
        if (mainName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            SetStatus("文件名里有非法字符（\\ / : * ? \" < > |）");
            return;
        }
        var reserved = new[] { "CON", "PRN", "AUX", "NUL" }
            .Concat(Enumerable.Range(1, 9).Select(i => $"COM{i}"))
            .Concat(Enumerable.Range(1, 9).Select(i => $"LPT{i}"));
        if (reserved.Contains(mainName, StringComparer.OrdinalIgnoreCase))
        {
            SetStatus($"「{mainName}」是 Windows 保留名，不能用");
            return;
        }
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var newPath = Path.Combine(dir, mainName + ext);
        if (string.Equals(newPath, Path.GetFullPath(path), StringComparison.Ordinal))
        {
            SetStatus("名字没变");
            return;
        }
        if (File.Exists(newPath))
        {
            SetStatus($"已有同名文件「{mainName}{ext}」，不覆盖，请换个名字");
            return;
        }

        var wasVideo = _isVideo;
        var position = 0.0;
        var wasPaused = false;
        if (wasVideo && _mpv is { IsInitialized: true })
        {
            position = _mpv.GetDouble("time-pos");
            wasPaused = _paused;
            _mpv.Command("stop"); // 先释放文件占用，改完按原进度重开
        }
        StopAnimation();
        var moved = false;
        for (var attempt = 0; attempt < 10 && !moved; attempt++)
        {
            try
            {
                File.Move(path, newPath);
                moved = true;
            }
            catch (IOException) { await Task.Delay(200); }
            catch (UnauthorizedAccessException) { await Task.Delay(200); }
        }
        if (!moved)
        {
            SetStatus("改名失败：文件正被占用，请先关闭正在播放的视频再改");
            if (wasVideo)
            {
                _pendingSeekSeconds = position;
                _pendingSeekPaused = wasPaused;
                OpenCurrent(); // 重开原文件并恢复进度，不假成功
            }
            return;
        }
        Log.Write($"改名: {path} -> {newPath}");
        // 视频旋转记忆键跟随改名迁移（v1.2.1），改完仍摆正
        if (_settings.VideoRotations.Remove(VideoRotation.KeyFor(path), out var deg))
        {
            _settings.VideoRotations[VideoRotation.KeyFor(newPath)] = deg;
            _settings.Save();
        }
        _files[_index] = newPath;
        RebuildThumbnails();
        if (wasVideo)
        {
            _pendingSeekSeconds = position;
            _pendingSeekPaused = wasPaused;
        }
        OpenCurrent();
        SetStatus($"已改名为 {mainName}{ext}");
    }
}
