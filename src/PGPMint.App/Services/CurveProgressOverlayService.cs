using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2D1FactoryType = Vortice.Direct2D1.FactoryType;
using D2D1ResultCode = Vortice.Direct2D1.ResultCode;
using D2D1TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode;
using DCommonAlphaMode = Vortice.DCommon.AlphaMode;
using DWriteFactoryType = Vortice.DirectWrite.FactoryType;
using DWriteFontStyle = Vortice.DirectWrite.FontStyle;

namespace PGPMint.App.Services;

public sealed record CurveProgressOverlayState(
    string TitleText,
    string PercentText,
    string PhaseText,
    string GpuText,
    string TelemetryText,
    string HintText,
    string CancelText,
    double ProgressFraction,
    bool IsWarningAccent,
    bool IsCancelling);

/// <summary>
/// Pure-CPU Win32 layered progress overlay shown during efficiency curve measurement.
/// Uses Direct2D Software RenderTarget + DirectWrite + UpdateLayeredWindow with zero
/// hardware GPU / WinUI 3 / Mica resources and zero animation timers so measurement accuracy
/// is never disturbed while keeping clear progress and cancellation visible on screen.
/// </summary>
public sealed class CurveProgressOverlayService : IDisposable
{
    private const int LogicalWidth = 436;
    private const int LogicalHeight = 148;

    private const uint WsPopup = 0x80000000u;
    private const uint WsExTopMost = 0x00000008u;
    private const uint WsExToolWindow = 0x00000080u;
    private const uint WsExLayered = 0x00080000u;
    private const uint WsExNoActivate = 0x08000000u;

    private const uint WmMouseActivate = 0x0021;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmDisplayChange = 0x007E;
    private const uint WmDpiChanged = 0x02E0;
    private const uint WmSettingChange = 0x001A;
    private const uint WmCaptureChanged = 0x0215;

    private static readonly IntPtr MaNoActivate = (IntPtr)3;
    private static readonly IntPtr HwndTopMost = new(-1);

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint UlwAlpha = 0x00000002;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;
    private const uint MonitorDefaultToPrimary = 1;
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;

    private readonly string _className = "PGPMintCurveOverlay_" + Guid.NewGuid().ToString("N")[..8];
    private readonly WndProcDelegate _wndProc;

    private ID2D1Factory? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private ID2D1DCRenderTarget? _dcRenderTarget;
    private float _cachedFormatScale;
    private IDWriteTextFormat? _titleFormat;
    private IDWriteTextFormat? _percentFormat;
    private IDWriteTextFormat? _phaseFormat;
    private IDWriteTextFormat? _gpuFormat;
    private IDWriteTextFormat? _telemetryFormat;
    private IDWriteTextFormat? _hintFormat;
    private IDWriteTextFormat? _buttonFormat;
    private string _monoFontFamily = "Cascadia Mono";
    private string _uiFontFamily = "Segoe UI";

    private IntPtr _backbufferDc;
    private IntPtr _backbufferDib;
    private IntPtr _backbufferOldObj;
    private int _backbufferWidth;
    private int _backbufferHeight;
    private bool _dcBound;

    private bool _classRegistered;
    private IntPtr _hwnd;
    private IntPtr _anchorMonitor;
    private int _widthPx;
    private int _heightPx;
    private int _posX;
    private int _posY;
    private RectangleF _cancelRectPx;

    private bool _isVisible;
    private bool _hasRenderedSurface;
    private bool _cachedIsLightTheme;
    private bool _cancelPressed;
    private CurveProgressOverlayState _lastState = new(
        string.Empty, "0%", string.Empty, string.Empty, string.Empty,
        string.Empty, "Cancel", 0.0, IsWarningAccent: true, IsCancelling: false);
    private string _lastRenderedKey = string.Empty;
    private bool _disposed;

    public event EventHandler? CancelRequested;
    public event EventHandler? ContextMenuRequested;

    public CurveProgressOverlayService()
    {
        _wndProc = WindowProc;
        _cachedIsLightTheme = QuerySystemLightTheme();
    }

    public void Show(CurveProgressOverlayState state, IntPtr anchorWindowHwnd = default)
    {
        if (_disposed)
        {
            return;
        }

        _cachedIsLightTheme = QuerySystemLightTheme();
        EnsureWindowCreated();
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        _anchorMonitor = anchorWindowHwnd != IntPtr.Zero
            ? MonitorFromWindow(anchorWindowHwnd, MonitorDefaultToNearest)
            : MonitorFromPoint(new POINT { X = 0, Y = 0 }, MonitorDefaultToPrimary);

        RecalculateMetricsAndCenter();
        _lastState = state;
        _cancelPressed = false;
        RenderAndPresent(forceRedraw: true);
    }

    public void Update(CurveProgressOverlayState state)
    {
        if (_disposed || !_isVisible || _hwnd == IntPtr.Zero)
        {
            return;
        }

        _lastState = state;
        if (state.IsCancelling)
        {
            _cancelPressed = false;
        }

        RenderAndPresent(forceRedraw: false);
    }

    public void EnsureTopMost()
    {
        if (_disposed || !_isVisible || _hwnd == IntPtr.Zero)
        {
            return;
        }

        SetWindowPos(_hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    public void Hide()
    {
        if (_disposed)
        {
            return;
        }

        _cancelPressed = false;
        _lastRenderedKey = string.Empty;
        if (_hwnd != IntPtr.Zero && _isVisible)
        {
            ShowWindow(_hwnd, SwHide);
            _isVisible = false;
        }
    }

    private void EnsureWindowCreated()
    {
        if (_hwnd != IntPtr.Zero)
        {
            return;
        }

        InitializeCpuDirect2D();

        IntPtr hInstance = GetModuleHandleW(null);
        if (!_classRegistered)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                hCursor = LoadCursorW(IntPtr.Zero, (IntPtr)32512), // IDC_ARROW
                lpszClassName = _className
            };
            if (RegisterClassExW(ref wc) != 0)
            {
                _classRegistered = true;
            }
        }

        _hwnd = CreateWindowExW(
            WsExLayered | WsExTopMost | WsExToolWindow | WsExNoActivate,
            _className,
            "PGPMintCurveProgress",
            WsPopup,
            0, 0, LogicalWidth, LogicalHeight,
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);
    }

    private void InitializeCpuDirect2D()
    {
        if (_dcRenderTarget is not null && _dwriteFactory is not null)
        {
            return;
        }

        try
        {
            _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory>(D2D1FactoryType.SingleThreaded);
            _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>(DWriteFactoryType.Shared);

            var props = new RenderTargetProperties(
                RenderTargetType.Software,
                new PixelFormat(Format.B8G8R8A8_UNorm, DCommonAlphaMode.Premultiplied),
                96f,
                96f,
                RenderTargetUsage.None,
                FeatureLevel.Default);

            _dcRenderTarget = _d2dFactory.CreateDCRenderTarget(props);
            _dcRenderTarget.AntialiasMode = AntialiasMode.PerPrimitive;
            _dcRenderTarget.TextAntialiasMode = D2D1TextAntialiasMode.Grayscale;

            _monoFontFamily = PickInstalledFont(_dwriteFactory, "Cascadia Mono", "Consolas", "Courier New");
            _uiFontFamily = PickInstalledFont(_dwriteFactory, "Segoe UI Variable Text", "Segoe UI", "Microsoft JhengHei UI");
        }
        catch
        {
            DisposeDirect2D();
        }
    }

    private static string PickInstalledFont(IDWriteFactory factory, params string[] candidates)
    {
        try
        {
            using IDWriteFontCollection collection = factory.GetSystemFontCollection(false);
            foreach (string name in candidates)
            {
                if (collection.FindFamilyName(name, out _))
                {
                    return name;
                }
            }
        }
        catch
        {
            // Keep default fallback
        }

        return candidates[^1];
    }

    private void RecalculateMetricsAndCenter()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        IntPtr targetMon = _anchorMonitor != IntPtr.Zero
            ? _anchorMonitor
            : MonitorFromPoint(new POINT { X = 0, Y = 0 }, MonitorDefaultToPrimary);

        double scale = GetDpiScaleForMonitor(targetMon);
        _widthPx = Math.Max(320, (int)Math.Round(LogicalWidth * scale));
        _heightPx = Math.Max(112, (int)Math.Round(LogicalHeight * scale));

        if (TryGetMonitorWorkArea(targetMon, out RECT wa))
        {
            _posX = wa.Left + Math.Max(0, (wa.Right - wa.Left - _widthPx) / 2);
            _posY = wa.Top + Math.Max(0, (wa.Bottom - wa.Top - _heightPx) / 2);
        }
        else
        {
            _posX = 120;
            _posY = 120;
        }

        if (_isVisible)
        {
            SetWindowPos(_hwnd, HwndTopMost, _posX, _posY, 0, 0, SwpNoSize | SwpNoActivate);
        }
        else
        {
            SetWindowPos(_hwnd, HwndTopMost, _posX, _posY, _widthPx, _heightPx, SwpNoActivate);
        }
    }

    private void RenderAndPresent(bool forceRedraw)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        bool isLight = _cachedIsLightTheme;
        string renderKey =
            $"{_lastState.TitleText}|{_lastState.PercentText}|{_lastState.PhaseText}|{_lastState.GpuText}|{_lastState.TelemetryText}|{_lastState.HintText}|{_lastState.CancelText}|{(int)Math.Round(_lastState.ProgressFraction * 500)}|{_lastState.IsWarningAccent}|{_lastState.IsCancelling}|{_widthPx}x{_heightPx}|{isLight}";

        bool keyChanged = !string.Equals(_lastRenderedKey, renderKey, StringComparison.Ordinal);
        if (forceRedraw || !_isVisible || keyChanged)
        {
            if (RenderLayeredSurface(_lastState, isLight))
            {
                _lastRenderedKey = renderKey;
                _hasRenderedSurface = true;
            }
            else if (!_hasRenderedSurface)
            {
                return;
            }
        }

        if (!_isVisible && _hasRenderedSurface)
        {
            SetWindowPos(_hwnd, HwndTopMost, _posX, _posY, _widthPx, _heightPx, SwpNoActivate);
            ShowWindow(_hwnd, SwShowNoActivate);
            _isVisible = true;
        }
    }

    private bool RenderLayeredSurface(CurveProgressOverlayState state, bool isLight)
    {
        if (_hwnd == IntPtr.Zero || _widthPx <= 0 || _heightPx <= 0)
        {
            return false;
        }

        if (_dcRenderTarget is null || _dwriteFactory is null)
        {
            DisposeDirect2D();
            InitializeCpuDirect2D();
            if (_dcRenderTarget is null || _dwriteFactory is null)
            {
                return false;
            }
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (TryRenderLayeredSurfaceOnce(state, isLight, out bool needsRecreate))
            {
                return true;
            }

            if (!needsRecreate)
            {
                return false;
            }

            DisposeDirect2D();
            InitializeCpuDirect2D();
            if (_dcRenderTarget is null || _dwriteFactory is null)
            {
                return false;
            }
        }

        return false;
    }

    private bool TryRenderLayeredSurfaceOnce(CurveProgressOverlayState state, bool isLight, out bool needsRecreate)
    {
        needsRecreate = false;
        if (_dcRenderTarget is null || _dwriteFactory is null)
        {
            return false;
        }

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            if (!EnsureBackbuffer(screenDc, _widthPx, _heightPx))
            {
                return false;
            }

            float s = (float)(_heightPx / (double)LogicalHeight);
            float w = _widthPx;
            float h = _heightPx;
            float padX = 18f * s;
            float radius = 12f * s;

            Color4 bgColor = isLight ? FromArgb(245, 248, 249, 251) : FromArgb(242, 22, 25, 30);
            Color4 borderColor = isLight ? FromArgb(56, 17, 24, 39) : FromArgb(52, 255, 255, 255);
            Color4 primaryTextColor = isLight ? FromArgb(255, 17, 24, 39) : FromArgb(255, 243, 244, 246);
            Color4 secondaryTextColor = isLight ? FromArgb(255, 55, 65, 81) : FromArgb(255, 203, 213, 225);
            Color4 mutedTextColor = isLight ? FromArgb(255, 100, 116, 139) : FromArgb(255, 148, 163, 184);
            Color4 trackColor = isLight ? FromArgb(28, 15, 23, 42) : FromArgb(34, 255, 255, 255);
            Color4 accentColor = state.IsWarningAccent
                ? FromArgb(255, 245, 158, 11)
                : FromArgb(255, 16, 185, 129);
            Color4 cancelBgColor = state.IsCancelling
                ? (isLight ? FromArgb(20, 100, 116, 139) : FromArgb(24, 148, 163, 184))
                : (isLight ? FromArgb(24, 220, 38, 38) : FromArgb(34, 239, 68, 68));
            Color4 cancelBorderColor = state.IsCancelling
                ? (isLight ? FromArgb(60, 100, 116, 139) : FromArgb(60, 148, 163, 184))
                : (isLight ? FromArgb(110, 220, 38, 38) : FromArgb(128, 248, 113, 113));
            Color4 cancelTextColor = state.IsCancelling
                ? mutedTextColor
                : (isLight ? FromArgb(255, 185, 28, 28) : FromArgb(255, 252, 165, 165));

            if (!_dcBound)
            {
                _dcRenderTarget.BindDC(_backbufferDc, new RawRect(0, 0, _widthPx, _heightPx));
                _dcBound = true;
            }

            EnsureTextFormats(s);
            _dcRenderTarget.BeginDraw();
            SharpGen.Runtime.Result endHr;
            try
            {
                _dcRenderTarget.Clear(new Color4(0f, 0f, 0f, 0f));

                using ID2D1SolidColorBrush bgBrush = _dcRenderTarget.CreateSolidColorBrush(bgColor);
                using ID2D1SolidColorBrush borderBrush = _dcRenderTarget.CreateSolidColorBrush(borderColor);
                using ID2D1SolidColorBrush primaryBrush = _dcRenderTarget.CreateSolidColorBrush(primaryTextColor);
                using ID2D1SolidColorBrush secondaryBrush = _dcRenderTarget.CreateSolidColorBrush(secondaryTextColor);
                using ID2D1SolidColorBrush mutedBrush = _dcRenderTarget.CreateSolidColorBrush(mutedTextColor);
                using ID2D1SolidColorBrush trackBrush = _dcRenderTarget.CreateSolidColorBrush(trackColor);
                using ID2D1SolidColorBrush accentBrush = _dcRenderTarget.CreateSolidColorBrush(accentColor);
                using ID2D1SolidColorBrush cancelBgBrush = _dcRenderTarget.CreateSolidColorBrush(cancelBgColor);
                using ID2D1SolidColorBrush cancelBorderBrush = _dcRenderTarget.CreateSolidColorBrush(cancelBorderColor);
                using ID2D1SolidColorBrush cancelTextBrush = _dcRenderTarget.CreateSolidColorBrush(cancelTextColor);

                // Card surface + crisp border
                float strokeW = Math.Max(1f, MathF.Round(s));
                float inset = strokeW * 0.5f;
                var cardRect = new RoundedRectangle(
                    new RectangleF(inset, inset, w - strokeW, h - strokeW),
                    radius,
                    radius);
                _dcRenderTarget.FillRoundedRectangle(cardRect, bgBrush);
                _dcRenderTarget.DrawRoundedRectangle(cardRect, borderBrush, strokeW);

                // Row 1: Status dot + Title + Percentage
                float dotRadius = 4.2f * s;
                float dotCx = padX + dotRadius;
                float dotCy = 26f * s;
                _dcRenderTarget.FillEllipse(new Ellipse(new Vector2(dotCx, dotCy), dotRadius, dotRadius), accentBrush);

                float pctW = 58f * s;
                float titleX = padX + dotRadius * 2f + 9f * s;
                float titleW = Math.Max(40f, w - titleX - padX - pctW - 6f * s);
                DrawTextClipped(state.TitleText, _titleFormat, primaryBrush, new Rect(titleX, 14f * s, titleW, 24f * s));
                DrawTextClipped(state.PercentText, _percentFormat, primaryBrush, new Rect(w - padX - pctW, 14f * s, pctW, 24f * s));

                // Row 2: Active Phase / Step
                float innerW = w - 2f * padX;
                DrawTextClipped(state.PhaseText, _phaseFormat, secondaryBrush, new Rect(padX, 43f * s, innerW, 21f * s));

                // Row 3: GPU Name (left) + Live Telemetry (right)
                bool hasTelemetry = !string.IsNullOrWhiteSpace(state.TelemetryText);
                if (hasTelemetry)
                {
                    float gpuW = innerW * 0.46f;
                    float telX = padX + gpuW + 6f * s;
                    float telW = Math.Max(40f, w - padX - telX);
                    DrawTextClipped(state.GpuText, _gpuFormat, mutedBrush, new Rect(padX, 66f * s, gpuW, 19f * s));
                    DrawTextClipped(state.TelemetryText, _telemetryFormat, secondaryBrush, new Rect(telX, 66f * s, telW, 19f * s));
                }
                else
                {
                    DrawTextClipped(state.GpuText, _gpuFormat, mutedBrush, new Rect(padX, 66f * s, innerW, 19f * s));
                }

                // Row 4: Rounded 6px progress bar
                float barY = 93f * s;
                float barH = Math.Max(4f, 6f * s);
                float barR = barH * 0.5f;
                _dcRenderTarget.FillRoundedRectangle(
                    new RoundedRectangle(new RectangleF(padX, barY, innerW, barH), barR, barR),
                    trackBrush);

                double clampedFrac = Math.Clamp(state.ProgressFraction, 0.0, 1.0);
                if (clampedFrac > 0.0)
                {
                    float fillW = Math.Max(barH, (float)(innerW * clampedFrac));
                    _dcRenderTarget.FillRoundedRectangle(
                        new RoundedRectangle(new RectangleF(padX, barY, fillW, barH), barR, barR),
                        accentBrush);
                }

                // Row 5: Hands-off warning hint (left) + clickable Cancel button (right)
                float cancelW = 92f * s;
                float cancelH = 25f * s;
                float cancelX = w - padX - cancelW;
                float cancelY = 109f * s;
                _cancelRectPx = new RectangleF(cancelX, cancelY, cancelW, cancelH);

                float hintW = Math.Max(40f, cancelX - padX - 10f * s);
                DrawTextClipped(state.HintText, _hintFormat, mutedBrush, new Rect(padX, cancelY, hintW, cancelH));

                var cancelRr = new RoundedRectangle(_cancelRectPx, 6f * s, 6f * s);
                _dcRenderTarget.FillRoundedRectangle(cancelRr, cancelBgBrush);
                _dcRenderTarget.DrawRoundedRectangle(cancelRr, cancelBorderBrush, strokeW);
                DrawTextClipped(state.CancelText, _buttonFormat, cancelTextBrush, new Rect(cancelX, cancelY, cancelW, cancelH));
            }
            finally
            {
                endHr = _dcRenderTarget.EndDraw();
            }

            if (endHr == D2D1ResultCode.RecreateTarget)
            {
                _dcBound = false;
                needsRecreate = true;
                return false;
            }

            if (endHr.Failure)
            {
                return false;
            }

            var ptDst = new POINT { X = _posX, Y = _posY };
            var size = new SIZE { Width = _widthPx, Height = _heightPx };
            var ptSrc = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AcSrcAlpha
            };

            return UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _backbufferDc, ref ptSrc, 0, ref blend, UlwAlpha);
        }
        catch (SharpGen.Runtime.SharpGenException ex) when (ex.ResultCode == D2D1ResultCode.RecreateTarget)
        {
            _dcBound = false;
            needsRecreate = true;
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void DrawTextClipped(string text, IDWriteTextFormat? format, ID2D1Brush brush, Rect bounds)
    {
        if (string.IsNullOrEmpty(text) || format is null || _dcRenderTarget is null)
        {
            return;
        }

        _dcRenderTarget.DrawText(text, format, bounds, brush, DrawTextOptions.Clip);
    }

    private void EnsureTextFormats(float scale)
    {
        if (_dwriteFactory is null)
        {
            return;
        }

        if (_titleFormat is not null && MathF.Abs(scale - _cachedFormatScale) <= 0.001f)
        {
            return;
        }

        DisposeTextFormats();
        try
        {
            _titleFormat = CreateTextFormat(_uiFontFamily, FontWeight.SemiBold, 13.5f * scale, TextAlignment.Leading);
            _percentFormat = CreateTextFormat(_monoFontFamily, FontWeight.SemiBold, 14.0f * scale, TextAlignment.Trailing);
            _phaseFormat = CreateTextFormat(_uiFontFamily, FontWeight.Medium, 12.2f * scale, TextAlignment.Leading);
            _gpuFormat = CreateTextFormat(_uiFontFamily, FontWeight.Normal, 11.0f * scale, TextAlignment.Leading);
            _telemetryFormat = CreateTextFormat(_monoFontFamily, FontWeight.Normal, 11.0f * scale, TextAlignment.Trailing);
            _hintFormat = CreateTextFormat(_uiFontFamily, FontWeight.Normal, 10.8f * scale, TextAlignment.Leading);
            _buttonFormat = CreateTextFormat(_uiFontFamily, FontWeight.Medium, 11.2f * scale, TextAlignment.Center);
            _cachedFormatScale = scale;
        }
        catch
        {
            DisposeTextFormats();
            throw;
        }
    }

    private IDWriteTextFormat CreateTextFormat(string fontFamily, FontWeight weight, float fontSize, TextAlignment alignment)
    {
        IDWriteTextFormat fmt = _dwriteFactory!.CreateTextFormat(
            fontFamily,
            null,
            weight,
            DWriteFontStyle.Normal,
            FontStretch.Normal,
            fontSize,
            string.Empty);

        try
        {
            fmt.TextAlignment = alignment;
            fmt.ParagraphAlignment = ParagraphAlignment.Center;
            fmt.WordWrapping = WordWrapping.NoWrap;

            using IDWriteInlineObject ellipsis = _dwriteFactory.CreateEllipsisTrimmingSign(fmt);
            fmt.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, ellipsis);
            return fmt;
        }
        catch
        {
            fmt.Dispose();
            throw;
        }
    }

    private bool EnsureBackbuffer(IntPtr screenDc, int width, int height)
    {
        if (_backbufferDc != IntPtr.Zero &&
            _backbufferDib != IntPtr.Zero &&
            _backbufferWidth == width &&
            _backbufferHeight == height)
        {
            return true;
        }

        DisposeBackbuffer();

        IntPtr memDc = CreateCompatibleDC(screenDc);
        if (memDc == IntPtr.Zero)
        {
            return false;
        }

        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0
        };

        IntPtr hBitmap = CreateDIBSection(screenDc, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
        if (hBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero)
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            DeleteDC(memDc);
            return false;
        }

        IntPtr oldBitmap = SelectObject(memDc, hBitmap);
        if (oldBitmap == IntPtr.Zero)
        {
            DeleteObject(hBitmap);
            DeleteDC(memDc);
            return false;
        }

        _backbufferDc = memDc;
        _backbufferDib = hBitmap;
        _backbufferOldObj = oldBitmap;
        _backbufferWidth = width;
        _backbufferHeight = height;
        _dcBound = false;
        return true;
    }

    private bool HitTestCancel(IntPtr lParam)
    {
        int x = (short)(lParam.ToInt64() & 0xFFFF);
        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        return x >= _cancelRectPx.Left && x <= _cancelRectPx.Right &&
               y >= _cancelRectPx.Top && y <= _cancelRectPx.Bottom;
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmMouseActivate:
                return MaNoActivate;

            case WmLButtonDown:
                if (_isVisible && !_lastState.IsCancelling && HitTestCancel(lParam))
                {
                    _cancelPressed = true;
                    SetCapture(hwnd);
                }
                return IntPtr.Zero;

            case WmLButtonUp:
                if (_cancelPressed)
                {
                    _cancelPressed = false;
                    ReleaseCapture();
                    if (_isVisible && !_lastState.IsCancelling && HitTestCancel(lParam))
                    {
                        CancelRequested?.Invoke(this, EventArgs.Empty);
                    }
                }
                return IntPtr.Zero;

            case WmCaptureChanged:
                _cancelPressed = false;
                return IntPtr.Zero;

            case WmRButtonUp:
                if (_isVisible)
                {
                    ContextMenuRequested?.Invoke(this, EventArgs.Empty);
                }
                return IntPtr.Zero;

            case WmSettingChange:
                _cachedIsLightTheme = QuerySystemLightTheme();
                if (_isVisible)
                {
                    RenderAndPresent(forceRedraw: true);
                }
                return IntPtr.Zero;

            case WmDisplayChange:
            case WmDpiChanged:
                if (_isVisible)
                {
                    RecalculateMetricsAndCenter();
                    RenderAndPresent(forceRedraw: true);
                }
                return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static bool TryGetMonitorWorkArea(IntPtr hMonitor, out RECT workArea)
    {
        workArea = default;
        if (hMonitor == IntPtr.Zero)
        {
            return false;
        }

        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(hMonitor, ref info))
        {
            return false;
        }

        workArea = info.rcWork;
        return true;
    }

    private double GetDpiScaleForMonitor(IntPtr hMonitor)
    {
        if (hMonitor != IntPtr.Zero)
        {
            try
            {
                if (GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out uint dpiX, out _) == 0 && dpiX >= 96)
                {
                    return dpiX / 96.0;
                }
            }
            catch
            {
                // Fallback to per-window DPI
            }
        }

        try
        {
            uint dpi = GetDpiForWindow(_hwnd);
            return dpi >= 96 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    private static bool QuerySystemLightTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int val)
            {
                return val != 0;
            }
        }
        catch { }

        return false;
    }

    private static Color4 FromArgb(byte a, byte r, byte g, byte b) =>
        new(r / 255f, g / 255f, b / 255f, a / 255f);

    private void DisposeTextFormats()
    {
        _titleFormat?.Dispose(); _titleFormat = null;
        _percentFormat?.Dispose(); _percentFormat = null;
        _phaseFormat?.Dispose(); _phaseFormat = null;
        _gpuFormat?.Dispose(); _gpuFormat = null;
        _telemetryFormat?.Dispose(); _telemetryFormat = null;
        _hintFormat?.Dispose(); _hintFormat = null;
        _buttonFormat?.Dispose(); _buttonFormat = null;
        _cachedFormatScale = 0f;
    }

    private void DisposeDirect2D()
    {
        DisposeTextFormats();
        _dcBound = false;
        _dcRenderTarget?.Dispose(); _dcRenderTarget = null;
        _dwriteFactory?.Dispose(); _dwriteFactory = null;
        _d2dFactory?.Dispose(); _d2dFactory = null;
    }

    private void DisposeBackbuffer()
    {
        _dcBound = false;
        if (_backbufferDc != IntPtr.Zero)
        {
            if (_backbufferOldObj != IntPtr.Zero)
            {
                SelectObject(_backbufferDc, _backbufferOldObj);
                _backbufferOldObj = IntPtr.Zero;
            }

            if (_backbufferDib != IntPtr.Zero)
            {
                DeleteObject(_backbufferDib);
                _backbufferDib = IntPtr.Zero;
            }

            DeleteDC(_backbufferDc);
            _backbufferDc = IntPtr.Zero;
        }
        else if (_backbufferDib != IntPtr.Zero)
        {
            DeleteObject(_backbufferDib);
            _backbufferDib = IntPtr.Zero;
        }

        _backbufferWidth = 0;
        _backbufferHeight = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_classRegistered)
        {
            UnregisterClassW(_className, GetModuleHandleW(null));
            _classRegistered = false;
        }

        DisposeDirect2D();
        DisposeBackbuffer();
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int Width; public int Height; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpWndClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr hWnd);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool ReleaseCapture();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
