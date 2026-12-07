"""Apply startup scheduling to a private, prepared Windows MPV source tree."""

from pathlib import Path
import sys

HEADERS = Path(__file__).resolve().parent / 'src'
EDITS = {
    "common/global.h": [
        (
            "#define MPV_MPV_H",
            (
                "#define MPV_MPV_H\n"
                "#include <stdint.h>\n"
                "#include <stdatomic.h>"
            ),
        ),
        (
            "struct mpv_global {",
            (
                "struct mpv_global {\n"
                "    _Atomic(int64_t) yy_startup_deadline;"
            ),
        ),
    ],
    "player/main.c": [
        (
            "    mpctx->global = talloc_zero(mpctx, struct mpv_global);",
            (
                "    mpctx->global = talloc_zero(mpctx, struct mpv_global);\n"
                "    atomic_init(&mpctx->global->yy_startup_deadline, 0);"
            ),
        ),
    ],
    "player/loadfile.c": [
        (
            "    mp_notify(mpctx, MPV_EVENT_START_FILE, &start_event);",
            (
                "    yy_startup_begin(mpctx->global);\n"
                "    mp_notify(mpctx, MPV_EVENT_START_FILE, &start_event);"
            ),
        ),
        (
            (
                "terminate_playback:\n"
            ),
            (
                "terminate_playback:\n"
                "    yy_startup_end(mpctx->global, atomic_load(&mpctx->global->yy_startup_deadline));\n"
            ),
        ),
        (
            (
                "    struct demuxer *demux =\n"
                "        demux_open_url(mpctx->open_url, &p, mpctx->open_cancel, mpctx->global);"
            ),
            (
                "    struct yy_startup_cpu startup = yy_startup_cpu_enter(mpctx->global);\n"
                "    struct demuxer *demux =\n"
                "        demux_open_url(mpctx->open_url, &p, mpctx->open_cancel, mpctx->global);\n"
                "    yy_startup_cpu_restore(&startup);"
            ),
        ),
    ],
    "demux/demux.c": [
        (
            (
                "    while (!in->thread_terminate) {\n"
                "        if (thread_work(in))"
            ),
            (
                "    while (!in->thread_terminate) {\n"
                "        struct yy_startup_cpu startup = yy_startup_cpu_enter(in->d_user->global);\n"
                "        bool more = thread_work(in);\n"
                "        yy_startup_cpu_restore(&startup);\n"
                "        if (more)"
            ),
        ),
    ],
    "filters/f_decoder_wrapper.c": [
        (
            (
                "        mp_filter_graph_run(p->dec_root_filter);\n"
                "        update_cached_values(p);"
            ),
            (
                "        struct yy_startup_cpu startup = yy_startup_cpu_enter(p->dec_root_filter->global);\n"
                "        mp_filter_graph_run(p->dec_root_filter);\n"
                "        yy_startup_cpu_restore(&startup);\n"
                "        update_cached_values(p);"
            ),
        ),
    ],
    "player/playloop.c": [
        (
            "        mpctx->restart_complete = true;",
            (
                "        // Audio-only has no video output callback to settle the opening scope.\n"
                "        if (!mpctx->video_out)\n"
                "            yy_startup_end(mpctx->global, atomic_load(&mpctx->global->yy_startup_deadline));\n"
                "        mpctx->restart_complete = true;"
            ),
        ),
    ],
    "video/out/vo.c": [
        (
            "#include \"vo.h\"",
            (
                "#include \"vo.h\"\n"
                "#include \"common/yingyu_startup.h\"\n"
                "#include \"yingyu_startup_d3d11.h\""
            ),
        ),
        (
            "    int r = vo->driver->preinit(vo) ? -1 : 0;",
            (
                "    struct yy_startup_cpu startup = yy_startup_cpu_enter(vo->global);\n"
                "    int r = vo->driver->preinit(vo) ? -1 : 0;\n"
                "    yy_startup_cpu_restore(&startup);"
            ),
        ),
        (
            (
                "        stats_time_start(in->stats, \"video-draw\");\n"
                "\n"
                "        in->visible = vo->driver->draw_frame(vo, frame);"
            ),
            (
                "        int64_t startup = frame->current && !frame->redraw && !frame->repeat\n"
                "            ? yy_startup_ticket(vo->global) : 0;\n"
                "        struct yy_startup_graphics graphics = yy_startup_graphics_enter(\n"
                "            startup && vo->driver->startup_gpu_device ? vo->driver->startup_gpu_device(vo) : NULL);\n"
                "        struct yy_startup_cpu draw = startup ? yy_startup_cpu_enter(vo->global)\n"
                "            : (struct yy_startup_cpu){0};\n"
                "        stats_time_start(in->stats, \"video-draw\");\n"
                "\n"
                "        in->visible = vo->driver->draw_frame(vo, frame);\n"
                "        yy_startup_cpu_restore(&draw);"
            ),
        ),
        (
            (
                "        vo->driver->flip_page(vo);\n"
            ),
            (
                "        vo->driver->flip_page(vo);\n"
                "        yy_startup_graphics_restore(&graphics);\n"
                "        if (startup && in->visible)\n"
                "            yy_startup_end(vo->global, startup);\n"
            ),
        ),
    ],
    "video/out/vo.h": [
        (
            "    bool (*draw_frame)(struct vo *vo, struct vo_frame *frame);",
            (
                "    bool (*draw_frame)(struct vo *vo, struct vo_frame *frame);\n"
                "    void *(*startup_gpu_device)(struct vo *vo);"
            ),
        ),
    ],
    "video/out/vo_gpu.c": [
        (
            "static bool draw_frame(struct vo *vo, struct vo_frame *frame)",
            (
                "#if HAVE_D3D11\n"
                "#include \"video/out/d3d11/ra_d3d11.h\"\n"
                "#endif\n"
                "\n"
                "static void *startup_gpu_device(struct vo *vo)\n"
                "{\n"
                "#if HAVE_D3D11\n"
                "    struct gpu_priv *p = vo->priv;\n"
                "    if (ra_is_d3d11(p->ctx->ra))\n"
                "        return ra_d3d11_get_device(p->ctx->ra);\n"
                "#endif\n"
                "    return NULL;\n"
                "}\n"
                "\n"
                "static bool draw_frame(struct vo *vo, struct vo_frame *frame)"
            ),
        ),
        (
            "    .draw_frame = draw_frame,",
            (
                "    .draw_frame = draw_frame,\n"
                "    .startup_gpu_device = startup_gpu_device,"
            ),
        ),
    ],
    "video/out/vo_gpu_next.c": [
        (
            "static bool draw_frame(struct vo *vo, struct vo_frame *frame)",
            (
                "#if HAVE_D3D11\n"
                "#include \"video/out/d3d11/ra_d3d11.h\"\n"
                "#endif\n"
                "\n"
                "static void *startup_gpu_device(struct vo *vo)\n"
                "{\n"
                "#if HAVE_D3D11\n"
                "    struct priv *p = vo->priv;\n"
                "    if (ra_is_d3d11(p->ra_ctx->ra))\n"
                "        return ra_d3d11_get_device(p->ra_ctx->ra);\n"
                "#endif\n"
                "    return NULL;\n"
                "}\n"
                "\n"
                "static bool draw_frame(struct vo *vo, struct vo_frame *frame)"
            ),
        ),
        (
            "    .draw_frame = draw_frame,",
            (
                "    .draw_frame = draw_frame,\n"
                "    .startup_gpu_device = startup_gpu_device,"
            ),
        ),
    ],
}
INCLUDES = {
    "player/loadfile.c": '#include "core.h"',
    "player/playloop.c": '#include "core.h"',
    "demux/demux.c": '#include "common/global.h"',
    "filters/f_decoder_wrapper.c": '#include "f_decoder_wrapper.h"',
}


def apply(root: Path) -> None:
    outputs = {}
    for relative, edits in EDITS.items():
        path = root / relative
        source = path.read_text(encoding="utf-8")
        if relative in INCLUDES:
            header = INCLUDES[relative]
            edits = [(header, header + '\n#include "common/yingyu_startup.h"'), *edits]
        for before, after in edits:
            if after in source:
                continue
            if source.count(before) != 1:
                raise ValueError(f"{relative}: MPV source anchor changed: {before!r}")
            source = source.replace(before, after, 1)
        outputs[path] = source

    for name, relative in [("yingyu_startup.h", "common/yingyu_startup.h"),
                           ("yingyu_startup_d3d11.h", "video/out/yingyu_startup_d3d11.h")]:
        outputs[root / relative] = (HEADERS / name).read_text(encoding="utf-8")
    for path, source in outputs.items():
        if not path.exists() or path.read_text(encoding="utf-8") != source:
            path.write_text(source, encoding="utf-8", newline="\n")


if __name__ == "__main__":
    apply(Path(sys.argv[1]).resolve())
