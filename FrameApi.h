#pragma once
#include <windows.h>

// RCG API (RC Graphics API) — optional Windows x64 ABI. The caller owns the successful CoTaskMem allocation.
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

// V2 is additive. A region is in physical pixels of the unscaled source.
// Set both expected dimensions for a region. A resize invalidates the request.
// Zero all six geometry fields for the whole window. The host must check
// authorization, sensitive controls and ownership before and after every call.
enum RcgCapability : UINT {
    RcgScale = 1, RcgCrop = 2, RcgNativeForms = 4, RcgCancel = 8, RcgPerWindow = 16, RcgWatch = 32, RcgVisit = 64, RcgPair = 128,
    RcgWatchBox = 256
};
enum RcgRoute : UINT {
    RcgFull = 1, RcgScaled = 2, RcgForm = 3, RcgDirect = 4,
    RcgRegion = 5, RcgRegionScaled = 6, RcgPreviewTile = 7
};
struct RcgInfo {
    UINT bytes, abi, features, maxPixels, maxSide, maxTargets;
};
struct RcgRequest {
    RcFrameRequest frame;          // frame.bytes is sizeof(RcgRequest) for V2.
    UINT expectedWidth, expectedHeight;
    UINT left, top, width, height;
};
// Successful reads return a tightly packed sRGB-compatible BGRA8 plane. Width
// and height describe that plane. sourceWidth/Height identify the full source.
// Setup, frame acquisition and readback durations are in microseconds. These
// measurements exclude host privacy checks, image conversions and encoding.
typedef HRESULT (WINAPI* RcgQueryV2Fn)(RcgInfo*);
typedef HRESULT (WINAPI* RcgReadV2Fn)(const RcgRequest*, RcFrameResult*);
// Close one HWND or pass NULL to discard every target and its frame resources.
// Stop readers first. The inert capture runtime contains no target or pixels.
typedef void (WINAPI* RcgCloseV2Fn)(HWND window);
// Optional final teardown after all reads and callbacks have returned. Do not
// reuse a plugin after shutdown or call it from DllMain.
typedef void (WINAPI* RcgShutdownV2Fn)();

// Blocking, revocable, preview-only observation. The callback runs on the
// calling thread. A null plane requests a fresh host privacy check. S_OK
// continues, S_FALSE stops, and an error fails the observation. A non-null
// plane and its pixel pointer are borrowed only for the duration of the call.
// Never treat a preview as proof of freshness or authorization for an action.
// Provide a cancellation event. No exact or region flags on this path.
// RcgWatchBoxV2 uses a separate, immutable box in full PREVIEW pixels.
// The request itself is a whole-window watch. Set all six geometry fields in
// RcgRequest to zero. Supply the exact original and full-preview dimensions
// observed earlier. Both must still match. The source is sampled on the same
// grid as a full preview; no second resize. Route 7 returns just the box,
// retaining the full source dimensions. This path is never action authority.
struct RcgPreviewBox {
    UINT bytes;
    UINT sourceWidth, sourceHeight, previewWidth, previewHeight;
    UINT left, top, width, height;
};
typedef HRESULT (WINAPI* RcgPreviewFn)(const RcFrameResult* borrowed, void* context);
typedef HRESULT (WINAPI* RcgWatchV2Fn)(const RcgRequest*, UINT minIntervalMs,
    UINT durationMs, RcgPreviewFn, void* context);

typedef HRESULT (WINAPI* RcgWatchBoxV2Fn)(const RcgRequest*, const RcgPreviewBox*,
    UINT minIntervalMs, UINT durationMs, RcgPreviewFn, void* context);

// Optional direct handoff for hosts which immediately materialize their own
// immutable image. Each row has width*4 valid bytes. Ignore any extra padding.
// The callback can copy pixels only while running and must not call back into
// RCG. Do not expose the image until the function and the host's final privacy
// checks have succeeded. No pixel ownership crosses this interface.
typedef HRESULT (WINAPI* RcgPlaneFn)(const RcFrameResult* borrowed, UINT pitch, void* context);
typedef HRESULT (WINAPI* RcgVisitV2Fn)(const RcgRequest*, RcFrameResult* metadata, RcgPlaneFn, void* context);

// Exact whole-window input. The callback sees the original first (route 1).
// When the source exceeds maxSide, the next plane is a preview of that very
// same frame (route 2 or 4). Retain neither pointer. Rejecting either plane
// invalidates both. The returned metadata describes the original only.
typedef HRESULT (WINAPI* RcgPairV2Fn)(const RcgRequest*, RcFrameResult* metadata, RcgPlaneFn, void* context);
