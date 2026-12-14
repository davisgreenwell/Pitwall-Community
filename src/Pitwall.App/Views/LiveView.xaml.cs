using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Pitwall.App.ViewModels;

namespace Pitwall.App.Views;

public partial class LiveView : UserControl
{
    private Rectangle? _steeringBar;
    private Line? _centerLine;

    public LiveView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is LiveViewModel oldVm)
            oldVm.PropertyChanged -= OnVmPropertyChanged;
        if (e.NewValue is LiveViewModel newVm)
            newVm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "SteeringAngle" or "SteeringMax")
            Dispatcher.BeginInvoke(UpdateSteeringBar);
        else if (e.PropertyName is "DeltaValue" or "DeltaBrush")
            Dispatcher.BeginInvoke(UpdateDeltaBar);
    }

    // ============ Delta bar: grows from the center in the gaining/losing colors ============

    private Rectangle? _deltaBar;

    private void DeltaCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DeltaCanvas.Children.Clear();
        var h = DeltaCanvas.ActualHeight;
        DeltaCanvas.Children.Add(new Line
        {
            X1 = DeltaCanvas.ActualWidth / 2, X2 = DeltaCanvas.ActualWidth / 2, Y1 = 0, Y2 = h,
            Stroke = new SolidColorBrush(Color.FromRgb(0x5A, 0x6A, 0x80)), StrokeThickness = 1
        });
        _deltaBar = new Rectangle { Height = h };
        DeltaCanvas.Children.Add(_deltaBar);
        UpdateDeltaBar();
    }

    private void UpdateDeltaBar()
    {
        if (_deltaBar is null || DataContext is not LiveViewModel vm) return;
        var center = DeltaCanvas.ActualWidth / 2;
        if (double.IsNaN(vm.DeltaValue)) { _deltaBar.Width = 0; return; }

        var normalized = Math.Clamp(vm.DeltaValue / LiveViewModel.DeltaBarRange, -1.0, 1.0);
        var width = Math.Abs(normalized) * center;
        _deltaBar.Width = width;
        _deltaBar.Fill = vm.DeltaBrush;
        // Slower grows right (like a time gap behind), faster grows left.
        Canvas.SetLeft(_deltaBar, normalized <= 0 ? center - width : center);
    }

    private void SteeringCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SetupSteeringVisuals();
        UpdateSteeringBar();
    }

    private void SetupSteeringVisuals()
    {
        SteeringCanvas.Children.Clear();

        var w = SteeringCanvas.ActualWidth;
        var h = SteeringCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;

        // Center reference line
        _centerLine = new Line
        {
            X1 = w / 2, Y1 = 0,
            X2 = w / 2, Y2 = h,
            Stroke = new SolidColorBrush(Color.FromRgb(0x5A, 0x6A, 0x80)),
            StrokeThickness = 1
        };
        SteeringCanvas.Children.Add(_centerLine);

        // The bar that fills from center outward
        _steeringBar = new Rectangle
        {
            Height = h,
            Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0xB5, 0x47)), // Warn color
            RadiusX = 0, RadiusY = 0
        };
        SteeringCanvas.Children.Add(_steeringBar);
    }

    private void UpdateSteeringBar()
    {
        if (_steeringBar is null || SteeringCanvas.ActualWidth <= 0) return;
        var vm = DataContext as LiveViewModel;
        if (vm is null) return;

        var w = SteeringCanvas.ActualWidth;
        var center = w / 2;
        var maxAngle = vm.SteeringMax;
        if (maxAngle < 0.01) maxAngle = 1;

        // Normalize: -1 to +1
        var normalized = vm.SteeringAngle / maxAngle;
        normalized = Math.Clamp(normalized, -1.0, 1.0);

        var barWidth = Math.Abs(normalized) * center;

        if (normalized >= 0)
        {
            // Steering right: bar grows from center to the right
            Canvas.SetLeft(_steeringBar, center);
            _steeringBar.Width = barWidth;
        }
        else
        {
            // Steering left: bar grows from center to the left
            Canvas.SetLeft(_steeringBar, center - barWidth);
            _steeringBar.Width = barWidth;
        }
    }
}
