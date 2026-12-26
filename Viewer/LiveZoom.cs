// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ReolinkManager;

/// <summary>Lets the wheel zoom the picture of a large live window and a drag move it, with the same steps as the player.
/// The pictures lie over each other and show the same camera, so they zoom together: a change of quality keeps the part in view.</summary>
internal sealed class LiveZoom
{
    private const double MaxZoom = 8;
    private readonly FrameworkElement _screen;
    private readonly Image[] _pictures;
    private readonly ScaleTransform _scale = new();
    // The part of the picture in view, in fractions of its width and height.
    private Rect _view = new(0, 0, 1, 1);
    private Point? _dragFrom;

    /// <summary>The pictures are centered in screen. The last one that has a source is the one in view.</summary>
    internal LiveZoom(FrameworkElement screen, params Image[] pictures)
    {
        _screen = screen;
        _pictures = pictures;
        foreach (var picture in pictures) picture.RenderTransform = _scale;
        screen.MouseWheel += (_, e) =>
        {
            e.Handled = true;
            ZoomAt(e.GetPosition(screen), Math.Pow(1.25, e.Delta / 120.0));
        };
        screen.MouseLeftButtonDown += (_, e) => { if (_view.Width < 1 && screen.CaptureMouse()) _dragFrom = e.GetPosition(screen); };
        screen.MouseMove += (_, e) => { if (_dragFrom != null) DragTo(e.GetPosition(screen)); };
        screen.MouseLeftButtonUp += (_, _) => screen.ReleaseMouseCapture();
        screen.LostMouseCapture += (_, _) =>
        {
            _dragFrom = null;
            screen.Cursor = null;
        };
    }

    // The point under the mouse stays where it is, unless the edge of the picture would come into view.
    private void ZoomAt(Point mouse, double factor)
    {
        if (PictureArea() is not Rect area) return;
        double size = Math.Clamp(_view.Width / factor, 1 / MaxZoom, 1);
        if (size > 0.999) size = 1; // Rounding must not leave it a hair short of the whole picture.
        double x = (mouse.X - area.X) / area.Width, y = (mouse.Y - area.Y) / area.Height;
        MoveView(_view.X + x * (_view.Width - size), _view.Y + y * (_view.Height - size), size);
    }

    private void DragTo(Point mouse)
    {
        if (_dragFrom is not Point from || PictureArea() is not Rect area) return;
        var moved = mouse - from;
        _dragFrom = mouse;
        _screen.Cursor = Cursors.SizeAll;
        MoveView(_view.X - moved.X / area.Width * _view.Width, _view.Y - moved.Y / area.Height * _view.Height, _view.Width);
    }

    // Everything is in fractions of the picture, so it still fits after the window or the source has changed.
    private void MoveView(double x, double y, double size)
    {
        double hidden = 1 - size;
        _view = new Rect(Math.Clamp(x, 0, hidden), Math.Clamp(y, 0, hidden), size, size);
        _scale.ScaleX = _scale.ScaleY = 1 / size;
        // Scaling around this point brings the left and top of the view to the left and top of the picture's place.
        var origin = hidden > 0 ? new Point(_view.X / hidden, _view.Y / hidden) : new Point();
        foreach (var picture in _pictures) picture.RenderTransformOrigin = origin;
    }

    // Where the picture lies without the zoom. A window of another shape has bars beside it.
    private Rect? PictureArea()
    {
        if (_pictures.LastOrDefault(p => p is { Source: not null, ActualWidth: > 0, ActualHeight: > 0 }) is not { } picture) return null;
        double width = picture.ActualWidth, height = picture.ActualHeight;
        return new Rect((_screen.ActualWidth - width) / 2, (_screen.ActualHeight - height) / 2, width, height);
    }
}
