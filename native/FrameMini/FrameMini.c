// A single real Win32 button. No shell/tray hooks, timers, rendering loop or UI framework.
#include "FrameMini.h"
#include <dwmapi.h>

#define FM_BEGIN L"正在等待帧格状态…"
#define FM_STOPPING L"正在处理关闭帧格请求…"
#define FM_ENDING L"系统会话正在结束，正在收尾…"
#define FM_STYLE (WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX | WS_CLIPCHILDREN)
#define FM_EXSTYLE WS_EX_APPWINDOW
#define FM_SHUTDOWN_GRACE_MS 3500u
extern IMAGE_DOS_HEADER __ImageBase;
#define FM_MODULE ((HINSTANCE)&__ImageBase)
void __cdecl __security_init_cookie(void);

BOOL WINAPI FrameMiniEntry(HINSTANCE module, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) {
        __security_init_cookie();
        DisableThreadLibraryCalls(module);
    }
    return TRUE;
}

typedef struct {
    WCHAR text[FM_TEXT_CAPACITY];
    ULONGLONG epoch;
    BOOL allow;
    BOOL visible;
    BOOL wantFocus;
    BOOL stateDirty;
    BOOL viewDirty;
} FM_INPUT;

struct FM_WINDOW {
    LONG refs;
    SRWLOCK gate;
    HANDLE ready, quit, changed, stop, sessionEnd, thread;
    HMODULE threadModule;             // independent reference, even on startup/teardown timeout
    DWORD createError;
    BOOL created;
    FM_INPUT pending;
    // Everything below belongs exclusively to the message thread.
    HWND hwnd, state, button;
    HFONT font;
    HBRUSH darkSurface;
    UINT dpi;
    BOOL dark, queryPending, ending, inLayout;
    ULONGLONG displayedEpoch, consumedEpoch;
    BOOL displayedAllow;
    WCHAR text[FM_TEXT_CAPACITY];
};

static SRWLOCK classGate = SRWLOCK_INIT;
static ULONG classUsers;
static LPCWSTR const windowTitle = L"帧格 · 轻量模式";
static LRESULT CALLBACK MiniProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);

// Keep the UTF-16 boundary intact. Bound both reading and painting of caller-supplied diagnostics.
static void copy_text(WCHAR *dst, LPCWSTR src)
{
    UINT i = 0;
    if (!src || !src[0]) src = FM_BEGIN;
    while (i < FM_TEXT_CAPACITY - 1 && src[i]) { dst[i] = src[i]; ++i; }
    if (src[i]) {
        --i;
        if (i && dst[i-1] >= 0xD800 && dst[i-1] <= 0xDBFF) --i;
        dst[i++] = 0x2026;
    }
    dst[i] = 0;
}

static BOOL same_text(LPCWSTR a, LPCWSTR b)
{
    while (*a && *a == *b) { ++a; ++b; }
    return *a == *b;
}

static void close_if(HANDLE handle) { if (handle) CloseHandle(handle); }

static void release_window(FM_WINDOW *w)
{
    if (!InterlockedDecrement(&w->refs)) {
        close_if(w->ready); close_if(w->quit); close_if(w->changed);
        close_if(w->stop); close_if(w->sessionEnd); close_if(w->thread);
        HeapFree(GetProcessHeap(), 0, w);
    }
}

static BOOL acquire_class(void)
{
    BOOL ok = TRUE;
    AcquireSRWLockExclusive(&classGate);
    if (!classUsers) {
        WNDCLASSEXW wc = {sizeof(wc)};
        wc.lpfnWndProc = MiniProc;
        wc.hInstance = FM_MODULE;
        wc.hCursor = LoadCursorW(NULL, IDC_ARROW);
        wc.hbrBackground = GetSysColorBrush(COLOR_WINDOW);
        // Use the apphost's fixed application icon (ordinal 32512 if present); never search for files.
        wc.hIcon = LoadIconW(GetModuleHandleW(NULL), MAKEINTRESOURCEW(32512));
        if (!wc.hIcon) wc.hIcon = LoadIconW(NULL, IDI_APPLICATION);
        wc.lpszClassName = FM_WINDOW_CLASS;
        ok = RegisterClassExW(&wc) != 0;
        if (!ok && GetLastError() == ERROR_CLASS_ALREADY_EXISTS) {
            WNDCLASSEXW existing = {sizeof(existing)};
            ok = GetClassInfoExW(FM_MODULE, FM_WINDOW_CLASS, &existing) && existing.lpfnWndProc == MiniProc;
        }
    }
    if (ok) ++classUsers;
    ReleaseSRWLockExclusive(&classGate);
    return ok;
}

static void release_class(void)
{
    AcquireSRWLockExclusive(&classGate);
    if (!--classUsers) UnregisterClassW(FM_WINDOW_CLASS, FM_MODULE);
    ReleaseSRWLockExclusive(&classGate);
}

static int scale(int n, UINT dpi) { return MulDiv(n, (int)dpi, 96); }
static int min_int(int a, int b) { return a < b ? a : b; }
static int max_int(int a, int b) { return a > b ? a : b; }

static HFONT current_font(FM_WINDOW *w)
{
    return w->font ? w->font : (HFONT)GetStockObject(DEFAULT_GUI_FONT);
}

static void refresh_font(FM_WINDOW *w)
{
    NONCLIENTMETRICSW metrics = {sizeof(metrics)};
    HFONT fresh = NULL, old = w->font;
    if (SystemParametersInfoForDpi(SPI_GETNONCLIENTMETRICS, sizeof(metrics), &metrics, 0, w->dpi))
        fresh = CreateFontIndirectW(&metrics.lfMessageFont);
    w->font = fresh;
    SendMessageW(w->state, WM_SETFONT, (WPARAM)current_font(w), TRUE);
    SendMessageW(w->button, WM_SETFONT, (WPARAM)current_font(w), TRUE);
    if (old) DeleteObject(old);
}

static void refresh_theme(FM_WINDOW *w)
{
    HIGHCONTRASTW hc = {sizeof(hc)};
    DWORD light = 1, n = sizeof(light);
    BOOL dark = SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(hc), &hc, 0)
        && !(hc.dwFlags & HCF_HIGHCONTRASTON)
        && RegGetValueW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize",
            L"AppsUseLightTheme", RRF_RT_REG_DWORD, NULL, &light, &n) == ERROR_SUCCESS && light == 0;
    if (dark && !w->darkSurface) w->darkSurface = CreateSolidBrush(RGB(32,32,32));
    dark = dark && w->darkSurface != NULL;
    if (dark != w->dark) {
        w->dark = dark;
        SendMessageW(w->button, BM_SETSTYLE, dark ? BS_OWNERDRAW : BS_PUSHBUTTON, TRUE);
    }
    // Documented attribute on supporting systems. Old Windows keeps its system caption.
    DwmSetWindowAttribute(w->hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, &dark, sizeof(dark));
    RedrawWindow(w->hwnd, NULL, NULL, RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_FRAME);
}

static void layout(FM_WINDOW *w, const RECT *suggested)
{
    RECT work, pos, nonclient = {0}, measure;
    MONITORINFO mi = {sizeof(mi)};
    HMONITOR mon;
    HDC dc;
    int widest, cw, margin, gap, lineHeight, textHeight, buttonHeight, buttonWidth, ch, ow, oh, x, y;
    if (!w->state || !w->button || w->inLayout) return;
    w->inLayout = TRUE;
    GetWindowRect(w->hwnd, &pos);
    if (suggested) pos = *suggested;
    mon = MonitorFromRect(&pos, MONITOR_DEFAULTTONEAREST);
    if (GetMonitorInfoW(mon, &mi)) work = mi.rcWork;
    else if (!SystemParametersInfoW(SPI_GETWORKAREA, 0, &work, 0)) { work.left=0; work.top=0; work.right=GetSystemMetrics(SM_CXSCREEN); work.bottom=GetSystemMetrics(SM_CYSCREEN); }
    AdjustWindowRectExForDpi(&nonclient, FM_STYLE, FALSE, FM_EXSTYLE, w->dpi);
    widest = max_int(1, work.right - work.left - (nonclient.right-nonclient.left));
    cw = min_int(scale(344, w->dpi), widest);
    margin = min_int(scale(16, w->dpi), cw / 8); gap = scale(12, w->dpi);
    lineHeight = scale(18, w->dpi); textHeight = lineHeight;
    measure.left = measure.top = measure.bottom = 0; measure.right = max_int(1, cw - 2*margin);
    dc = GetDC(w->state);
    if (dc) {
        TEXTMETRICW tm;
        HGDIOBJ old = SelectObject(dc, current_font(w));
        if (GetTextMetricsW(dc, &tm)) lineHeight = max_int(lineHeight, tm.tmHeight);
        WCHAR shown[FM_TEXT_CAPACITY];
        GetWindowTextW(w->state, shown, FM_TEXT_CAPACITY);
        DrawTextW(dc, shown, -1, &measure, DT_CALCRECT | DT_WORDBREAK | DT_EDITCONTROL | DT_NOPREFIX);
        textHeight = max_int(lineHeight, measure.bottom - measure.top) + scale(3, w->dpi);
        SelectObject(dc, old); ReleaseDC(w->state, dc);
    }
    buttonHeight = max_int(scale(34, w->dpi), lineHeight + scale(12, w->dpi));
    buttonWidth = min_int(max_int(scale(120, w->dpi), lineHeight * 5), max_int(1, cw - 2*margin));
    ch = min_int(work.bottom-work.top - (nonclient.bottom-nonclient.top), 2*margin+textHeight+gap+buttonHeight);
    ch = max_int(1, ch); textHeight = max_int(1, ch-2*margin-gap-buttonHeight);
    ow = cw + nonclient.right-nonclient.left; oh = ch + nonclient.bottom-nonclient.top;
    x = max_int(work.left, min_int(pos.left, work.right - ow)); y = max_int(work.top, min_int(pos.top, work.bottom - oh));
    SetWindowPos(w->hwnd, NULL, x, y, ow, oh, SWP_NOZORDER | SWP_NOACTIVATE);
    MoveWindow(w->state, margin, margin, max_int(1,cw-2*margin), textHeight, TRUE);
    MoveWindow(w->button, cw-margin-buttonWidth, max_int(0,ch-margin-buttonHeight), buttonWidth, buttonHeight, TRUE);
    w->inLayout = FALSE;
}

static BOOL allowed(FM_WINDOW *w)
{
    return w->displayedAllow && w->displayedEpoch != w->consumedEpoch && !w->queryPending && !w->ending;
}

static void sync_controls(FM_WINDOW *w)
{
    BOOL active = allowed(w);
    HMENU sys = GetSystemMenu(w->hwnd, FALSE);
    EnableWindow(w->button, active);
    if (sys) { EnableMenuItem(sys, SC_CLOSE, MF_BYCOMMAND | (active ? MF_ENABLED : MF_GRAYED)); DrawMenuBar(w->hwnd); }
    if (active && GetActiveWindow() == w->hwnd && GetFocus() == w->hwnd) SetFocus(w->button);
}

static void show_text(FM_WINDOW *w, LPCWSTR text)
{
    SetWindowTextW(w->state, text);
    NotifyWinEvent(EVENT_OBJECT_NAMECHANGE, w->state, OBJID_CLIENT, CHILDID_SELF);
    layout(w, NULL);
}

static void manual_stop(FM_WINDOW *w)
{
    BOOL current;
    if (!allowed(w)) return;
    // Avoid clicking an old presentation after a cross-thread state change but before paint.
    AcquireSRWLockShared(&w->gate);
    current = w->pending.allow && w->pending.epoch == w->displayedEpoch && w->pending.visible;
    ReleaseSRWLockShared(&w->gate);
    if (!current || WaitForSingleObject(w->quit, 0) == WAIT_OBJECT_0) return;
    w->consumedEpoch = w->displayedEpoch;
    sync_controls(w);
    show_text(w, FM_STOPPING);
    SetEvent(w->stop);
}

static void apply_pending(FM_WINDOW *w)
{
    FM_INPUT snapshot;
    AcquireSRWLockExclusive(&w->gate);
    snapshot = w->pending;
    w->pending.stateDirty = w->pending.viewDirty = w->pending.wantFocus = FALSE;
    ReleaseSRWLockExclusive(&w->gate);
    if (snapshot.stateDirty && !w->ending) {
        w->displayedEpoch = snapshot.epoch; w->displayedAllow = snapshot.allow;
        copy_text(w->text, snapshot.text);
        show_text(w, w->text); sync_controls(w);
    }
    if (snapshot.viewDirty && !w->ending) {
        if (!snapshot.visible) ShowWindow(w->hwnd, SW_HIDE);
        else if (snapshot.wantFocus) {
            ShowWindow(w->hwnd, IsIconic(w->hwnd) ? SW_RESTORE : SW_SHOW);
            SetForegroundWindow(w->hwnd); // foreground policy is respected; no global input/attach tricks
            SetActiveWindow(w->hwnd);
            if (allowed(w)) {
                SendMessageW(w->hwnd, WM_CHANGEUISTATE, MAKEWPARAM(UIS_CLEAR, UISF_HIDEFOCUS), 0);
                SetFocus(w->button);
            }
        } else if (!IsWindowVisible(w->hwnd)) ShowWindow(w->hwnd, SW_SHOWNOACTIVATE);
    }
}

static void paint_dark_button(FM_WINDOW *w, const DRAWITEMSTRUCT *draw)
{
    RECT r = draw->rcItem, focus = r;
    HDC dc = draw->hDC;
    int save = SaveDC(dc);
    BOOL disabled = (draw->itemState & ODS_DISABLED) != 0;
    BOOL pressed = (draw->itemState & ODS_SELECTED) != 0;
    HBRUSH b = (HBRUSH)GetStockObject(DC_BRUSH);
    SetDCBrushColor(dc, disabled ? RGB(43,43,43) : pressed ? RGB(63,63,63) : RGB(53,53,53)); FillRect(dc, &r, b);
    SetDCBrushColor(dc, disabled ? RGB(101,101,101) : RGB(154,154,154)); FrameRect(dc, &r, b);
    SetTextColor(dc, disabled ? RGB(188,188,188) : RGB(245,245,245)); SetBkMode(dc, TRANSPARENT);
    SelectObject(dc, current_font(w)); DrawTextW(dc, L"关闭帧格", -1, &r, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
    if ((draw->itemState & ODS_FOCUS) && !disabled) {
        int inset = max_int(2, scale(3, w->dpi)); InflateRect(&focus, -inset, -inset);
        SetDCBrushColor(dc, RGB(240,240,240)); FrameRect(dc, &focus, b);
    }
    RestoreDC(dc, save);
}

static LRESULT CALLBACK MiniProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    FM_WINDOW *w = (FM_WINDOW *)GetWindowLongPtrW(hwnd, GWLP_USERDATA);
    if (msg == WM_NCCREATE) {
        w = (FM_WINDOW *)((CREATESTRUCTW *)lp)->lpCreateParams;
        w->hwnd = hwnd; SetWindowLongPtrW(hwnd, GWLP_USERDATA, (LONG_PTR)w);
    }
    if (!w) return DefWindowProcW(hwnd, msg, wp, lp);
    switch (msg) {
    case WM_CREATE:
        w->dpi = GetDpiForWindow(hwnd); if (!w->dpi) w->dpi = 96;
        w->state = CreateWindowExW(0, L"STATIC", FM_BEGIN, WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX | SS_EDITCONTROL,
            0,0,1,1, hwnd, (HMENU)(INT_PTR)FM_ID_STATE, FM_MODULE, NULL);
        w->button = CreateWindowExW(0, L"BUTTON", L"关闭帧格", WS_CHILD | WS_VISIBLE | WS_DISABLED | WS_TABSTOP | BS_PUSHBUTTON,
            0,0,1,1, hwnd, (HMENU)(INT_PTR)FM_ID_STOP, FM_MODULE, NULL);
        if (!w->state || !w->button) return -1;
        refresh_font(w); refresh_theme(w); sync_controls(w); layout(w, NULL); return 0;
    case WM_COMMAND:
        if (LOWORD(wp) == FM_ID_STOP && HIWORD(wp) == BN_CLICKED && (HWND)lp == w->button) { manual_stop(w); return 0; }
        break;
    case WM_CLOSE: manual_stop(w); return 0; // Never DestroyWindow as a side-effect of X/Alt+F4.
    case WM_SETFOCUS:
        if (w->button && allowed(w)) SetFocus(w->button);
        return 0;
    case WM_QUERYENDSESSION:
        w->queryPending = TRUE; sync_controls(w); return TRUE;
    case WM_ENDSESSION:
        if (!wp) { if (!w->ending) { w->queryPending = FALSE; sync_controls(w); } return 0; }
        if (!w->ending) {
            w->ending = TRUE; sync_controls(w); show_text(w, FM_ENDING);
            if (w->sessionEnd) {
                SetEvent(w->sessionEnd);
                // One bounded chance for the owner to finish its existing cleanup. Never veto shutdown.
                WaitForSingleObject(w->quit, FM_SHUTDOWN_GRACE_MS);
            }
        }
        return 0;
    case WM_DPICHANGED:
        w->dpi = HIWORD(wp); if (!w->dpi) w->dpi = 96;
        refresh_font(w); layout(w, (const RECT *)lp); return 0;
    case WM_SETTINGCHANGE: case WM_SYSCOLORCHANGE: case WM_THEMECHANGED:
        if (w->state && w->button) { refresh_font(w); refresh_theme(w); layout(w, NULL); }
        break;
    case WM_CTLCOLORSTATIC:
        if ((HWND)lp == w->state) {
            HDC dc = (HDC)wp;
            SetTextColor(dc,w->dark ? RGB(245,245,245) : GetSysColor(COLOR_WINDOWTEXT));
            SetBkColor(dc,w->dark ? RGB(32,32,32) : GetSysColor(COLOR_WINDOW));
            return (LRESULT)(w->dark ? w->darkSurface : GetSysColorBrush(COLOR_WINDOW));
        }
        break;
    case WM_ERASEBKGND:
        if (w->dark) { RECT r; GetClientRect(hwnd, &r); FillRect((HDC)wp,&r,w->darkSurface); return 1; }
        break;
    case WM_DRAWITEM:
        if (wp == FM_ID_STOP && w->dark) { paint_dark_button(w,(const DRAWITEMSTRUCT *)lp); return TRUE; }
        break;
    case WM_NCDESTROY:
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
        w->hwnd = w->state = w->button = NULL;
        SetEvent(w->quit);
        break;
    }
    return DefWindowProcW(hwnd,msg,wp,lp);
}

static void pump(FM_WINDOW *w)
{
    HANDLE waits[2] = { w->quit, w->changed };
    for (;;) {
        DWORD r = MsgWaitForMultipleObjectsEx(2,waits,INFINITE,QS_ALLINPUT,MWMO_INPUTAVAILABLE);
        if (r == WAIT_OBJECT_0+1) { apply_pending(w); }
        else if (r != WAIT_OBJECT_0+2) break;
        for (int i = 0; i < 32; ++i) {
            MSG m;
            if (!PeekMessageW(&m,NULL,0,0,PM_REMOVE)) break;
            if (m.message == WM_QUIT || WaitForSingleObject(w->quit,0) == WAIT_OBJECT_0) return;
            if (m.message == WM_KEYDOWN && (m.hwnd == w->button || m.hwnd == w->hwnd)) {
                if (m.wParam == VK_TAB) {
                    if (allowed(w)) {
                        SendMessageW(w->hwnd, WM_CHANGEUISTATE, MAKEWPARAM(UIS_CLEAR,UISF_HIDEFOCUS), 0);
                        SetFocus(w->button);
                    }
                    continue;
                }
                if (m.wParam == VK_RETURN && GetFocus() == w->button) {
                    if (!(m.lParam & (1UL << 30))) SendMessageW(w->button,BM_CLICK,0,0);
                    continue;
                }
            }
            // The real native BUTTON handles Space, pointer input and its accessibility action.
            TranslateMessage(&m); DispatchMessageW(&m);
        }
    }
}

static DWORD WINAPI window_thread(void *arg)
{
    FM_WINDOW *w = (FM_WINDOW *)arg;
    HMODULE module = w->threadModule;
    BOOL registered;
    SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    registered = acquire_class();
    if (registered) {
        HWND hwnd = CreateWindowExW(FM_EXSTYLE, FM_WINDOW_CLASS, windowTitle, FM_STYLE,
            CW_USEDEFAULT,CW_USEDEFAULT,320,125,NULL,NULL,FM_MODULE,w);
        w->created = hwnd != NULL;
    }
    if (!w->created) { w->createError = GetLastError(); if (!w->createError) w->createError = ERROR_CANNOT_MAKE; }
    SetEvent(w->ready);
    if (w->created) pump(w);
    if (w->hwnd) DestroyWindow(w->hwnd);
    if (w->font) DeleteObject(w->font);
    if (w->darkSurface) DeleteObject(w->darkSurface);
    if (registered) release_class();
    release_window(w);
    FreeLibraryAndExitThread(module, 0);
}

static BOOL duplicate_event(HANDLE src, HANDLE *dst)
{
    HANDLE process = GetCurrentProcess();
    return DuplicateHandle(process,src,process,dst,EVENT_MODIFY_STATE,FALSE,0);
}

FM_WINDOW *WINAPI FrameMini_CreateV1(HANDLE stopEvent, HANDLE sessionEndEvent)
{
    FM_WINDOW *w;
    DWORD error, wait;
    if (!stopEvent) { SetLastError(ERROR_INVALID_PARAMETER); return NULL; }
    w = (FM_WINDOW *)HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,sizeof(*w));
    if (!w) { SetLastError(ERROR_NOT_ENOUGH_MEMORY); return NULL; }
    w->refs = 1;
    copy_text(w->text,FM_BEGIN); copy_text(w->pending.text,FM_BEGIN);
    if (!(w->ready = CreateEventW(NULL,TRUE,FALSE,NULL)) || !(w->quit = CreateEventW(NULL,TRUE,FALSE,NULL))
        || !(w->changed = CreateEventW(NULL,FALSE,FALSE,NULL)) || !duplicate_event(stopEvent,&w->stop)
        || (sessionEndEvent && !duplicate_event(sessionEndEvent,&w->sessionEnd))
        || !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)&__ImageBase, &w->threadModule)) {
        error=GetLastError(); release_window(w); SetLastError(error); return NULL;
    }
    InterlockedIncrement(&w->refs);
    w->thread = CreateThread(NULL,0,window_thread,w,0,NULL);
    if (!w->thread) {
        error=GetLastError(); FreeLibrary(w->threadModule); release_window(w); release_window(w); SetLastError(error); return NULL;
    }
    wait = WaitForSingleObject(w->ready,5000);
    if (wait == WAIT_OBJECT_0 && w->created) return w;
    error = wait == WAIT_TIMEOUT ? ERROR_TIMEOUT : wait == WAIT_OBJECT_0 ? w->createError : GetLastError();
    SetEvent(w->quit); release_window(w); SetLastError(error); return NULL;
}

void WINAPI FrameMini_SetStateV1(FM_WINDOW *w, LPCWSTR text, BOOL allowStop)
{
    WCHAR bounded[FM_TEXT_CAPACITY];
    BOOL dirty;
    if (!w) return;
    copy_text(bounded,text); allowStop = !!allowStop;
    AcquireSRWLockExclusive(&w->gate);
    dirty = w->pending.allow != allowStop || !same_text(w->pending.text,bounded);
    if (dirty) {
        if (allowStop && !w->pending.allow) ++w->pending.epoch;
        w->pending.allow = allowStop; copy_text(w->pending.text,bounded); w->pending.stateDirty = TRUE;
    }
    ReleaseSRWLockExclusive(&w->gate);
    if (dirty) SetEvent(w->changed);
}

void WINAPI FrameMini_ViewV1(FM_WINDOW *w, UINT action)
{
    if (!w || action < FM_SHOW || action > FM_HIDE) return;
    AcquireSRWLockExclusive(&w->gate);
    w->pending.visible = action != FM_HIDE;
    if (action != FM_SHOW) w->pending.wantFocus = action == FM_FOCUS;
    w->pending.viewDirty = TRUE;
    ReleaseSRWLockExclusive(&w->gate); SetEvent(w->changed);
}

BOOL WINAPI FrameMini_IsAliveV1(FM_WINDOW *w)
{
    return w && WaitForSingleObject(w->quit,0) == WAIT_TIMEOUT && WaitForSingleObject(w->thread,0) == WAIT_TIMEOUT;
}

void WINAPI FrameMini_DestroyV1(FM_WINDOW *w)
{
    if (!w) return;
    SetEvent(w->quit);
    WaitForSingleObject(w->thread, 5000);
    release_window(w); // On an exceptional OS/UI stall, the thread still owns its data, events and module.
}
