using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ZwcadBatchPlot;

public sealed partial class BatchPreviewWindow : Window
{
    private sealed class Sheet : INotifyPropertyChanged
    {
        public readonly PlotJob Job;
        public readonly Border Paper;
        public readonly Image Picture = new() { Stretch = Stretch.Uniform };
        public readonly TextBlock Message = new()
        {
            Text = "等待生成…", HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(20), Foreground = Brushes.SlateGray
        };
        public double Ratio;
        // StackPanel 已完成排版，直接使用实际位置，不为每个新到的页面重算后续页面的偏移。
        public double Top => VisualTreeHelper.GetOffset(Paper).Y - Paper.Margin.Top;
        public int Index { get; }
        public int RenderedEdge;
        public string FileName => Job.DisplayOutputFileName;
        public string Label { get; }
        public string Status { get; private set; } = "等待生成";
        public BitmapSource? Thumbnail { get; private set; }
        public bool CanSelect { get; private set; } = true;
        public event PropertyChangedEventHandler? PropertyChanged;
        private readonly Action<bool> _selectionChanged;

        public Sheet(PlotJob job, int index, Action<bool> selectionChanged)
        {
            Job = job;
            Index = index;
            Label = $"{index + 1}   {FileName}";
            _selectionChanged = selectionChanged;
            Ratio = job.PaperHeightMm > 0 && job.PaperWidthMm > 0 ? job.PaperWidthMm / job.PaperHeightMm : 1.414;
            var grid = new Grid();
            grid.Children.Add(Picture);
            grid.Children.Add(Message);
            Paper = new Border
            {
                Child = grid, Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(12, 8, 12, 8), ClipToBounds = true
            };
        }

        public bool Included
        {
            get => Job.Selected;
            set
            {
                if (value == Job.Selected || (value && !CanSelect)) return;
                Job.Selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Included)));
                _selectionChanged(value);
            }
        }

        public void Complete(string? error)
        {
            if (error == null)
            {
                try
                {
                    Thumbnail = PdfRasterExport.RenderPreview(Job.OutputPath, 256);
                    Ratio = (double)Thumbnail.PixelWidth / Thumbnail.PixelHeight;
                    Picture.Source = Thumbnail;
                    Status = "";
                    Message.Text = "";
                }
                catch (Exception ex) { error = ex.Message; }
            }
            if (error != null)
            {
                CanSelect = false;
                Included = false;
                Status = "预览失败";
                Message.Text = $"{Label}\n{error}";
                Message.Foreground = Brushes.Firebrick;
            }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    private readonly List<Sheet> _pages;
    private readonly Dictionary<PlotJob, Sheet> _byJob;
    private readonly CancellationTokenSource _cancellation;
    private readonly Action<BatchPreviewWindow> _generate;
    private readonly DispatcherTimer _renderTimer;
    private bool _started;
    private bool _busy = true;
    private bool _syncing;
    private bool _selectingAll;
    private bool _adjustingView;
    private int _finished;
    private int _failed;
    private int _included;
    private int _current;
    private int _firstRendered;
    private int _renderedEnd;
    private double _zoom = 1;
    private bool _fitWidth;
    private readonly string _output;

    public BatchPreviewWindow(IReadOnlyList<PlotJob> jobs, string output, CancellationTokenSource cancellation,
        Action<BatchPreviewWindow> generate)
    {
        _cancellation = cancellation;
        _generate = generate;
        _output = output;
        _pages = jobs.Select((job, i) => new Sheet(job, i, SelectionChanged)).ToList();
        _included = _pages.Count(page => page.Included);
        _byJob = _pages.ToDictionary(page => page.Job);
        _renderTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _renderTimer.Tick += (_, _) => RenderVisible();
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        _progress.Maximum = jobs.Count;
        _list.ItemsSource = _pages;
        foreach (var page in _pages) _sheets.Children.Add(page.Paper);
        SetCurrent(0);
        UpdateSelection();
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        if (_started) return;
        _started = true;
        try
        {
            _cancellation.Token.ThrowIfCancellationRequested();
            _generate(this);
            _cancellation.Token.ThrowIfCancellationRequested();
            if (_finished != _pages.Count) throw new InvalidOperationException("有图纸未返回出图结果。");
            _busy = false;
            _back.Content = "返回清单";
            _progress.Visibility = Visibility.Collapsed;
            UpdateSelection();
            _viewer.UpdateLayout();
            RenderVisible();
        }
        catch (OperationCanceledException)
        {
            _busy = false;
            Close();
        }
        catch (Exception ex)
        {
            _busy = false;
            MessageBox.Show(this, ex.Message, "整批预览失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    // 在 CAD 释放文档锁之后通知。外部图可能先于清单中排在它前面的图完成。
    public void PageCompleted(PlotJob job, string? error)
    {
        var page = _byJob[job];
        page.Complete(error);
        if (!page.CanSelect) _failed++;
        _progress.Value = ++_finished;
        var oldHeight = page.Paper.Height;
        SizePaper(page);
        if (page.Index < _current && oldHeight != page.Paper.Height && !double.IsNaN(oldHeight))
            _viewer.ScrollToVerticalOffset(_viewer.VerticalOffset + page.Paper.Height - oldHeight);
        UpdateSelection();
        if (_current == page.Index) RenderVisible();
        else if (page.Top < _viewer.VerticalOffset + _viewer.ViewportHeight && page.Top + page.Paper.Height + 16 > _viewer.VerticalOffset)
            ScheduleRender();
    }

    private void SelectionChanged(bool included)
    {
        _included += included ? 1 : -1;
        if (!_selectingAll) UpdateSelection();
    }

    private void UpdateSelection()
    {
        var available = _pages.Count - _failed;
        _selectAll.IsEnabled = available > 0;
        _selectAll.IsChecked = _included == 0 ? false : _included == available ? true : (bool?)null;
        _print.IsEnabled = !_busy && _included > 0;
        _print.Content = $"打印所选（{_included} 张）";
        _status.Text = (_busy ? $"正在生成预览   {_finished} / {_pages.Count}" : $"已选 {_included} / {_pages.Count} 张")
            + (_failed == 0 ? "" : $"   ·   {_failed} 张预览失败，已排除") + "   ·   " + _output;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        var include = _selectAll.IsChecked == true;
        _selectingAll = true;
        try
        {
            foreach (var page in _pages) page.Included = include;
        }
        finally
        {
            _selectingAll = false;
            UpdateSelection();
        }
    }

    private void Print_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _included == 0) return;
        if (_failed > 0 && MessageBox.Show(this, $"有 {_failed} 张预览失败，是否仅打印其余勾选的图纸？",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        DialogResult = true;
    }

    private void Back_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
            _back.IsEnabled = false;
            _back.Content = "正在停止…";
            _cancellation.Cancel();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _renderTimer.Stop();
        base.OnClosed(e);
    }

    private void SetCurrent(int index)
    {
        _current = index;
        var page = _pages[index];
        _counter.Text = $"{index + 1} / {_pages.Count}";
        _previous.IsEnabled = index > 0;
        _next.IsEnabled = index < _pages.Count - 1;
        _name.Text = page.FileName;
        _detail.Text = string.Join("   ·   ", new[] { page.Job.PaperSizeText, page.Job.ScaleText,
            page.Job.SpaceName, page.Job.StyleSheet, "Ctrl + 滚轮缩放" }.Where(s => !string.IsNullOrWhiteSpace(s)));
        _syncing = true;
        _list.SelectedIndex = index;
        _list.ScrollIntoView(page);
        _syncing = false;
    }

    private void Navigate(int index)
    {
        if (index < 0 || index >= _pages.Count) return;
        _viewer.UpdateLayout();
        SetCurrent(index);
        _viewer.ScrollToVerticalOffset(_pages[index].Top);
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing) Navigate(_list.SelectedIndex);
    }

    private void Previous_Click(object sender, RoutedEventArgs e) => Navigate(_current - 1);
    private void Next_Click(object sender, RoutedEventArgs e) => Navigate(_current + 1);

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.PageUp: case Key.Left: Navigate(_current - 1); break;
            case Key.PageDown: case Key.Right: Navigate(_current + 1); break;
            case Key.Home: Navigate(0); break;
            case Key.End: Navigate(_pages.Count - 1); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Viewer_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        e.Handled = true;
        Zoom(e.Delta > 0 ? 1.25 : 0.8, e.GetPosition(_viewer));
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Zoom(1.25, Center);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Zoom(0.8, Center);
    private Point Center => new(_viewer.ViewportWidth / 2, _viewer.ViewportHeight / 2);

    private void Zoom(double factor, Point anchor)
    {
        _viewer.UpdateLayout();
        var old = _zoom;
        _zoom = Math.Max(0.5, Math.Min(6, _zoom * factor));
        if (_zoom == old) return;
        var page = _pages[_current];
        var horizontal = _viewer.HorizontalOffset + anchor.X - _viewer.ExtentWidth / 2;
        var pageY = page.Top + 8 - _viewer.VerticalOffset;
        // 加长纸的下边缘可能在视口中心以上。以纸外的点连续放大会把整张图推离视口。
        if (anchor.Y < pageY || anchor.Y > pageY + page.Paper.Height)
            anchor.Y = pageY + page.Paper.Height / 2;
        var vertical = (anchor.Y - pageY) / page.Paper.Height;
        // 重排和滚动分别触发 ScrollChanged，不能让中间位置把当前页切成相邻页。
        _adjustingView = true;
        try
        {
            LayoutPages();
            _viewer.UpdateLayout();
            _viewer.ScrollToHorizontalOffset(_viewer.ExtentWidth / 2 + horizontal * _zoom / old - anchor.X);
            var target = page.Top + 8 + vertical * page.Paper.Height - anchor.Y;
            if (page.Paper.Height + 16 <= _viewer.ViewportHeight)
            {
                target = Math.Min(page.Top, Math.Max(target, page.Top + page.Paper.Height + 16 - _viewer.ViewportHeight));
            }
            _viewer.ScrollToVerticalOffset(target);
            _viewer.UpdateLayout();
        }
        finally { _adjustingView = false; }
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => Fit(false);
    private void FitWidth_Click(object sender, RoutedEventArgs e) => Fit(true);

    private void Fit(bool width)
    {
        _fitWidth = width;
        _zoom = 1;
        LayoutPages();
        Navigate(_current);
    }

    private void Viewer_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutPages();

    private void SizePaper(Sheet page)
    {
        var width = Math.Max(100, _viewer.ActualWidth - SystemParameters.VerticalScrollBarWidth - 32);
        var height = Math.Max(100, _viewer.ActualHeight - 20);
        page.Paper.Width = Math.Round((_fitWidth ? width : Math.Min(width, height * page.Ratio)) * _zoom);
        page.Paper.Height = Math.Round(page.Paper.Width / page.Ratio);
        if (page.Index == _pages.Count - 1)
        {
            // 加长图可能只占视口的一小部分，最后一张也要能滚到顶部并被单独选中。
            _sheets.Margin = new Thickness(0, 0, 0, Math.Max(0, _viewer.ActualHeight - page.Paper.Height - 16));
        }
    }

    private void LayoutPages()
    {
        double offsetChange = 0;
        foreach (var page in _pages)
        {
            var oldHeight = page.Paper.Height;
            SizePaper(page);
            if (page.Index < _current && !double.IsNaN(oldHeight))
                offsetChange += page.Paper.Height - oldHeight;
        }
        _zoomText.Text = _zoom.ToString("P0");
        if (!_adjustingView && offsetChange != 0)
            _viewer.ScrollToVerticalOffset(_viewer.VerticalOffset + offsetChange);
        ScheduleRender();
    }

    private int PageAt(double y)
    {
        int low = 0, high = _pages.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (_pages[mid].Top <= y) low = mid;
            else high = mid - 1;
        }
        return low;
    }

    private void Viewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_adjustingView && e.VerticalChange != 0)
        {
            var top = _viewer.VerticalOffset;
            var index = PageAt(top + 1);
            // 点击缩略图时尊重对齐顶部的短页，连续滚动时按视口中心定位。
            if (Math.Abs(_pages[index].Top - top) > 1)
                index = PageAt(top + _viewer.ViewportHeight / 2);
            if (index != _current) SetCurrent(index);
        }
        ScheduleRender();
    }

    private void ScheduleRender()
    {
        _renderTimer.Stop();
        _renderTimer.Start();
    }

    // 只保留视口内的大图，滚动时先显示缩略图，停下后再从 PDF 按当前缩放重绘。
    private void RenderVisible()
    {
        _renderTimer.Stop();
        var top = _viewer.VerticalOffset;
        var bottom = top + _viewer.ViewportHeight;
        var dpi = VisualTreeHelper.GetDpi(_viewer).DpiScaleX;
        var first = PageAt(top);
        var end = PageAt(bottom) + 1;
        for (var i = _firstRendered; i < _renderedEnd; i++)
        {
            if (i >= first && i < end) continue;
            var old = _pages[i];
            old.Picture.Source = old.Thumbnail;
            old.RenderedEdge = 0;
        }
        _firstRendered = first;
        _renderedEnd = end;
        for (var i = first; i < end; i++)
        {
            var page = _pages[i];
            if (page.Thumbnail == null) continue;
            var edge = (int)Math.Min(4096, Math.Max(page.Paper.Width, page.Paper.Height) * dpi * 1.25);
            if (edge <= 256 || page.RenderedEdge == edge) continue;
            try
            {
                page.Picture.Source = PdfRasterExport.RenderPreview(page.Job.OutputPath, edge);
                page.Message.Text = "";
            }
            catch (Exception ex)
            {
                page.Message.Text = "仅显示缩略图：" + ex.Message;
            }
            page.RenderedEdge = edge;
        }
    }
}
