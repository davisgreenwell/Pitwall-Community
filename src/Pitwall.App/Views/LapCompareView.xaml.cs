using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Pitwall.App.Infrastructure;
using Pitwall.App.ViewModels;
using Pitwall.Core.Analysis;
using Pitwall.Core.TrackMaps;
using ScottPlot;
using ScottPlot.WPF;
using WpfColor = System.Windows.Media.Color;

namespace Pitwall.App.Views;

public partial class LapCompareView : UserControl
{
    private LapCompareViewModel? _vm;
    private bool _redrawQueued;
    private bool _cursorQueued;
    private bool _resetZoom = true;
    private bool _hasManualZoom;

    private static readonly ScottPlot.Color BgColor = new(0x0A, 0x0D, 0x12);
    private static readonly ScottPlot.Color GridColor = new(0x1A, 0x22, 0x2E);
    private static readonly ScottPlot.Color TextColor = new(0x8F, 0xA0, 0xB6);
    private static readonly ScottPlot.Color NoteColor = new(0xFF, 0xB5, 0x47);

    private static readonly WpfColor MapGray = WpfColor.FromRgb(0x2B, 0x39, 0x49);
    private static readonly WpfColor MapAmber = WpfColor.FromRgb(0xFF, 0xB5, 0x47);

    // Drag-to-zoom state
    private WpfPlot? _dragPlot;
    private Pixel _dragStart;
    private bool _isDragging;
    private bool _isShiftDragging; // Shift+drag = offset mode
    private float _shiftDragLastX; // last X pixel during shift drag
    private bool _isSyncDragging;  // Ctrl+drag on the delta graph = delta sync

    // Track map zoom
    private bool _trackMapDragging;
    private Point _trackMapDragStart;
    private Rectangle? _trackMapSelRect;

    private WpfPlot[] DataPlots => new[]
        { SpeedPlot, ThrottlePlot, BrakePlot, SteeringPlot, GearPlot, DeltaPlot, ConsistencyPlot };

    public LapCompareView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) return; // Loaded fires again each time the tab is shown
        _vm = DataContext as LapCompareViewModel;
        if (_vm is null) return;

        _vm.SectionRequested += (_, section) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_vm.GetReferenceLap() is not { } lap) return;
                _hasManualZoom = true;
                foreach (var plot in DataPlots)
                {
                    plot.Plot.Axes.SetLimitsX(_vm.XAtPct(lap, section.Start), _vm.XAtPct(lap, section.End));
                    plot.Refresh();
                }
            });
        };
        _vm.ZoomResetRequested += (_, _) => _resetZoom = true;
        _vm.DataChanged += (_, _) => QueueRedraw();
        _vm.CursorMoved += (_, _) =>
        {
            if (_cursorQueued) return;
            _cursorQueued = true;
            Dispatcher.BeginInvoke(() => { _cursorQueued = false; UpdateCursor(); });
        };
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is "ShowTrackMap" or "ShowSpeed" or "ShowThrottle"
                or "ShowBrake" or "ShowSteering" or "ShowGear" or "ShowDelta" or "ShowConsistency")
                QueueRedraw();
        };

        foreach (var p in DataPlots)
        {
            StylePlot(p.Plot);
            p.PreviewMouseWheel += Plot_PreviewMouseWheel;
            p.PreviewMouseLeftButtonDown += Plot_PreviewMouseLeftButtonDown;
            p.PreviewMouseMove += Plot_PreviewMouseMove;
            p.PreviewMouseLeftButtonUp += Plot_PreviewMouseLeftButtonUp;
            p.PreviewMouseRightButtonDown += (s, ev) => ev.Handled = true;
            p.PreviewMouseRightButtonUp += Plot_PreviewMouseRightButtonUp;
            p.PreviewMouseDoubleClick += (s, ev) => ev.Handled = true;
        }
        RedrawAll();
    }

    private void QueueRedraw()
    {
        if (_redrawQueued) return;
        _redrawQueued = true;
        Dispatcher.BeginInvoke(() => { _redrawQueued = false; RedrawAll(); });
    }

    // ============ Mouse wheel ============

    // Plots never zoom on the wheel. Swallow it before ScottPlot sees it, then
    // re-raise it on the parent so the enclosing ScrollViewer scrolls the page.
    private void Plot_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (sender is not DependencyObject plot || VisualTreeHelper.GetParent(plot) is not UIElement parent) return;

        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = MouseWheelEvent,
            Source = sender
        });
    }

    // ============ Drag-to-zoom rubber band ============

    private void Plot_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not WpfPlot plot) return;
        e.Handled = true;

        _dragPlot = plot;
        _dragStart = plot.GetPlotPixelPosition(e);
        _isDragging = false;

        // Shift held = offset mode; Ctrl on the delta graph = sync mode
        _isShiftDragging = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _vm?.FocusedLap is not null
            && plot != DeltaPlot && plot != ConsistencyPlot;
        _isSyncDragging = !_isShiftDragging && plot == DeltaPlot && Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        _shiftDragLastX = _dragStart.X;

        plot.CaptureMouse();
    }

    private void Plot_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragPlot is null || sender != _dragPlot || e.LeftButton != MouseButtonState.Pressed) return;
        e.Handled = true;

        var pos = _dragPlot.GetPlotPixelPosition(e);

        if (_isShiftDragging)
        {
            // Convert pixel delta to data-space X delta
            var coordA = _dragPlot.Plot.GetCoordinates(new Pixel(_shiftDragLastX, 0));
            var coordB = _dragPlot.Plot.GetCoordinates(new Pixel(pos.X, 0));
            _shiftDragLastX = pos.X;
            _vm?.ApplyOffsetDelta(coordB.X - coordA.X);
            return;
        }

        // Normal zoom rectangle mode
        if (Math.Abs(pos.X - _dragStart.X) < 5 && Math.Abs(pos.Y - _dragStart.Y) < 5 && !_isDragging) return;

        _isDragging = true;
        DrawSelectionOverlay(_dragPlot, _dragStart, pos);
    }

    private void Plot_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragPlot is null || sender != _dragPlot) return;
        e.Handled = true;

        _dragPlot.ReleaseMouseCapture();

        if (_isShiftDragging)
        {
            // Shift+drag offset mode — nothing to finalize, offset was applied during move
            _isShiftDragging = false;
            _dragPlot = null;
            return;
        }

        var pos = _dragPlot.GetPlotPixelPosition(e);

        if (_isSyncDragging)
        {
            ClearSelectionOverlay(_dragPlot);
            var a = _dragPlot.Plot.GetCoordinates(_dragStart).X;
            var b = _isDragging && Math.Abs(pos.X - _dragStart.X) > 5 ? _dragPlot.Plot.GetCoordinates(pos).X : a;
            _isSyncDragging = false;
            _isDragging = false;
            _dragPlot = null;
            _vm?.SetDeltaSync(a, b);
            return;
        }

        if (_isDragging)
        {
            var x1 = Math.Min(_dragStart.X, pos.X);
            var y1 = Math.Min(_dragStart.Y, pos.Y);
            var x2 = Math.Max(_dragStart.X, pos.X);
            var y2 = Math.Max(_dragStart.Y, pos.Y);

            if (x2 - x1 > 5 && y2 - y1 > 5)
            {
                // Convert pixel rectangle to data coordinates
                var topLeft = _dragPlot.Plot.GetCoordinates(new Pixel(x1, y1));
                var bottomRight = _dragPlot.Plot.GetCoordinates(new Pixel(x2, y2));

                _hasManualZoom = true;
                _dragPlot.Plot.Axes.SetLimitsX(topLeft.X, bottomRight.X);
                _dragPlot.Plot.Axes.SetLimitsY(bottomRight.Y, topLeft.Y);

                // Zoom Together — sync X axis to all other data graphs
                if (_vm?.ZoomTogether == true)
                {
                    foreach (var p in DataPlots)
                    {
                        if (p == _dragPlot) continue;
                        p.Plot.Axes.SetLimitsX(topLeft.X, bottomRight.X);
                        p.Refresh();
                    }
                }
            }

            // Remove the selection rectangle overlay
            ClearSelectionOverlay(_dragPlot);
            _dragPlot.Refresh();
        }

        _dragPlot = null;
        _isDragging = false;
    }

    private static void DrawSelectionOverlay(WpfPlot plot, Pixel start, Pixel end)
    {
        ClearSelectionOverlay(plot);

        var p1 = plot.Plot.GetCoordinates(start);
        var p2 = plot.Plot.GetCoordinates(end);
        var color = new ScottPlot.Color(0, 216, 138, 180);

        foreach (var line in new ScottPlot.Plottables.AxisLine[]
                 {
                     plot.Plot.Add.HorizontalLine(Math.Max(p1.Y, p2.Y)),
                     plot.Plot.Add.HorizontalLine(Math.Min(p1.Y, p2.Y)),
                     plot.Plot.Add.VerticalLine(Math.Min(p1.X, p2.X)),
                     plot.Plot.Add.VerticalLine(Math.Max(p1.X, p2.X)),
                 })
        {
            line.Color = color;
            line.LineWidth = 1.5f;
            line.LinePattern = LinePattern.Dashed;
            line.LegendText = "__sel__";
            line.ExcludeFromLegend = true;
        }

        plot.Refresh();
    }

    private static void ClearSelectionOverlay(WpfPlot plot)
    {
        var toRemove = plot.Plot.GetPlottables()
            .OfType<ScottPlot.Plottables.AxisLine>()
            .Where(l => l.LegendText == "__sel__")
            .ToList();
        foreach (var p in toRemove)
            plot.Plot.Remove(p);
    }

    // ============ Notes: right-click a graph ============

    private void Plot_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not WpfPlot plot || _vm?.GetReferenceLap() is null) return;
        e.Handled = true;

        var x = plot.Plot.GetCoordinates(plot.GetPlotPixelPosition(e)).X;
        var menu = new ContextMenu { PlacementTarget = plot, Placement = PlacementMode.MousePoint };

        var add = new MenuItem { Header = "Add note here…" };
        add.Click += (_, _) => _vm.AddNoteAt(x);
        menu.Items.Add(add);

        // Offer to delete the note nearest the click if it's close (within 2% of the visible range).
        var range = plot.Plot.Axes.Bottom.Range;
        var nearest = _vm.Notes
            .Select(n => (Note: n, Dist: Math.Abs(NoteX(plot, n) - x)))
            .OrderBy(t => t.Dist)
            .FirstOrDefault();
        if (nearest.Note is not null && nearest.Dist < (range.Max - range.Min) * 0.02)
        {
            var delete = new MenuItem { Header = $"Delete note {nearest.Note.Number}: \"{Truncate(nearest.Note.Text, 30)}\"" };
            delete.Click += (_, _) => _vm.DeleteNoteCommand.Execute(nearest.Note);
            menu.Items.Add(delete);
        }

        menu.IsOpen = true;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private double NoteX(WpfPlot plot, NoteItem note) => _vm!.XAtPct(
        (plot == DeltaPlot || plot == ConsistencyPlot) ? _vm.GetReferenceLap() ?? note.Lap : note.Lap,
        note.Annotation.LapDistPct);

    private void AddNoteMarkers(WpfPlot plot)
    {
        if (_vm is null) return;
        foreach (var note in _vm.Notes)
        {
            var line = plot.Plot.Add.VerticalLine(NoteX(plot, note));
            line.Color = NoteColor.WithAlpha((byte)160);
            line.LineWidth = 1;
            line.LinePattern = LinePattern.Dotted;
            line.LegendText = "__note__";
            line.ExcludeFromLegend = true;
            line.LabelText = note.Number.ToString();
            line.LabelOppositeAxis = true;
            line.LabelFontColor = BgColor;
            line.LabelBackgroundColor = NoteColor;
            line.LabelFontSize = 10;
        }
    }

    // ============ Track Map drag-to-zoom (RenderTransform) ============

    private void TrackMap_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _trackMapDragStart = e.GetPosition(TrackMapClip);
        _trackMapDragging = false;
        TrackMapClip.CaptureMouse();
    }

    private void TrackMap_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(TrackMapClip);
        if (Math.Abs(pos.X - _trackMapDragStart.X) < 5 && Math.Abs(pos.Y - _trackMapDragStart.Y) < 5 && !_trackMapDragging)
            return;

        _trackMapDragging = true;

        if (_trackMapSelRect is null)
        {
            _trackMapSelRect = new Rectangle
            {
                Stroke = new SolidColorBrush(WpfColor.FromArgb(200, 0, 216, 138)),
                StrokeThickness = 1.5,
                Fill = new SolidColorBrush(WpfColor.FromArgb(30, 0, 216, 138)),
                IsHitTestVisible = false
            };
            TrackMapCanvas.Children.Add(_trackMapSelRect);
        }

        // Position in canvas space (inverse of current RenderTransform)
        var canvasStart = TrackMapCanvas.RenderTransform.Inverse?.Transform(_trackMapDragStart) ?? _trackMapDragStart;
        var canvasPos = TrackMapCanvas.RenderTransform.Inverse?.Transform(pos) ?? pos;

        Canvas.SetLeft(_trackMapSelRect, Math.Min(canvasStart.X, canvasPos.X));
        Canvas.SetTop(_trackMapSelRect, Math.Min(canvasStart.Y, canvasPos.Y));
        _trackMapSelRect.Width = Math.Abs(canvasPos.X - canvasStart.X);
        _trackMapSelRect.Height = Math.Abs(canvasPos.Y - canvasStart.Y);
    }

    private void TrackMap_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        TrackMapClip.ReleaseMouseCapture();

        if (_trackMapSelRect is not null)
        {
            TrackMapCanvas.Children.Remove(_trackMapSelRect);
            _trackMapSelRect = null;
        }

        if (!_trackMapDragging) return;
        _trackMapDragging = false;

        var pos = e.GetPosition(TrackMapClip);
        var sx1 = Math.Min(_trackMapDragStart.X, pos.X);
        var sy1 = Math.Min(_trackMapDragStart.Y, pos.Y);
        var sx2 = Math.Max(_trackMapDragStart.X, pos.X);
        var sy2 = Math.Max(_trackMapDragStart.Y, pos.Y);

        if (sx2 - sx1 < 5 || sy2 - sy1 < 5) return;

        var clipW = TrackMapClip.ActualWidth;
        var clipH = TrackMapClip.ActualHeight;
        if (clipW <= 0 || clipH <= 0) return;

        // Zoom to make the selection fill the clip
        var zoom = Math.Min(clipW / (sx2 - sx1), clipH / (sy2 - sy1));

        var curSx = TrackMapScale.ScaleX;
        var curSy = TrackMapScale.ScaleY;
        var curTx = TrackMapTranslate.X;
        var curTy = TrackMapTranslate.Y;

        // Center of selection in screen space → canvas space
        var canvasMidX = ((sx1 + sx2) / 2 - curTx) / curSx;
        var canvasMidY = ((sy1 + sy2) / 2 - curTy) / curSy;

        var newSx = curSx * zoom;
        var newSy = curSy * zoom;
        TrackMapScale.ScaleX = newSx;
        TrackMapScale.ScaleY = newSy;
        TrackMapTranslate.X = clipW / 2 - canvasMidX * newSx;
        TrackMapTranslate.Y = clipH / 2 - canvasMidY * newSy;
    }

    private void ResetTrackMapZoom()
    {
        TrackMapScale.ScaleX = 1;
        TrackMapScale.ScaleY = 1;
        TrackMapTranslate.X = 0;
        TrackMapTranslate.Y = 0;
    }

    private static void StylePlot(Plot plot)
    {
        plot.FigureBackground.Color = BgColor;
        plot.DataBackground.Color = BgColor;
        plot.Axes.Color(TextColor);
        plot.Grid.MajorLineColor = GridColor;
        plot.Grid.MinorLineColor = BgColor;
        plot.Axes.Bottom.FrameLineStyle.Color = GridColor;
        plot.Axes.Left.FrameLineStyle.Color = GridColor;
        plot.Axes.Top.FrameLineStyle.Color = GridColor;
        plot.Axes.Right.FrameLineStyle.Color = GridColor;
    }

    private void RedrawAll()
    {
        if (_vm is null) return;
        if (_resetZoom) _hasManualZoom = false;
        var previousLimits = !_hasManualZoom ? null : DataPlots.Select(p => p.Plot.Axes.GetLimits()).ToArray();
        if (_resetZoom) ResetTrackMapZoom();
        DrawTrackMap();
        var speedUnit = Units.SpeedUnit;
        DrawChannel(SpeedPlot, l => Convert(l.Speed, v => Units.Speed(v)), $"Speed ({speedUnit})", autoScaleY: true);
        DrawChannel(ThrottlePlot, l => Convert(l.Throttle, v => v * 100), "Throttle (%)", yMin: 0, yMax: 105);
        DrawChannel(BrakePlot, l => Convert(l.Brake, v => v * 100), "Brake (%)", yMin: 0, yMax: 105);
        DrawChannel(SteeringPlot, l => Convert(l.Steering, v => Units.Degrees(v)), "Steering (°)", autoScaleY: true);
        DrawGear();
        DrawDelta();
        DrawConsistency();
        if (previousLimits is not null)
        {
            for (var i = 0; i < DataPlots.Length; i++)
            {
                DataPlots[i].Plot.Axes.SetLimits(previousLimits[i]);
                DataPlots[i].Refresh();
            }
        }
        _resetZoom = false;
        UpdateCursor();
    }

    /// <summary>Clicking a lap in the sidebar focuses it (Shift+drag offset and map coloring).</summary>
    private void LapItem_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && IsInside<ButtonBase>(d)) return;
        if (e.OriginalSource is DependencyObject t && IsInside<TextBox>(t)) return;
        if (sender is FrameworkElement fe && fe.Tag is LoadedLap lap && _vm is not null)
            _vm.FocusedLap = lap;
    }

    private static bool IsInside<T>(DependencyObject d) where T : DependencyObject
    {
        for (DependencyObject? cur = d; cur is not null;
             cur = cur is Visual ? VisualTreeHelper.GetParent(cur) : LogicalTreeHelper.GetParent(cur))
            if (cur is T) return true;
        return false;
    }

    private void TrackMapCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DrawTrackMap();
    }

    // ============ Track Map ============

    /// <summary>How the racing line is colored: a value per track position plus a color ramp.</summary>
    private sealed record MapColoring(Func<double, double> ValueAtPct, double Min, double Max, WpfColor[] Stops,
        string Title, string Low, string High);

    private void DrawTrackMap()
    {
        _moveMapDots = null;
        TrackMapCanvas.Children.Clear();
        MapLegend.Children.Clear();
        if (_vm is null || _vm.LoadedLaps.Count == 0) return;

        var parent = TrackMapCanvas.Parent as FrameworkElement;
        var w = parent?.ActualWidth ?? TrackMapCanvas.ActualWidth;
        var h = parent?.ActualHeight ?? TrackMapCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;

        TrackMapCanvas.Width = w;
        TrackMapCanvas.Height = h;

        var map = _vm.TrackMap;
        if (map is null || map.X.Length < 2)
        {
            var msg = new TextBlock
            {
                Text = "No track map yet. Import a KML from the sidebar to add one.",
                Foreground = new SolidColorBrush(WpfColor.FromRgb(0x5A, 0x6A, 0x80)),
                FontSize = 11,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = Math.Max(0, w - 40)
            };
            Canvas.SetLeft(msg, 20);
            Canvas.SetTop(msg, h / 2 - 10);
            TrackMapCanvas.Children.Add(msg);
            return;
        }

        // Always render at full bounds — zoom is handled by RenderTransform on the Canvas
        var (minX, maxX, minY, maxY) = TrackMapPositioner.GetBounds(map);
        var rangeX = Math.Max(maxX - minX, 1);
        var rangeY = Math.Max(maxY - minY, 1);

        const double margin = 30.0;
        var availW = w - margin * 2;
        var availH = h - margin * 2;
        var scale = Math.Min(availW / rangeX, availH / rangeY);
        var offsetX = margin + (availW - rangeX * scale) / 2;
        var offsetY = margin + (availH - rangeY * scale) / 2;

        // Convert track coords to canvas coords (flip Y so positive Y = up)
        Point ToCanvas(double x, double y) => new(offsetX + (x - minX) * scale, h - offsetY - (y - minY) * scale);

        var step = Math.Max(1, map.X.Length / 600);
        var indices = Enumerable.Range(0, map.X.Length).Where(i => i % step == 0).Append(map.X.Length - 1).Distinct().ToList();
        var endpointGap = Math.Sqrt(Math.Pow(map.X[^1] - map.X[0], 2) + Math.Pow(map.Y[^1] - map.Y[0], 2));
        var closesLoop = endpointGap <= Math.Max(rangeX, rangeY) * 0.02;

        // Track outline
        var trackLine = new Polyline
        {
            Stroke = new SolidColorBrush(MapGray),
            StrokeThickness = 12,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        foreach (var i in indices) trackLine.Points.Add(ToCanvas(map.X[i], map.Y[i]));
        if (closesLoop) trackLine.Points.Add(ToCanvas(map.X[0], map.Y[0]));
        TrackMapCanvas.Children.Add(trackLine);

        // Colored racing line
        var coloring = BuildMapColoring();
        if (coloring is not null)
        {
            DrawColoredLine(map, indices, closesLoop, coloring, ToCanvas);
            DrawLegend(coloring);
        }

        if (_vm.DeltaSync is { IsPoint: false } section)
        {
            var highlight = new Polyline { Stroke = Brushes.White, StrokeThickness = 3, Opacity = .9 };
            for (int i = 0; i <= 100; i++)
            {
                var pos = TrackMapPositioner.GetPosition(map, section.StartPct + (section.EndPct - section.StartPct) * i / 100);
                highlight.Points.Add(ToCanvas(pos.x, pos.y));
            }
            TrackMapCanvas.Children.Add(highlight);
        }

        // S/F line marker, perpendicular-ish tick at the start of the path
        var sf = ToCanvas(map.X[0], map.Y[0]);
        TrackMapCanvas.Children.Add(new System.Windows.Shapes.Line
        {
            X1 = sf.X - 9,
            Y1 = sf.Y,
            X2 = sf.X + 9,
            Y2 = sf.Y,
            Stroke = Brushes.White,
            StrokeThickness = 3
        });

        // Note pins
        foreach (var note in _vm.Notes)
        {
            var p = TrackMapPositioner.GetPosition(map, note.Annotation.LapDistPct);
            var pin = ToCanvas(p.x, p.y);
            var badge = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(MapAmber),
                BorderBrush = new SolidColorBrush(WpfColor.FromRgb(0x0A, 0x0D, 0x12)),
                BorderThickness = new Thickness(2),
                ToolTip = note.Text,
                Child = new TextBlock
                {
                    Text = note.Number.ToString(),
                    FontSize = 9,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(WpfColor.FromRgb(0x0A, 0x0D, 0x12)),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center
                }
            };
            Canvas.SetLeft(badge, pin.X + 6);
            Canvas.SetTop(badge, pin.Y - 22);
            TrackMapCanvas.Children.Add(badge);
        }

        _moveMapDots = () =>
        {
            foreach (var marker in _dots) TrackMapCanvas.Children.Remove(marker);
            _dots.Clear();
            // Position dots for each loaded lap
            foreach (var lap in _vm.LoadedLaps)
            {
                var xs = _vm.GetXValues(lap);
                if (_vm.CursorPosition < xs[0] || _vm.CursorPosition > xs[^1]) continue;
                var bin = Math.Clamp(_vm.GetBinForCursor(lap, _vm.CursorPosition), 0, lap.Data.Bins - 1);
                var pos = TrackMapPositioner.GetPosition(map, lap.Data.LapDistPct[bin]);
                var dot = ToCanvas(pos.x, pos.y);
                var ellipse = new Ellipse
                {
                    Width = 14,
                    Height = 14,
                    Fill = new SolidColorBrush(WpfColor.FromRgb(lap.PlotColor.R, lap.PlotColor.G, lap.PlotColor.B)),
                    Stroke = Brushes.White,
                    StrokeThickness = 2
                };
                Canvas.SetLeft(ellipse, dot.X - 7);
                Canvas.SetTop(ellipse, dot.Y - 7);
                _dots.Add(ellipse);
                TrackMapCanvas.Children.Add(ellipse);
            }
        };
        _moveMapDots();
    }
    private Action? _moveMapDots;
    private readonly List<Ellipse> _dots = new();

    /// <summary>Draws the line in color buckets (one Path per bucket) so a 1000-point lap stays cheap to render.</summary>
    private void DrawColoredLine(TrackMapData map, List<int> indices, bool closesLoop, MapColoring coloring, Func<double, double, Point> toCanvas)
    {
        const int buckets = 32;
        var geometries = new StreamGeometry[buckets];
        var contexts = new StreamGeometryContext?[buckets];
        var span = coloring.Max - coloring.Min;

        var segments = indices.Count - 1 + (closesLoop ? 1 : 0);
        for (var s = 0; s < segments; s++)
        {
            var a = indices[s];
            var b = s + 1 < indices.Count ? indices[s + 1] : indices[0];
            var pct = (map.CumulativePct[a] + (b > a ? map.CumulativePct[b] : 1.0)) / 2;
            var value = coloring.ValueAtPct(pct);
            if (!double.IsFinite(value)) continue; // partial coverage leaves the unrecorded path gray
            var t = span > 1e-9 ? Math.Clamp((value - coloring.Min) / span, 0, 1) : 0.5;
            var bucket = (int)Math.Round(t * (buckets - 1));

            if (contexts[bucket] is null)
            {
                geometries[bucket] = new StreamGeometry();
                contexts[bucket] = geometries[bucket].Open();
            }
            contexts[bucket]!.BeginFigure(toCanvas(map.X[a], map.Y[a]), isFilled: false, isClosed: false);
            contexts[bucket]!.LineTo(toCanvas(map.X[b], map.Y[b]), isStroked: true, isSmoothJoin: true);
        }

        for (var k = 0; k < buckets; k++)
        {
            if (contexts[k] is null) continue;
            contexts[k]!.Close();
            geometries[k].Freeze();
            TrackMapCanvas.Children.Add(new Path
            {
                Data = geometries[k],
                Stroke = new SolidColorBrush(Ramp(coloring.Stops, (double)k / (buckets - 1))),
                StrokeThickness = 5,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });
        }
    }

    private MapColoring? BuildMapColoring()
    {
        if (_vm is null) return null;
        var reference = _vm.GetReferenceLap();
        var focus = _vm.FocusedLap ?? reference;
        if (focus is null) return null;

        float[] Values(float[] src, Func<float, double> f) => src.Select(v => (float)f(v)).ToArray();
        Func<double, double> At(LoadedLap lap, float[] values) =>
            pct => LapCompareViewModel.MapValueAtPct(lap.Data, values, pct);

        switch (_vm.MapColorMode)
        {
            case MapColorMode.Throttle:
                return new MapColoring(At(focus, focus.Data.Throttle), 0, 1, ColorSchemes.Get(MapColorMode.Throttle),
                    $"Throttle · {LapName(focus)}", "0%", "100%");

            case MapColorMode.Brake:
                return new MapColoring(At(focus, focus.Data.Brake), 0, 1, ColorSchemes.Get(MapColorMode.Brake),
                    $"Brake · {LapName(focus)}", "0%", "100%");

            case MapColorMode.Delta:
                {
                    var compared = ReferenceEquals(focus, reference)
                        ? _vm.LoadedLaps.FirstOrDefault(l => !l.IsReference)
                        : focus;
                    if (reference is null || compared is null)
                        return new MapColoring(_ => 0, 0, 1, new[] { MapGray, MapGray }, "Delta needs a second lap", "", "");

                    // Time gained or lost per stretch of track: slope of the cumulative delta, smoothed.
                    var cumulative = DeltaAnalyzer.Compare(reference.Data, compared.Data).CumulativeDelta;
                    const int window = 8;
                    var rate = new float[cumulative.Length];
                    for (var i = 0; i < rate.Length; i++)
                        rate[i] = cumulative[Math.Min(i + window, rate.Length - 1)] - cumulative[Math.Max(i - window, 0)];
                    var limit = Math.Max(rate.Max(v => Math.Abs(v)), 1e-3);
                    return new MapColoring(At(compared, rate), -limit, limit, ColorSchemes.Get(MapColorMode.Delta),
                        $"{LapName(compared)} vs {LapName(reference)}", "gaining", "losing");
                }

            case MapColorMode.Consistency:
                {
                    var result = _vm.ComputeConsistency();
                    if (result is null)
                        return new MapColoring(_ => 0, 0, 1, new[] { MapGray, MapGray }, "Consistency needs two or more laps", "", "");
                    var spread = Values(result.StdDevSpeed, v => Units.Speed(v));
                    return new MapColoring(At(_vm.LoadedLaps[0], spread), 0, Math.Max(spread.Max(), 0.1),
                        ColorSchemes.Get(MapColorMode.Consistency), $"Speed spread · {result.LapCount} laps", "steady", "varies");
                }

            default:
                {
                    var speed = Values(focus.Data.Speed, v => Units.Speed(v));
                    return new MapColoring(At(focus, speed), speed.Min(), speed.Max(), ColorSchemes.Get(MapColorMode.Speed),
                        $"Speed · {LapName(focus)}", $"{speed.Min():0} {Units.SpeedUnit}", $"{speed.Max():0} {Units.SpeedUnit}");
                }
        }
    }

    private static string LapName(LoadedLap lap) => lap.Label.Split(' ')[0];

    private void DrawLegend(MapColoring coloring)
    {
        var dim = new SolidColorBrush(WpfColor.FromRgb(0x8F, 0xA0, 0xB6));
        MapLegend.Children.Add(new TextBlock { Text = coloring.Title, Foreground = dim, FontSize = 10, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = System.Windows.VerticalAlignment.Center });
        if (string.IsNullOrEmpty(coloring.Low)) return;

        var gradient = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        for (var i = 0; i < coloring.Stops.Length; i++)
            gradient.GradientStops.Add(new GradientStop(coloring.Stops[i], coloring.Stops.Length == 1 ? 0 : (double)i / (coloring.Stops.Length - 1)));

        MapLegend.Children.Add(new TextBlock { Text = coloring.Low, Foreground = dim, FontSize = 10, VerticalAlignment = System.Windows.VerticalAlignment.Center });
        MapLegend.Children.Add(new Border { Width = 90, Height = 6, CornerRadius = new CornerRadius(3), Background = gradient, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = System.Windows.VerticalAlignment.Center });
        MapLegend.Children.Add(new TextBlock { Text = coloring.High, Foreground = dim, FontSize = 10, VerticalAlignment = System.Windows.VerticalAlignment.Center });
    }

    /// <summary>Piecewise-linear color ramp through evenly spaced stops.</summary>
    private static WpfColor Ramp(WpfColor[] stops, double t)
    {
        if (stops.Length == 1) return stops[0];
        var pos = Math.Clamp(t, 0, 1) * (stops.Length - 1);
        var i = Math.Min((int)pos, stops.Length - 2);
        var f = pos - i;
        byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * f);
        return WpfColor.FromRgb(Mix(stops[i].R, stops[i + 1].R), Mix(stops[i].G, stops[i + 1].G), Mix(stops[i].B, stops[i + 1].B));
    }

    // ============ Data channel graphs ============

    private void DrawChannel(WpfPlot plotControl, Func<ResampledLap, double[]> getY,
        string yLabel, double yMin = double.NaN, double yMax = double.NaN, bool autoScaleY = false)
    {
        plotControl.Plot.Clear();
        plotControl.Plot.Axes.Rules.Clear();
        if (_vm is null || _vm.LoadedLaps.Count == 0) { plotControl.Refresh(); return; }

        double xMin = double.PositiveInfinity, xMax = double.NegativeInfinity;
        double computedYMin = double.MaxValue, computedYMax = double.MinValue;

        foreach (var lap in _vm.LoadedLaps)
        {
            var xs = _vm.GetXValues(lap);
            var ys = getY(lap.Data);
            var line = plotControl.Plot.Add.ScatterLine(xs, ys);
            line.Color = lap.PlotColor;
            line.LineWidth = lap.IsReference ? 2f : 1.8f;

            if (xs.Length > 0) { xMin = Math.Min(xMin, xs[0]); xMax = Math.Max(xMax, xs[^1]); }
            for (var i = 0; i < ys.Length; i++)
            {
                if (ys[i] < computedYMin) computedYMin = ys[i];
                if (ys[i] > computedYMax) computedYMax = ys[i];
            }
        }

        AddNoteMarkers(plotControl);
        plotControl.Plot.YLabel(yLabel);
        plotControl.Plot.XLabel(_vm.XAxisLabel);

        if (autoScaleY)
        {
            var pad = (computedYMax - computedYMin) * 0.08;
            if (pad < 0.1) pad = 0.1;
            plotControl.Plot.Axes.SetLimitsY(computedYMin - pad, computedYMax + pad);
        }
        else if (!double.IsNaN(yMin) && !double.IsNaN(yMax))
        {
            plotControl.Plot.Axes.SetLimitsY(yMin, yMax);
        }

        plotControl.Plot.Axes.SetLimitsX(xMin, xMax);
        ApplyZoomLimits(plotControl, xMax - xMin);
        plotControl.Refresh();
    }

    private void DrawGear()
    {
        GearPlot.Plot.Clear();
        GearPlot.Plot.Axes.Rules.Clear();
        if (_vm is null || _vm.LoadedLaps.Count == 0) { GearPlot.Refresh(); return; }

        double xMin = double.PositiveInfinity, xMax = double.NegativeInfinity;
        var maxGear = 1;

        foreach (var lap in _vm.LoadedLaps)
        {
            var xs = _vm.GetXValues(lap);
            var ys = new double[lap.Data.Gear.Length];
            for (var i = 0; i < lap.Data.Gear.Length; i++)
            {
                ys[i] = lap.Data.Gear[i];
                if (lap.Data.Gear[i] > maxGear) maxGear = lap.Data.Gear[i];
            }

            var line = GearPlot.Plot.Add.ScatterLine(xs, ys);
            line.Color = lap.PlotColor;
            line.LineWidth = lap.IsReference ? 2f : 1.8f;

            if (xs.Length > 0) { xMin = Math.Min(xMin, xs[0]); xMax = Math.Max(xMax, xs[^1]); }
        }

        AddNoteMarkers(GearPlot);
        GearPlot.Plot.YLabel("Gear");
        GearPlot.Plot.XLabel(_vm.XAxisLabel);
        GearPlot.Plot.Axes.SetLimitsY(-0.5, maxGear + 0.5);
        GearPlot.Plot.Axes.SetLimitsX(xMin, xMax);
        ApplyZoomLimits(GearPlot, xMax - xMin);
        GearPlot.Refresh();
    }

    private void DrawDelta()
    {
        DeltaPlot.Plot.Clear();
        DeltaPlot.Plot.Axes.Rules.Clear();
        if (_vm is null || _vm.LoadedLaps.Count < 2) { DeltaPlot.Refresh(); return; }

        var refLap = _vm.GetReferenceLap();
        if (refLap is null) { DeltaPlot.Refresh(); return; }

        var comparisonXs = _vm.GetComparisonXValues();
        double maxAbsDelta = 0;

        var zeroLine = DeltaPlot.Plot.Add.HorizontalLine(0);
        zeroLine.Color = TextColor;
        zeroLine.LineWidth = 1;
        zeroLine.LinePattern = LinePattern.Dashed;

        var sync = _vm.DeltaSync;
        if (sync is not null)
        {
            var xa = _vm.XAtPct(refLap, sync.StartPct);
            if (sync.IsPoint)
            {
                var anchor = DeltaPlot.Plot.Add.VerticalLine(xa);
                anchor.Color = TextColor;
                anchor.LineWidth = 1.5f;
                anchor.LinePattern = LinePattern.Dashed;
                anchor.ExcludeFromLegend = true;
            }
            else
            {
                var span = DeltaPlot.Plot.Add.HorizontalSpan(xa, _vm.XAtPct(refLap, sync.EndPct));
                span.FillStyle.Color = new ScottPlot.Color(0x3F, 0xC9, 0xF5, 28);
                span.LineStyle.Width = 0;
            }
        }

        foreach (var lap in _vm.LoadedLaps)
        {
            if (lap.IsReference) continue;
            var delta = DeltaAnalyzer.Compare(refLap.Data, lap.Data);
            if (sync is not null)
                delta = sync.IsPoint
                    ? DeltaAnalyzer.SyncAt(delta, (float)sync.StartPct)
                    : DeltaAnalyzer.SyncSection(delta, (float)sync.StartPct, (float)sync.EndPct);
            var xs = comparisonXs;
            var ys = ToDoubles(delta.CumulativeDelta);

            var line = DeltaPlot.Plot.Add.ScatterLine(xs, ys);
            line.Color = lap.PlotColor;
            line.LineWidth = 2f;

            for (var i = 0; i < ys.Length; i++)
                if (Math.Abs(ys[i]) > maxAbsDelta) maxAbsDelta = Math.Abs(ys[i]);
        }

        AddNoteMarkers(DeltaPlot);
        DeltaPlot.Plot.YLabel("Delta (s)");
        DeltaPlot.Plot.XLabel(_vm.XAxisLabel);
        var yPad = Math.Max(maxAbsDelta * 0.15, 0.2);
        DeltaPlot.Plot.Axes.SetLimitsY(-(maxAbsDelta + yPad), maxAbsDelta + yPad);
        DeltaPlot.Plot.Axes.SetLimitsX(comparisonXs[0], comparisonXs[^1]);
        ApplyZoomLimits(DeltaPlot, comparisonXs[^1] - comparisonXs[0]);
        DeltaPlot.Refresh();
    }

    private void DrawConsistency()
    {
        ConsistencyPlot.Plot.Clear();
        ConsistencyPlot.Plot.Axes.Rules.Clear();
        var result = _vm?.ComputeConsistency();
        if (_vm is null || result is null) { ConsistencyPlot.Refresh(); return; }

        var xs = _vm.GetComparisonXValues();
        var ys = result.StdDevSpeed.Select(v => (double)Units.Speed(v)).ToArray();

        var fill = ConsistencyPlot.Plot.Add.FillY(xs, ys, new double[ys.Length]);
        fill.FillColor = NoteColor.WithAlpha((byte)60);
        fill.LineColor = NoteColor;
        fill.LineWidth = 1.5f;

        AddNoteMarkers(ConsistencyPlot);
        ConsistencyPlot.Plot.YLabel($"Spread ({Units.SpeedUnit})");
        ConsistencyPlot.Plot.XLabel(_vm.XAxisLabel);
        ConsistencyPlot.Plot.Axes.SetLimitsY(0, Math.Max(ys.Max() * 1.15, 1));
        ConsistencyPlot.Plot.Axes.SetLimitsX(xs[0], xs[^1]);
        ApplyZoomLimits(ConsistencyPlot, xs[^1] - xs[0]);
        ConsistencyPlot.Refresh();
    }

    // ============ Cursor ============

    private void UpdateCursor()
    {
        if (_vm is null || _vm.LoadedLaps.Count == 0) return;

        _moveMapDots?.Invoke();

        // Add/update cursor lines on data plots
        foreach (var p in DataPlots)
        {
            var toRemove = p.Plot.GetPlottables()
                .OfType<ScottPlot.Plottables.VerticalLine>()
                .Where(v => v.LegendText == "__cursor__")
                .ToList();
            foreach (var old in toRemove)
                p.Plot.Remove(old);

            var cursor = p.Plot.Add.VerticalLine(_vm.CursorPosition);
            cursor.Color = new ScottPlot.Color(0xFF, 0xFF, 0xFF, 120);
            cursor.LineWidth = 1.5f;
            cursor.LinePattern = LinePattern.Solid;
            cursor.LegendText = "__cursor__";
            cursor.ExcludeFromLegend = true;

            p.Refresh();
        }
    }

    // ============ Zoom ============

    private static void ApplyZoomLimits(WpfPlot plotControl, double xMax)
    {
        if (xMax <= 0) return;

        plotControl.Plot.Axes.Rules.Add(new ScottPlot.AxisRules.MinimumSpan(
            xAxis: plotControl.Plot.Axes.Bottom,
            yAxis: plotControl.Plot.Axes.Left,
            xSpan: Math.Min(1.0, xMax),
            ySpan: 0.01));

        plotControl.Plot.Axes.Rules.Add(new ScottPlot.AxisRules.MaximumSpan(
            xAxis: plotControl.Plot.Axes.Bottom,
            yAxis: plotControl.Plot.Axes.Left,
            xSpan: xMax * 1.05,
            ySpan: double.MaxValue));
    }

    // ============ Helpers ============

    private static double[] ToDoubles(float[] src)
    {
        var dst = new double[src.Length];
        for (var i = 0; i < src.Length; i++) dst[i] = src[i];
        return dst;
    }

    private static double[] Convert(float[] src, Func<float, double> f)
    {
        var dst = new double[src.Length];
        for (var i = 0; i < src.Length; i++) dst[i] = f(src[i]);
        return dst;
    }
}
