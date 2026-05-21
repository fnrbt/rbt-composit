// Thin C helper library for FFmpeg struct field access from F# P/Invoke.
// Compile: cc -shared -o libcomposit_ffmpeg.so -fPIC src/ffmpeg_helpers.c -lavcodec -lavutil -lswscale

#include <libavcodec/avcodec.h>
#include <libavutil/frame.h>
#include <libavutil/imgutils.h>
#include <libavutil/opt.h>
#include <libswscale/swscale.h>
#include <stdint.h>

// ---- AVCodecContext field accessors ----

void composit_set_ctx_width(AVCodecContext *ctx, int w) { ctx->width = w; }
void composit_set_ctx_height(AVCodecContext *ctx, int h) { ctx->height = h; }
void composit_set_ctx_pix_fmt(AVCodecContext *ctx, int fmt) { ctx->pix_fmt = (enum AVPixelFormat)fmt; }
void composit_set_ctx_time_base(AVCodecContext *ctx, int num, int den) {
    ctx->time_base = (AVRational){num, den};
}
void composit_set_ctx_framerate(AVCodecContext *ctx, int num, int den) {
    ctx->framerate = (AVRational){num, den};
}
void composit_set_ctx_bit_rate(AVCodecContext *ctx, int64_t br) { ctx->bit_rate = br; }
int64_t composit_get_ctx_bit_rate(AVCodecContext *ctx) { return ctx->bit_rate; }
void composit_set_ctx_gop_size(AVCodecContext *ctx, int g) { ctx->gop_size = g; }
void composit_set_ctx_max_b_frames(AVCodecContext *ctx, int bf) { ctx->max_b_frames = bf; }

// ---- AVFrame field accessors ----

void composit_set_frame_width(AVFrame *f, int w) { f->width = w; }
void composit_set_frame_height(AVFrame *f, int h) { f->height = h; }
void composit_set_frame_format(AVFrame *f, int fmt) { f->format = fmt; }
void composit_set_frame_pts(AVFrame *f, int64_t pts) { f->pts = pts; }
uint8_t *composit_get_frame_data(AVFrame *f, int plane) { return f->data[plane]; }
int composit_get_frame_linesize(AVFrame *f, int plane) { return f->linesize[plane]; }
void composit_set_frame_pict_type(AVFrame *f, int type) { f->pict_type = (enum AVPictureType)type; }

// ---- AVPacket field accessors ----

uint8_t *composit_get_pkt_data(AVPacket *p) { return p->data; }
int composit_get_pkt_size(AVPacket *p) { return p->size; }
int composit_get_pkt_flags(AVPacket *p) { return p->flags; }

// ---- sws_scale helper ----
// Wraps sws_scale to convert a flat BGRA buffer into a destination AVFrame
// (NV12 or YUV420P), avoiding double-pointer array marshalling in P/Invoke.

int composit_scale_bgra_to_frame(struct SwsContext *sws,
                                  const uint8_t *bgra_data, int bgra_stride,
                                  int height, AVFrame *dst_frame) {
    const uint8_t *src_data[1] = { bgra_data };
    int src_strides[1] = { bgra_stride };
    return sws_scale(sws, src_data, src_strides, 0, height,
                     dst_frame->data, dst_frame->linesize);
}

// Keep old name for compatibility
int composit_scale_bgra_to_nv12(struct SwsContext *sws,
                                 const uint8_t *bgra_data, int bgra_stride,
                                 int height, AVFrame *nv12_frame) {
    return composit_scale_bgra_to_frame(sws, bgra_data, bgra_stride, height, nv12_frame);
}
