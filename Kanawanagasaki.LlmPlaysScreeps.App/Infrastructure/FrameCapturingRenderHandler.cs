namespace Kanawanagasaki.LlmPlaysScreeps.App.Infrastructure;

using System.Runtime.InteropServices;
using CefSharp;
using CefSharp.Enums;
using CefSharp.OffScreen;
using CefSharp.Structs;

internal sealed class FrameCapturingRenderHandler : IRenderHandler
{
    private readonly int _width;
    private readonly int _height;
    private readonly Action<nint, int, int> _onFrameCaptured;

    private IBrowserHost? _browserHost;

    public FrameCapturingRenderHandler(int width, int height, Action<nint, int, int> onFrameCaptured)
    {
        _width = width;
        _height = height;
        _onFrameCaptured = onFrameCaptured;
    }

    public void SetBrowserHost(IBrowserHost host)
    {
        _browserHost = host;
    }

    public void OnPaint(PaintElementType type, Rect dirtyRect, IntPtr buffer, int width, int height)
    {
        if (width <= 0 || height <= 0 || buffer == IntPtr.Zero)
            return;

        _onFrameCaptured(buffer, width, height);
    }

    public void OnAcceleratedPaint(PaintElementType type, Rect dirtyRect, AcceleratedPaintInfo acceleratedPaintInfo)
    {
        try
        {
            _browserHost?.Invalidate(PaintElementType.View);
        }
        catch { }
    }

    public ScreenInfo? GetScreenInfo()
        => new()
        {
            DeviceScaleFactor = 1.0f,
            Depth = 24,
            DepthPerComponent = 8,
            IsMonochrome = false,
            Rect = new Rect(0, 0, _width, _height),
            AvailableRect = new Rect(0, 0, _width, _height),
        };

    public Rect GetViewRect()
        => new(0, 0, _width, _height);

    public bool GetScreenPoint(int viewX, int viewY, out int screenX, out int screenY)
    {
        screenX = viewX;
        screenY = viewY;
        return true;
    }

    public void OnCursorChange(IntPtr cursor, CursorType type, CursorInfo customCursorInfo) { }
    public bool StartDragging(IDragData dragData, DragOperationsMask mask, int x, int y) => false;
    public void UpdateDragCursor(DragOperationsMask operation) { }
    public void OnPopupShow(bool show) { }
    public void OnPopupSize(Rect rect) { }
    public void OnImeCompositionRangeChanged(Range selectedRange, Rect[] characterBounds) { }
    public void OnVirtualKeyboardRequested(IBrowser browser, TextInputMode inputMode) { }

    public void Dispose() { }
}
