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

// ============================================================================
// VAAPI H.264 encoder (Intel GPUs)
//
// Self-contained: owns the hwdevice/hwframes contexts, the BGRA->NV12 scaler
// and the upload to the VA surface. The F# side only moves BGRA bytes in and
// Annex B NALs out. hw_frames_ctx plumbing is much easier here than through
// P/Invoke accessors.
// ============================================================================

#include <libavutil/hwcontext.h>

typedef struct CompositVaapiEncoder {
    AVBufferRef *hw_device;
    AVBufferRef *hw_frames;
    AVCodecContext *ctx;
    struct SwsContext *sws;
    AVFrame *sw_frame;   // NV12 in system memory
    AVFrame *hw_frame;   // VAAPI surface
    AVPacket *pkt;
    int width, height;
    int64_t pts;
    int64_t bitrate;
} CompositVaapiEncoder;

void composit_vaapi_close(CompositVaapiEncoder *e) {
    if (!e) return;
    if (e->pkt) av_packet_free(&e->pkt);
    if (e->sw_frame) av_frame_free(&e->sw_frame);
    if (e->hw_frame) av_frame_free(&e->hw_frame);
    if (e->ctx) avcodec_free_context(&e->ctx);
    if (e->sws) sws_freeContext(e->sws);
    if (e->hw_frames) av_buffer_unref(&e->hw_frames);
    if (e->hw_device) av_buffer_unref(&e->hw_device);
    av_free(e);
}

// Open an H.264 VAAPI encoder on the given DRM render node.
// Returns NULL on any failure (no Intel GPU, no encode support, ...).
CompositVaapiEncoder *composit_vaapi_open(const char *device,
                                          int width, int height,
                                          int64_t bitrate, int fps) {
    CompositVaapiEncoder *e = av_mallocz(sizeof(*e));
    if (!e) return NULL;
    e->width = width;
    e->height = height;
    e->bitrate = bitrate;

    int ret = av_hwdevice_ctx_create(&e->hw_device, AV_HWDEVICE_TYPE_VAAPI,
                                     device, NULL, 0);
    if (ret < 0) goto fail;

    e->hw_frames = av_hwframe_ctx_alloc(e->hw_device);
    if (!e->hw_frames) goto fail;
    AVHWFramesContext *fc = (AVHWFramesContext *)e->hw_frames->data;
    fc->format = AV_PIX_FMT_VAAPI;
    fc->sw_format = AV_PIX_FMT_NV12;
    fc->width = width;
    fc->height = height;
    fc->initial_pool_size = 4;
    ret = av_hwframe_ctx_init(e->hw_frames);
    if (ret < 0) goto fail;

    const AVCodec *codec = avcodec_find_encoder_by_name("h264_vaapi");
    if (!codec) goto fail;
    e->ctx = avcodec_alloc_context3(codec);
    if (!e->ctx) goto fail;

    e->ctx->width = width;
    e->ctx->height = height;
    e->ctx->pix_fmt = AV_PIX_FMT_VAAPI;
    e->ctx->time_base = (AVRational){1, fps};
    e->ctx->framerate = (AVRational){fps, 1};
    e->ctx->bit_rate = bitrate;
    e->ctx->rc_max_rate = bitrate;
    e->ctx->gop_size = 240;            // PLI/keyframe requests drive real IDRs
    e->ctx->max_b_frames = 0;          // no reordering latency
    e->ctx->hw_frames_ctx = av_buffer_ref(e->hw_frames);
    if (!e->ctx->hw_frames_ctx) goto fail;

    AVDictionary *opts = NULL;
    av_dict_set(&opts, "rc_mode", "CBR", 0);
    av_dict_set(&opts, "async_depth", "1", 0);   // encode-as-you-go, lowest latency
    ret = avcodec_open2(e->ctx, codec, &opts);
    av_dict_free(&opts);
    if (ret < 0) goto fail;

    e->sw_frame = av_frame_alloc();
    e->hw_frame = av_frame_alloc();
    e->pkt = av_packet_alloc();
    if (!e->sw_frame || !e->hw_frame || !e->pkt) goto fail;

    e->sw_frame->width = width;
    e->sw_frame->height = height;
    e->sw_frame->format = AV_PIX_FMT_NV12;
    ret = av_frame_get_buffer(e->sw_frame, 0);
    if (ret < 0) goto fail;

    ret = av_hwframe_get_buffer(e->hw_frames, e->hw_frame, 0);
    if (ret < 0) goto fail;

    e->sws = sws_getContext(width, height, AV_PIX_FMT_BGRA,
                            width, height, AV_PIX_FMT_NV12,
                            SWS_BILINEAR, NULL, NULL, NULL);
    if (!e->sws) goto fail;

    return e;

fail:
    composit_vaapi_close(e);
    return NULL;
}

// Encode one BGRA frame.
// Returns >0 with *out_data/*out_size set when a packet is ready (valid until
// the next call), 0 when the encoder needs more input, <0 on error.
int composit_vaapi_encode(CompositVaapiEncoder *e,
                          const uint8_t *bgra, int bgra_stride, int force_key,
                          uint8_t **out_data, int *out_size, int *out_is_key) {
    if (!e) return -1;

    int ret = av_frame_make_writable(e->sw_frame);
    if (ret < 0) return ret;

    const uint8_t *src_data[1] = { bgra };
    int src_strides[1] = { bgra_stride };
    ret = sws_scale(e->sws, src_data, src_strides, 0, e->height,
                    e->sw_frame->data, e->sw_frame->linesize);
    if (ret <= 0) return -1;

    // Upload NV12 to the VA surface
    ret = av_hwframe_transfer_data(e->hw_frame, e->sw_frame, 0);
    if (ret < 0) return ret;

    e->hw_frame->pts = e->pts++;
    e->hw_frame->pict_type = force_key ? AV_PICTURE_TYPE_I : AV_PICTURE_TYPE_NONE;

    ret = avcodec_send_frame(e->ctx, e->hw_frame);
    if (ret < 0 && ret != AVERROR(EAGAIN)) return ret;

    ret = avcodec_receive_packet(e->ctx, e->pkt);
    if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF) return 0;
    if (ret < 0) return ret;

    *out_data = e->pkt->data;
    *out_size = e->pkt->size;
    *out_is_key = (e->pkt->flags & AV_PKT_FLAG_KEY) ? 1 : 0;
    // Note: pkt stays referenced until the next encode call copies it out first
    return 1;
}

// Release the packet returned by the previous composit_vaapi_encode call.
void composit_vaapi_release_packet(CompositVaapiEncoder *e) {
    if (e && e->pkt) av_packet_unref(e->pkt);
}

int64_t composit_vaapi_get_bitrate(CompositVaapiEncoder *e) {
    return e ? e->bitrate : 0;
}

int composit_vaapi_width(CompositVaapiEncoder *e) { return e ? e->width : 0; }
int composit_vaapi_height(CompositVaapiEncoder *e) { return e ? e->height : 0; }
