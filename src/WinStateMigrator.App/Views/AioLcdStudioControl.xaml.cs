using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WinStateMigrator.App.ViewModels;

namespace WinStateMigrator.App.Views;

public partial class AioLcdStudioControl : UserControl
{
    private enum DragMode
    {
        None,
        Move,
        Resize
    }

    private const double CenterSnapThresholdPx = 6.0;
    private const double EdgeMarginSnapPx = 8.0;
    private const double EdgeSnapThresholdPx = 5.0;
    private const double GridSnapThresholdPx = 3.0;

    private DragMode _dragMode = DragMode.None;
    private AioLcdWidgetItemViewModel? _dragWidget;
    private Point _dragOriginPointer;
    private double _dragOriginX;
    private double _dragOriginY;
    private double _dragOriginW;
    private double _dragOriginH;

    public AioLcdStudioControl()
    {
        InitializeComponent();
        IsVisibleChanged += OnStudioVisibleChanged;
    }

    private AioLcdStudioViewModel? ViewModel => DataContext as AioLcdStudioViewModel;

    private void OnStudioVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        ViewModel?.SetActiveViewVisibility(IsVisible);
    }

    private void LcdStageCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        LcdStageCanvas.Focus();
    }

    private void LcdStageCanvas_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            _dragWidget = null;
            ViewModel?.NotifyWidgetGeometryCommitted();
        }
    }

    private void LcdStageCanvas_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null || vm.SelectedWidget is null)
        {
            return;
        }

        double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 8.0 : 1.0;

        switch (e.Key)
        {
            case Key.Left:
                vm.NudgeSelectedWidget(-step, 0);
                e.Handled = true;
                break;

            case Key.Right:
                vm.NudgeSelectedWidget(step, 0);
                e.Handled = true;
                break;

            case Key.Up:
                vm.NudgeSelectedWidget(0, -step);
                e.Handled = true;
                break;

            case Key.Down:
                vm.NudgeSelectedWidget(0, step);
                e.Handled = true;
                break;

            case Key.Delete:
                if (vm.RemoveSelectedWidgetCommand.CanExecute(null))
                {
                    vm.RemoveSelectedWidgetCommand.Execute(null);
                    e.Handled = true;
                }
                break;
        }
    }

    private void WidgetItem_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null || sender is not FrameworkElement fe || fe.DataContext is not AioLcdWidgetItemViewModel widget)
        {
            return;
        }

        vm.SelectedWidget = widget;
        LcdStageCanvas.Focus();

        _dragMode = DragMode.Move;
        _dragWidget = widget;
        _dragOriginPointer = e.GetPosition(LcdStageCanvas);
        _dragOriginX = widget.X;
        _dragOriginY = widget.Y;

        fe.CaptureMouse();
        e.Handled = true;
    }

    private void WidgetItem_MouseMove(object sender, MouseEventArgs e)
    {
        var vm = ViewModel;
        if (_dragMode != DragMode.Move ||
            _dragWidget is null ||
            vm is null ||
            sender is not FrameworkElement fe ||
            !fe.IsMouseCaptured)
        {
            return;
        }

        var current = e.GetPosition(LcdStageCanvas);
        double maxX = Math.Max(0.0, vm.CanvasWidth - _dragWidget.Width);
        double maxY = Math.Max(0.0, vm.CanvasHeight - _dragWidget.Height);

        double rawX = Math.Clamp(_dragOriginX + (current.X - _dragOriginPointer.X), 0.0, maxX);
        double rawY = Math.Clamp(_dragOriginY + (current.Y - _dragOriginPointer.Y), 0.0, maxY);

        bool snapActive = vm.SnapToGuides && (Keyboard.Modifiers & ModifierKeys.Shift) == 0;
        if (snapActive)
        {
            rawX = SnapAxisWithGuides(
                rawX,
                _dragWidget.Width,
                vm.CanvasWidth,
                vm.GridStep,
                out bool centerXAligned);
            rawY = SnapAxisWithGuides(
                rawY,
                _dragWidget.Height,
                vm.CanvasHeight,
                vm.GridStep,
                out bool centerYAligned);

            vm.ShowVerticalCenterGuide = centerXAligned;
            vm.ShowHorizontalCenterGuide = centerYAligned;
        }
        else
        {
            vm.ShowVerticalCenterGuide = false;
            vm.ShowHorizontalCenterGuide = false;
        }

        _dragWidget.X = Math.Clamp(rawX, 0.0, maxX);
        _dragWidget.Y = Math.Clamp(rawY, 0.0, maxY);
    }

    private void WidgetItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.IsMouseCaptured)
        {
            fe.ReleaseMouseCapture();
        }

        if (_dragMode == DragMode.Move)
        {
            _dragMode = DragMode.None;
            _dragWidget = null;
            ViewModel?.NotifyWidgetGeometryCommitted();
            e.Handled = true;
        }
    }

    private void ResizeThumb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null || sender is not FrameworkElement fe || fe.DataContext is not AioLcdWidgetItemViewModel widget)
        {
            return;
        }

        vm.SelectedWidget = widget;
        LcdStageCanvas.Focus();

        _dragMode = DragMode.Resize;
        _dragWidget = widget;
        _dragOriginPointer = e.GetPosition(LcdStageCanvas);
        _dragOriginW = widget.Width;
        _dragOriginH = widget.Height;

        fe.CaptureMouse();
        e.Handled = true;
    }

    private void ResizeThumb_MouseMove(object sender, MouseEventArgs e)
    {
        var vm = ViewModel;
        if (_dragMode != DragMode.Resize ||
            _dragWidget is null ||
            vm is null ||
            sender is not FrameworkElement fe ||
            !fe.IsMouseCaptured)
        {
            return;
        }

        var current = e.GetPosition(LcdStageCanvas);
        double maxW = Math.Max(24.0, vm.CanvasWidth - _dragWidget.X);
        double maxH = Math.Max(16.0, vm.CanvasHeight - _dragWidget.Y);

        double rawW = Math.Clamp(_dragOriginW + (current.X - _dragOriginPointer.X), 24.0, maxW);
        double rawH = Math.Clamp(_dragOriginH + (current.Y - _dragOriginPointer.Y), 16.0, maxH);

        bool snapActive = vm.SnapToGuides && (Keyboard.Modifiers & ModifierKeys.Shift) == 0;
        if (snapActive && vm.GridStep > 1)
        {
            rawW = SnapToGridSoft(rawW, vm.GridStep, GridSnapThresholdPx);
            rawH = SnapToGridSoft(rawH, vm.GridStep, GridSnapThresholdPx);
        }

        _dragWidget.Width = Math.Clamp(rawW, 24.0, maxW);
        _dragWidget.Height = Math.Clamp(rawH, 16.0, maxH);
    }

    private void ResizeThumb_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.IsMouseCaptured)
        {
            fe.ReleaseMouseCapture();
        }

        if (_dragMode == DragMode.Resize)
        {
            _dragMode = DragMode.None;
            _dragWidget = null;
            ViewModel?.NotifyWidgetGeometryCommitted();
            e.Handled = true;
        }
    }

    private static double SnapAxisWithGuides(
        double pos,
        double size,
        double canvasSize,
        int gridStep,
        out bool centerAligned)
    {
        double canvasCenter = canvasSize * 0.5;
        double widgetCenter = pos + size * 0.5;

        if (Math.Abs(widgetCenter - canvasCenter) <= CenterSnapThresholdPx)
        {
            centerAligned = true;
            return canvasCenter - size * 0.5;
        }

        centerAligned = false;

        if (Math.Abs(pos - EdgeMarginSnapPx) <= EdgeSnapThresholdPx)
        {
            return EdgeMarginSnapPx;
        }

        double rightEdge = pos + size;
        double rightTarget = canvasSize - EdgeMarginSnapPx;
        if (Math.Abs(rightEdge - rightTarget) <= EdgeSnapThresholdPx)
        {
            return rightTarget - size;
        }

        if (gridStep > 1)
        {
            return SnapToGridSoft(pos, gridStep, GridSnapThresholdPx);
        }

        return pos;
    }

    private static double SnapToGridSoft(double value, int step, double threshold)
    {
        double nearest = Math.Round(value / step) * step;
        return Math.Abs(value - nearest) <= threshold ? nearest : value;
    }
}
