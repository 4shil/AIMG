using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;

using static Beutl.Editor.Components.WebBrowserTab.LinuxWebKit;

namespace Beutl.Editor.Components.WebBrowserTab;

// Avalonia's GTK X11 WebView embeds WebKitGTK's GtkWindow inside an X11 child window while leaving
// X11 input focus on Avalonia's top-level window. Because GTK3 consumes XInput2 XI_KeyPress instead
// of core X11 KeyPressMask and leaves do_not_propagate_mask unset, every key typed in the browser
// also propagates as a core X11 KeyPress to Avalonia's top-level window and triggers Beutl shortcuts.
// Blocking core key propagation on the WebKitGTK X11 window stops that dual delivery, and syncing
// X11 input focus on EWMH window managers keeps keyboard and IME input in WebKitGTK even when the
// pointer moves outside the browser surface.
[SupportedOSPlatform("linux")]
internal sealed partial class LinuxWebKitFocus : IDisposable
{
    private const nint KeyPressMask = 1 << 0;
    private const nint KeyReleaseMask = 1 << 1;
    private const nint KeyPropagationMask = KeyPressMask | KeyReleaseMask;
    private const nuint CWDontPropagate = 1u << 12;
    private const int IsViewable = 2;
    private const int RevertToParent = 2;
    private const nuint CurrentTime = 0;
    private const uint GdkShiftMask = 1u << 0;
    private const uint GdkControlMask = 1u << 2;
    private const uint GdkMod1Mask = 1u << 3;
    private const uint GdkSuperMask = 1u << 26;

    private readonly NativeWebView _webView;
    private readonly nint _gtkWebView;
    private readonly nint _x11Window;
    private readonly Action<Key, KeyModifiers> _onBrowserShortcut;
    private readonly GCHandle _selfHandle;
    private Window? _hostWindow;
    private nint _hostXid;
    private nuint _buttonPressSignal;
    private nuint _keyPressSignal;
    private bool _ewmhFocusTracking;
    private volatile bool _disposed;

    private LinuxWebKitFocus(NativeWebView webView, nint gtkWebView, nint x11Window, Action<Key, KeyModifiers> onBrowserShortcut)
    {
        _webView = webView;
        _gtkWebView = gtkWebView;
        _x11Window = x11Window;
        _onBrowserShortcut = onBrowserShortcut;
        _selfHandle = GCHandle.Alloc(this);

        _webView.GotFocus += OnWebViewGotFocus;
        _webView.LostFocus += OnWebViewLostFocus;
        _webView.AttachedToVisualTree += OnWebViewAttachedToVisualTree;
        _webView.DetachedFromVisualTree += OnWebViewDetachedFromVisualTree;
        AttachHostWindow();

        bool initiallyFocused = _webView.IsFocused;
        _ = OnGlibAsync(() => InitializeOnGlib(initiallyFocused));
    }

    internal static LinuxWebKitFocus? TryAttach(
        NativeWebView webView,
        IPlatformHandle? handle,
        Action<Key, KeyModifiers> onBrowserShortcut)
    {
        if (handle is not IGtkWebViewPlatformHandle gtk
            || handle.HandleDescriptor != "XID"
            || handle.Handle == 0
            || gtk.WebKitWebView == 0)
        {
            return null;
        }

        try
        {
            if (!NativeLibrary.TryLoad("libgdk-3.so.0", out _) || !NativeLibrary.TryLoad("libX11.so.6", out _))
            {
                return null;
            }

            // Retain before dispatch; release on GLib too because the last unref can destroy a widget.
            nint retained = ObjectRef(gtk.WebKitWebView);
            return new LinuxWebKitFocus(webView, retained, handle.Handle, onBrowserShortcut);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    internal static Task<nint?> ReadDoNotPropagateMaskAsync(nint x11Window)
    {
        if (x11Window == 0) return Task.FromResult<nint?>(null);

        var completion = new TaskCompletionSource<nint?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = OnGlibAsync(() =>
        {
            try
            {
                if (!TryGetXDisplay(out nint gdkDisplay, out nint xDisplay))
                {
                    completion.TrySetResult(null);
                    return;
                }

                nint? mask = null;
                WithErrorTrap(gdkDisplay, xDisplay, () =>
                {
                    if (XGetWindowAttributes(xDisplay, x11Window, out XWindowAttributes attrs) != 0)
                    {
                        mask = attrs.DoNotPropagateMask;
                    }
                });
                completion.TrySetResult(mask);
            }
            catch
            {
                completion.TrySetResult(null);
            }
        });
        return completion.Task;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _webView.GotFocus -= OnWebViewGotFocus;
        _webView.LostFocus -= OnWebViewLostFocus;
        _webView.AttachedToVisualTree -= OnWebViewAttachedToVisualTree;
        _webView.DetachedFromVisualTree -= OnWebViewDetachedFromVisualTree;

        nint previousHostXid = DetachHostWindow();
        _ = OnGlibAsync(() => DisposeOnGlib(previousHostXid));
    }

    private void AttachHostWindow()
    {
        DetachHostWindow();
        TopLevel? topLevel = TopLevel.GetTopLevel(_webView);
        IPlatformHandle? hostHandle = topLevel?.TryGetPlatformHandle();
        nint hostXid = hostHandle is { HandleDescriptor: "XID", Handle: not 0 } ? hostHandle.Handle : 0;
        Volatile.Write(ref _hostXid, hostXid);
        if (topLevel is Window window)
        {
            _hostWindow = window;
            window.Activated += OnHostWindowActivated;
        }
    }

    // Returns the host window's XID, for a caller that hands X11 focus back to it.
    private nint DetachHostWindow()
    {
        if (_hostWindow != null)
        {
            _hostWindow.Activated -= OnHostWindowActivated;
            _hostWindow = null;
        }

        return Interlocked.Exchange(ref _hostXid, 0);
    }

    private void OnWebViewAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_disposed) return;
        AttachHostWindow();
    }

    private void OnWebViewDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_disposed) return;
        nint previousHostXid = DetachHostWindow();
        if (previousHostXid != 0) _ = OnGlibAsync(() => RestoreHostFocusOnGlib(previousHostXid));
    }

    private void OnWebViewGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (_disposed) return;
        if (Volatile.Read(ref _hostXid) == 0) AttachHostWindow();
        _ = OnGlibAsync(FocusWebViewOnGlib);
    }

    private void OnWebViewLostFocus(object? sender, FocusChangedEventArgs e)
    {
        if (_disposed) return;
        nint hostXid = Volatile.Read(ref _hostXid);
        if (hostXid != 0) _ = OnGlibAsync(() => RestoreHostFocusOnGlib(hostXid));
    }

    private void OnHostWindowActivated(object? sender, EventArgs e)
    {
        // Re-activating the top-level window moves X11 input focus back to it even when Avalonia
        // still considers NativeWebView focused. Hand X11 focus back to WebKitGTK in that case.
        if (_disposed || !_webView.IsFocused) return;
        _ = OnGlibAsync(FocusWebViewOnGlib);
    }

    private unsafe void InitializeOnGlib(bool initiallyFocused)
    {
        if (_disposed || !TryGetXDisplay(out nint gdkDisplay, out nint xDisplay)) return;

        WithErrorTrap(gdkDisplay, xDisplay, () =>
        {
            if (XGetWindowAttributes(xDisplay, _x11Window, out XWindowAttributes attrs) != 0)
            {
                var set = new XSetWindowAttributes
                {
                    DoNotPropagateMask = attrs.DoNotPropagateMask | KeyPropagationMask
                };
                XChangeWindowAttributes(xDisplay, _x11Window, CWDontPropagate, ref set);
            }

            // On WMs without EWMH focus tracking, Avalonia's WindowActivationTrackingHelper falls back
            // to X11 FocusOut events and would treat XSetInputFocus to a child XID as window deactivation.
            _ewmhFocusTracking = SupportsEwmhFocusTracking(xDisplay);
        });

        // Blocking core X11 propagation keeps editor/shell shortcuts from seeing page keys, so
        // forward the browser tab's own find/zoom shortcuts directly from GTK key-press-event.
        _keyPressSignal = SignalConnect(
            _gtkWebView,
            "key-press-event",
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnKeyPress,
            GCHandle.ToIntPtr(_selfHandle),
            0,
            0);

        if (_ewmhFocusTracking)
        {
            _buttonPressSignal = SignalConnect(
                _gtkWebView,
                "button-press-event",
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnButtonPress,
                GCHandle.ToIntPtr(_selfHandle),
                0,
                0);

            if (initiallyFocused)
            {
                FocusWebViewOnGlib();
            }
        }
    }

    private void DisposeOnGlib(nint previousHostXid)
    {
        if (_keyPressSignal != 0)
        {
            SignalHandlerDisconnect(_gtkWebView, _keyPressSignal);
            _keyPressSignal = 0;
        }

        if (_buttonPressSignal != 0)
        {
            SignalHandlerDisconnect(_gtkWebView, _buttonPressSignal);
            _buttonPressSignal = 0;
        }

        RestoreHostFocusOnGlib(previousHostXid);

        _selfHandle.Free();
        ObjectUnref(_gtkWebView);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnKeyPress(nint widget, nint ev, nint data)
    {
        try
        {
            if (GCHandle.FromIntPtr(data).Target is LinuxWebKitFocus { _disposed: false } self
                && GdkEventGetKeyval(ev, out uint keyval) != 0
                && GdkEventGetState(ev, out uint state) != 0
                && TryMapBrowserShortcut(keyval, state, out Key key, out KeyModifiers modifiers))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!self._disposed) self._onBrowserShortcut(key, modifiers);
                });
                return 1; // TRUE: handled by the browser tab.
            }
        }
        catch
        {
            // Never allow managed exceptions to escape back into GTK/GLib.
        }

        return 0; // FALSE: let WebKitGTK handle the key normally.
    }

    private static bool TryMapBrowserShortcut(uint keyval, uint state, out Key key, out KeyModifiers modifiers)
    {
        key = Key.None;
        modifiers = KeyModifiers.None;
