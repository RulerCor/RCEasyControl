#pragma once
#include <windows.h>

// Optional x64 plugin ABI. The caller owns the successful CoTaskMem allocation.
// v1 returns tightly packed, top-down BGRA8 pixels only for the requested HWND.
// The caller validates authorization, ownership and privacy before and after reading.
enum RcFrameFlags : unsigned {
    RcFrameExact = 1,       // Preserve all source pixels when validating pointer input.
    RcFrameClassic = 2,     // Host verified a conventional native form with supported children.
    RcFrameBurst = 4        // Short-lived repeated reads within an active grant.
};
struct RcFrameRequest {
    UINT bytes, flags;
    HWND window;
    DWORD process;
    UINT maxSide;
    HANDLE cancelled;
};
struct RcFrameResult {
    UINT bytes, route;
    INT width, height, sourceWidth, sourceHeight;
    BYTE* pixels;
    UINT setupUs, frameUs, copyUs, reserved;
};
typedef HRESULT (WINAPI* RcFrameReadV1Fn)(const RcFrameRequest*, RcFrameResult*);
typedef void (WINAPI* RcFrameCloseV1Fn)(HWND window);
