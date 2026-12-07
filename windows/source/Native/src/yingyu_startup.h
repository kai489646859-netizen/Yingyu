#pragma once

#include "common/global.h"
#include "osdep/timer.h"

static inline int64_t yy_startup_ticket(struct mpv_global *global)
{
    int64_t deadline = atomic_load(&global->yy_startup_deadline);
    return deadline && mp_time_ns() < deadline ? deadline : 0;
}

static inline void yy_startup_begin(struct mpv_global *global)
{
    atomic_store(&global->yy_startup_deadline, mp_time_ns_add(mp_time_ns(), 3.0));
}

static inline void yy_startup_end(struct mpv_global *global, int64_t ticket)
{
    if (ticket)
        atomic_compare_exchange_strong(&global->yy_startup_deadline, &ticket, 0);
}

#include <stdbool.h>
#include <windows.h>

struct yy_startup_cpu {
    bool raised;
};

static inline struct yy_startup_cpu yy_startup_cpu_enter(struct mpv_global *global)
{
    HANDLE thread = GetCurrentThread();
    bool raised = yy_startup_ticket(global)
        && GetThreadPriority(thread) == THREAD_PRIORITY_NORMAL
        && SetThreadPriority(thread, THREAD_PRIORITY_ABOVE_NORMAL);
    return (struct yy_startup_cpu){raised};
}

static inline void yy_startup_cpu_restore(struct yy_startup_cpu *scope)
{
    HANDLE thread = GetCurrentThread();
    if (scope->raised && GetThreadPriority(thread) == THREAD_PRIORITY_ABOVE_NORMAL)
        SetThreadPriority(thread, THREAD_PRIORITY_NORMAL);
}
