using Beutl.CefWorker.Interop;

namespace Beutl.CefWorker.Hosting;

/// <summary>What CEF tells the worker about one page.</summary>
internal interface IPageEvents
{
    cef_rect_t ViewRect { get; }

    float DeviceScaleFactor { get; }

    PageFiles Files { get; }

    /// <summary>The picture that the host handed this render as what is behind the clips, while the render lasts; null otherwise.</summary>
    PageBackdrop? ActiveBackdrop { get; }

    unsafe void OnPaint(int type, void* buffer, int width, int height);

    /// <summary>A frame as a texture of the GPU, which is valid only until this returns.</summary>
    unsafe void OnAcceleratedPaint(int type, void* info);

    unsafe void OnAfterCreated(cef_browser_t* browser);

    void OnBeforeClose();

    void OnLoadingStateChange(bool isLoading);

    void OnLoadError(bool isMainFrame, int errorCode, string? errorText, string? failedUrl);

    void OnConsoleMessage(int level, string? message, string? source, int line);

    void OnRenderProcessTerminated(int status, int errorCode, string? errorText);

    void OnDevToolsMessage(ReadOnlySpan<byte> message);

    void OnBlockedRequest(string? url);
}

/// <summary>The <c>cef_client_t</c> of one page, which hands CEF the handlers below.</summary>
internal sealed unsafe class PageClient : CefHandler<cef_client_t>
{
    private readonly RenderHandler _render;
    private readonly LifeSpanHandler _lifeSpan;
    private readonly LoadHandler _load;
    private readonly DisplayHandler _display;
    private readonly RequestHandler _request;
    private readonly PermissionHandler _permission = new();
    private readonly JsDialogHandler _jsDialog = new();
    private readonly DownloadHandler _download = new();
    private readonly ContextMenuHandler _contextMenu = new();

    public PageClient(IPageEvents events)
    {
        _render = new RenderHandler(events);
        _lifeSpan = new LifeSpanHandler(events);
        _load = new LoadHandler(events);
        _display = new DisplayHandler(events);
        _request = new RequestHandler(events);
    }

    protected override void Fill(cef_client_t* native)
    {
        native->get_render_handler = &GetRenderHandler;
        native->get_life_span_handler = &GetLifeSpanHandler;
        native->get_load_handler = &GetLoadHandler;
        native->get_display_handler = &GetDisplayHandler;
        native->get_request_handler = &GetRequestHandler;
        native->get_permission_handler = &GetPermissionHandler;
        native->get_jsdialog_handler = &GetJsDialogHandler;
        native->get_download_handler = &GetDownloadHandler;
        native->get_context_menu_handler = &GetContextMenuHandler;
    }

    /// <summary>Gives up the references this client and its handlers started with, once the browser is closed.</summary>
    public void ReleaseAll()
    {
        _render.Release();
        _lifeSpan.Release();
        _load.Release();
        _display.Release();
        _request.Release();
        _permission.Release();
        _jsDialog.Release();
        _download.Release();
        _contextMenu.Release();
        Release();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_render_handler_t* GetRenderHandler(cef_client_t* self) => Of<PageClient>(self)._render.Share();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_life_span_handler_t* GetLifeSpanHandler(cef_client_t* self) => Of<PageClient>(self)._lifeSpan.Share();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_load_handler_t* GetLoadHandler(cef_client_t* self) => Of<PageClient>(self)._load.Share();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_display_handler_t* GetDisplayHandler(cef_client_t* self) => Of<PageClient>(self)._display.Share();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_request_handler_t* GetRequestHandler(cef_client_t* self) => Of<PageClient>(self)._request.Share();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_permission_handler_t* GetPermissionHandler(cef_client_t* self) => Of<PageClient>(self)._permission.Share();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_jsdialog_handler_t* GetJsDialogHandler(cef_client_t* self) => Of<PageClient>(self)._jsDialog.Share();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_download_handler_t* GetDownloadHandler(cef_client_t* self) => Of<PageClient>(self)._download.Share();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_context_menu_handler_t* GetContextMenuHandler(cef_client_t* self) => Of<PageClient>(self)._contextMenu.Share();
}

internal sealed unsafe class RenderHandler : CefHandler<cef_render_handler_t>
{
    private const int PaintElementView = 0;

    private readonly IPageEvents _events;

    public RenderHandler(IPageEvents events)
    {
        _events = events;
    }

    protected override void Fill(cef_render_handler_t* native)
    {
        native->get_root_screen_rect = &GetRootScreenRect;
        native->get_view_rect = &GetViewRect;
        native->get_screen_point = &GetScreenPoint;
        native->get_screen_info = &GetScreenInfo;
        native->on_paint = &OnPaint;
        native->on_accelerated_paint = &OnAcceleratedPaint;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetRootScreenRect(cef_render_handler_t* self, cef_browser_t* browser, cef_rect_t* rect)
    {
        *rect = Of<RenderHandler>(self)._events.ViewRect;
        CefObjects.Release(browser);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetViewRect(cef_render_handler_t* self, cef_browser_t* browser, cef_rect_t* rect)
    {
        *rect = Of<RenderHandler>(self)._events.ViewRect;
        CefObjects.Release(browser);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetScreenPoint(cef_render_handler_t* self, cef_browser_t* browser, int viewX, int viewY, int* screenX, int* screenY)
    {
        *screenX = viewX;
        *screenY = viewY;
        CefObjects.Release(browser);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetScreenInfo(cef_render_handler_t* self, cef_browser_t* browser, cef_screen_info_t* info)
    {
        IPageEvents events = Of<RenderHandler>(self)._events;
        cef_rect_t rect = events.ViewRect;
        info->device_scale_factor = events.DeviceScaleFactor;
        info->depth = 24;
        info->depth_per_component = 8;
        info->is_monochrome = 0;
        info->rect = rect;
        info->available_rect = rect;
        CefObjects.Release(browser);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPaint(
        cef_render_handler_t* self, cef_browser_t* browser, int type, nuint dirtyRectsCount, cef_rect_t* dirtyRects,
        void* buffer, int width, int height)
    {
        try
        {
            if (type == PaintElementView)
            {
                Of<RenderHandler>(self)._events.OnPaint(type, buffer, width, height);
            }
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAcceleratedPaint(
        cef_render_handler_t* self, cef_browser_t* browser, int type, nuint dirtyRectsCount, cef_rect_t* dirtyRects, void* info)
    {
        try
        {
            if (type == PaintElementView)
            {
                Of<RenderHandler>(self)._events.OnAcceleratedPaint(type, info);
            }
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }
}

internal sealed unsafe class LifeSpanHandler : CefHandler<cef_life_span_handler_t>
{
    private readonly IPageEvents _events;

    public LifeSpanHandler(IPageEvents events)
    {
        _events = events;
    }

    protected override void Fill(cef_life_span_handler_t* native)
    {
        native->on_before_popup = &OnBeforePopup;
        native->on_after_created = &OnAfterCreated;
        native->do_close = &DoClose;
        native->on_before_close = &OnBeforeClose;
    }

    // A page opens nothing of its own: no popup, no window.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnBeforePopup(
        cef_life_span_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, int popupId, cef_string_t* targetUrl,
        cef_string_t* targetFrameName, int targetDisposition, int userGesture, void* popupFeatures, void* windowInfo,
        cef_client_t** client, cef_browser_settings_t* settings, void** extraInfo, int* noJavascriptAccess)
    {
        try
        {
            Of<LifeSpanHandler>(self)._events.OnBlockedRequest(CefObjects.ToManaged(targetUrl));
            return 1;
        }
        finally
        {
            CefObjects.Release(frame);
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAfterCreated(cef_life_span_handler_t* self, cef_browser_t* browser)
    {
        try
        {
            Of<LifeSpanHandler>(self)._events.OnAfterCreated(browser);
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DoClose(cef_life_span_handler_t* self, cef_browser_t* browser)
    {
        CefObjects.Release(browser);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnBeforeClose(cef_life_span_handler_t* self, cef_browser_t* browser)
    {
        try
        {
            Of<LifeSpanHandler>(self)._events.OnBeforeClose();
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

}

internal sealed unsafe class LoadHandler : CefHandler<cef_load_handler_t>
{
    private readonly IPageEvents _events;

    public LoadHandler(IPageEvents events)
    {
        _events = events;
    }

    protected override void Fill(cef_load_handler_t* native)
    {
        native->on_loading_state_change = &OnLoadingStateChange;
        native->on_load_error = &OnLoadError;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnLoadingStateChange(cef_load_handler_t* self, cef_browser_t* browser, int isLoading, int canGoBack, int canGoForward)
    {
        try
        {
            Of<LoadHandler>(self)._events.OnLoadingStateChange(isLoading != 0);
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnLoadError(
        cef_load_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, int errorCode, cef_string_t* errorText, cef_string_t* failedUrl)
    {
        try
        {
            Of<LoadHandler>(self)._events.OnLoadError(
                frame->is_main(frame) != 0, errorCode, CefObjects.ToManaged(errorText), CefObjects.ToManaged(failedUrl));
        }
        finally
        {
            CefObjects.Release(frame);
            CefObjects.Release(browser);
        }
    }

}

internal sealed unsafe class DisplayHandler : CefHandler<cef_display_handler_t>
{
    private readonly IPageEvents _events;

    public DisplayHandler(IPageEvents events)
    {
        _events = events;
    }

    protected override void Fill(cef_display_handler_t* native)
    {
        native->on_console_message = &OnConsoleMessage;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnConsoleMessage(
        cef_display_handler_t* self, cef_browser_t* browser, int level, cef_string_t* message, cef_string_t* source, int line)
    {
        try
        {
            Of<DisplayHandler>(self)._events.OnConsoleMessage(level, CefObjects.ToManaged(message), CefObjects.ToManaged(source), line);
            return 1;
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

}

/// <summary>Keeps a page on its own origin: no navigation elsewhere, and every request filtered.</summary>
