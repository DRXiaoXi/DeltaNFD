#pragma once
#include <windows.h>

// x64 / Win32 ABI v1. The two caller-owned auto-reset events are duplicated.
// Creation succeeds only after the hidden window and both controls exist.
// The owner serializes destruction with entry into the other three exports.
// The HWND/thread and all GDI objects are private to this module.
typedef struct FM_WINDOW FM_WINDOW;
#define FM_API __declspec(dllexport)
#define FM_SHOW 1
#define FM_FOCUS 2
#define FM_HIDE 3
#define FM_TEXT_CAPACITY 512
#define FM_WINDOW_CLASS L"DeltaNFD.FrameMini.Window.v1"
#define FM_ID_STATE 1001
#define FM_ID_STOP 1002
FM_API FM_WINDOW *WINAPI FrameMini_CreateV1(HANDLE stopEvent, HANDLE sessionEndEvent);
FM_API void WINAPI FrameMini_SetStateV1(FM_WINDOW *window, LPCWSTR text, BOOL allowStop);
FM_API void WINAPI FrameMini_ViewV1(FM_WINDOW *window, UINT action);
FM_API BOOL WINAPI FrameMini_IsAliveV1(FM_WINDOW *window);
FM_API void WINAPI FrameMini_DestroyV1(FM_WINDOW *window);
