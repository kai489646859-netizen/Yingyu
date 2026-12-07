#pragma once

#include <d3d11.h>
#include <dxgi.h>

struct yy_startup_graphics {
    IDXGIDevice *device;
    bool raised;
};

static inline void yy_startup_graphics_restore(struct yy_startup_graphics *scope)
{
    if (!scope->device)
        return;
    if (scope->raised)
        IDXGIDevice_SetGPUThreadPriority(scope->device, 0);
    IDXGIDevice_Release(scope->device);
}

static inline struct yy_startup_graphics yy_startup_graphics_enter(ID3D11Device *device)
{
    struct yy_startup_graphics scope = {0};
    if (!device || FAILED(ID3D11Device_QueryInterface(device, &IID_IDXGIDevice,
                                                      (void **)&scope.device)))
        return scope;
    INT priority;
    // Use one relative level on the real playback device, leaving any
    // non-default priority selected by the player or driver untouched.
    scope.raised = SUCCEEDED(IDXGIDevice_GetGPUThreadPriority(scope.device, &priority))
        && priority == 0 && SUCCEEDED(IDXGIDevice_SetGPUThreadPriority(scope.device, 1));
    return scope;
}
