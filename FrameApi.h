#pragma once
#include <windows.h>

// RCG API (RC Graphics API), optional Windows x64 ABI. Initialize WinRT on
// each capture and cleanup thread. The host checks the target, authorization
// and privacy before capture and before publishing or consuming pixels.
enum RcFrameFlags : unsigned {
    RcFrameExact = 1,       // Preserve all source pixels when validating pointer input.
    RcFrameClassic = 2,     // Host verified a conventional native form with supported children.
    RcFrameBurst = 4,       // Short-lived repeated reads within an active grant.
    RcFrameScaleForm = 8    // V2 Read/Visit only, opt into scaled classic previews (see below).
};
struct RcFrameRequest {
    UINT bytes, flags;
    HWND window;
    DWORD process;
    UINT maxSide;
    HANDLE cancelled;        // Optional for reads. Use a manual-reset event for shared cancellation.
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
    RcgWatchBox = 256, RcgWatchPlane = 512, RcgScaledForms = 1024
};
enum RcgRoute : UINT {
    RcgFull = 1, RcgScaled = 2, RcgForm = 3, RcgDirect = 4,
    RcgRegion = 5, RcgRegionScaled = 6, RcgPreviewTile = 7, RcgFormScaled = 8
};
struct RcgInfo {
    UINT bytes, abi, features, maxPixels, maxSide, maxTargets;
};
struct RcgRequest {
    RcFrameRequest frame;          // frame.bytes is sizeof(RcgRequest) for V2.
    UINT expectedWidth, expectedHeight;
    UINT left, top, width, height;
};
// Set bytes on every request and output structure before calling. Query
// reports resource limits, distinct from the requested preview long edge.
// Pass maxSide in 128..16384 even for exact reads. On reduction, each
// dimension d uses max(1, (d * maxSide + longest / 2) / longest) with
// integer division. Use the dimensions returned by the API for later crops.
typedef HRESULT (WINAPI* RcgQueryV2Fn)(RcgInfo*);
// After negotiating RcgScaledForms, RcgNativeForms and RcgScale, a V2 host
// may add RcFrameScaleForm to RcFrameClassic for whole-window previews at
// 128..1440. This permits RcgFormScaled using the same dimensions as RcgScaled.
// Never set it for exact pixels, Pair, Watch, a region or a V1 request.
// Read V1 and V2 transfer a CoTaskMem allocation only on S_OK. Free it once
// even if host validation later rejects the frame. A failed read leaves
// pixels null. The rows are top-down, tightly packed, sRGB-compatible BGRA8.
// width/height describe the plane; sourceWidth/Height describe the full source.
// setupUs, frameUs and copyUs report ABI stages in microseconds.
typedef HRESULT (WINAPI* RcgReadV2Fn)(const RcgRequest*, RcFrameResult*);
// Close one HWND or pass NULL to discard every target and its frame resources.
// Block new calls for the target and drain its readers and callbacks first.
// Keep cancellation handles alive through the last call that uses them.
typedef void (WINAPI* RcgCloseV2Fn)(HWND window);
// Optional final teardown. Block all calls, drain capture and per-window
// closes, close all targets and wait for shutdown to return before unloading.
// Shutdown ends use of the module. Keep all RCG calls outside DllMain.
typedef void (WINAPI* RcgShutdownV2Fn)();

// Blocking, revocable, preview-only observation. The callback runs on the
// calling thread. A null plane requests a fresh host privacy check. Callback
// S_OK continues, S_FALSE stops normally, and a negative HRESULT fails.
// A non-null plane is top-down, tightly packed, sRGB-compatible BGRA8, with
// width*4 bytes per row. Its metadata and pixels expire at callback return.
// Copy inside the callback. Check authorization again at publish and consume.
// Keep the context valid until the entry point returns. Avoid reentry into RCG.
// Never treat a preview as proof of freshness or authorization for an action.
// Provide a cancellation event and an RcFrameBurst whole-window request, with
// maxSide 128..1440, minIntervalMs 33..2000 and durationMs 1..600000.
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

// Optional strided observation. Same request and timing rules as Watch.
// A null box observes the full preview. A supplied box has WatchBox semantics.
// The callback receives (nullptr, 0, context) for a fresh privacy check.
// A non-null plane borrows top-down BGRA8 at the supplied positive byte pitch.
// Read only width*4 bytes per row. Do not retain pointers or free them.
// S_OK continues, S_FALSE stops, a negative HRESULT fails. Check the current
// grant before use. copyUs ends at the mapping, excluding the host callback.
typedef HRESULT (WINAPI* RcgWatchPlaneFn)(const RcFrameResult* borrowed, UINT pitch, void* context);
typedef HRESULT (WINAPI* RcgWatchPlaneV2Fn)(const RcgRequest*, const RcgPreviewBox* optionalBox,
    UINT minIntervalMs, UINT durationMs, RcgWatchPlaneFn, void* context);

// Visit/Pair borrow top-down BGRA8 pixels and metadata for one callback.
// Read width*4 bytes per row at the supplied byte pitch. Copy inside the
// callback and avoid reentry into RCG. Return S_OK to accept a plane.
// S_FALSE or a negative HRESULT rejects it. Returned metadata owns no pixels.
// Publish only after entry-point S_OK, metadata validation and final host
// authorization, privacy and cancellation checks.
typedef HRESULT (WINAPI* RcgPlaneFn)(const RcFrameResult* borrowed, UINT pitch, void* context);
typedef HRESULT (WINAPI* RcgVisitV2Fn)(const RcgRequest*, RcFrameResult* metadata, RcgPlaneFn, void* context);

// Exact whole-window input with maxSide 128..1440. The callback sees the
// original first (route 1).
// When the source exceeds maxSide, the next plane is a preview of that very
// same frame (route 2 or 4). Stage both copies and commit them together.
// Rejection or cancellation invalidates the group. Returned metadata
// describes the original only.
typedef HRESULT (WINAPI* RcgPairV2Fn)(const RcgRequest*, RcFrameResult* metadata, RcgPlaneFn, void* context);
