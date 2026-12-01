/*
 * NinjaVideo Pure-C Audio Callback Shim
 *
 * CRITICAL INVARIANT: NO managed (.NET) code ever executes on the real-time
 * audio callback thread. This file drains a lock-free SPSC ring buffer into
 * miniaudio and increments the C-side master sample counter.
 */

#define MA_NO_DECODING
#define MA_NO_ENCODING
#define MA_NO_RESOURCE_MANAGER
#define MA_NO_NODE_GRAPH
#define MA_NO_ENGINE
#define MA_NO_GENERATION
#define MINIAUDIO_IMPLEMENTATION
#include "miniaudio.h"

#include "ninjavideo_audio.h"

#include <stdatomic.h>
#include <stdlib.h>
#include <string.h>

typedef struct NvAudioRing {
    float* samples;
    uint64_t capacity_frames;
    atomic_uint_fast64_t write_index;
    atomic_uint_fast64_t read_index;
    int64_t base_timeline_frame;
} NvAudioRing;

struct NvAudioEngine {
    uint32_t sample_rate;
    uint32_t channels;
    int use_null_device;
    int device_ready;

    NvAudioRing rings[2];

    atomic_int active_ring;
    atomic_int pending_swap;      /* 0 = none, 1 = snapshot swap, 2 = seek swap */
    int pending_target_ring;
    int64_t pending_switch_frame;

    atomic_int is_playing;
    atomic_int_fast64_t consumed_samples;
    atomic_int_fast64_t output_latency_frames;
    atomic_uint_fast64_t audio_dropouts;
    atomic_uint_fast64_t swaps_applied;

    ma_context ma_ctx;
    ma_device ma_dev;
    int ma_ctx_init;
    int ma_dev_init;
};

static uint64_t min_u64(uint64_t a, uint64_t b) { return a < b ? a : b; }
static uint32_t min_u32(uint32_t a, uint32_t b) { return a < b ? a : b; }

static void nv_process_frames(NvAudioEngine* e, float* out, uint32_t frame_count)
{
    uint32_t ch = e->channels;
    if (out != NULL) {
        memset(out, 0, (size_t)frame_count * ch * sizeof(float));
    }

    int swap_type = atomic_load_explicit(&e->pending_swap, memory_order_acquire);
    if (swap_type == 2) {
        /* Seek swap: emit one period (~10 ms) of silence, switch to prefilled standby ring, reset clock */
        int t_ring = e->pending_target_ring;
        int64_t target_frame = e->pending_switch_frame;
        atomic_store_explicit(&e->active_ring, t_ring, memory_order_release);
        atomic_store_explicit(&e->consumed_samples, target_frame, memory_order_release);
        atomic_store_explicit(&e->pending_swap, 0, memory_order_release);
        atomic_fetch_add_explicit(&e->swaps_applied, 1, memory_order_relaxed);
        return;
    }

    int playing = atomic_load_explicit(&e->is_playing, memory_order_acquire);
    if (!playing) {
        if (swap_type == 1) {
            int t_ring = e->pending_target_ring;
            atomic_store_explicit(&e->active_ring, t_ring, memory_order_release);
            atomic_store_explicit(&e->pending_swap, 0, memory_order_release);
            atomic_fetch_add_explicit(&e->swaps_applied, 1, memory_order_relaxed);
        }
        return;
    }

    uint32_t frames_out = 0;
    while (frames_out < frame_count) {
        int cur_ring = atomic_load_explicit(&e->active_ring, memory_order_acquire);
        int64_t cur_pos = atomic_load_explicit(&e->consumed_samples, memory_order_relaxed);
        swap_type = atomic_load_explicit(&e->pending_swap, memory_order_acquire);

        if (swap_type == 1) {
            int64_t switch_frame = e->pending_switch_frame;
            int t_ring = e->pending_target_ring;
            if (cur_pos >= switch_frame) {
                uint64_t skip = (uint64_t)(cur_pos - switch_frame);
                NvAudioRing* dst_ring = &e->rings[t_ring];
                uint64_t w_b = atomic_load_explicit(&dst_ring->write_index, memory_order_acquire);
                uint64_t r_b = atomic_load_explicit(&dst_ring->read_index, memory_order_relaxed);
                uint64_t avail_b = (w_b > r_b) ? (w_b - r_b) : 0;
                uint64_t adv = min_u64(skip, avail_b);
                /* Strictly monotonic forward advance */
                atomic_store_explicit(&dst_ring->read_index, r_b + adv, memory_order_release);
                atomic_store_explicit(&e->active_ring, t_ring, memory_order_release);
                atomic_store_explicit(&e->pending_swap, 0, memory_order_release);
                atomic_fetch_add_explicit(&e->swaps_applied, 1, memory_order_relaxed);
                cur_ring = t_ring;
                swap_type = 0;
            }
        }

        uint32_t frames_wanted = frame_count - frames_out;
        if (swap_type == 1 && cur_pos < e->pending_switch_frame) {
            int64_t until_switch = e->pending_switch_frame - cur_pos;
            if (until_switch < (int64_t)frames_wanted) {
                frames_wanted = (uint32_t)until_switch;
            }
        }

        NvAudioRing* ring = &e->rings[cur_ring];
        uint64_t w = atomic_load_explicit(&ring->write_index, memory_order_acquire);
        uint64_t r = atomic_load_explicit(&ring->read_index, memory_order_relaxed);
        uint64_t avail = (w > r) ? (w - r) : 0;
        uint32_t n = (uint32_t)min_u64((uint64_t)frames_wanted, avail);

        if (n > 0) {
            if (out != NULL) {
                uint64_t cap = ring->capacity_frames;
                uint64_t r_mod = r % cap;
                uint32_t first = min_u32(n, (uint32_t)(cap - r_mod));
                memcpy(
                    out + (size_t)frames_out * ch,
                    ring->samples + (size_t)r_mod * ch,
                    (size_t)first * ch * sizeof(float));
                if (n > first) {
                    memcpy(
                        out + (size_t)(frames_out + first) * ch,
                        ring->samples,
                        (size_t)(n - first) * ch * sizeof(float));
                }
            }
            atomic_store_explicit(&ring->read_index, r + n, memory_order_release);
            atomic_fetch_add_explicit(&e->consumed_samples, (int64_t)n, memory_order_release);
            frames_out += n;
        }

        if (n < frames_wanted) {
            /* Underrun: if a snapshot swap is pending, enter the standby ring cleanly instead of stalling clock */
            if (swap_type == 1) {
                int64_t switch_frame = e->pending_switch_frame;
                int t_ring = e->pending_target_ring;
                uint64_t skip = (cur_pos > switch_frame) ? (uint64_t)(cur_pos - switch_frame) : 0;
                NvAudioRing* dst_ring = &e->rings[t_ring];
                uint64_t w_b = atomic_load_explicit(&dst_ring->write_index, memory_order_acquire);
                uint64_t r_b = atomic_load_explicit(&dst_ring->read_index, memory_order_relaxed);
                uint64_t avail_b = (w_b > r_b) ? (w_b - r_b) : 0;
                uint64_t adv = min_u64(skip, avail_b);
                atomic_store_explicit(&dst_ring->read_index, r_b + adv, memory_order_release);
                atomic_store_explicit(&e->active_ring, t_ring, memory_order_release);
                atomic_store_explicit(&e->pending_swap, 0, memory_order_release);
                atomic_fetch_add_explicit(&e->swaps_applied, 1, memory_order_relaxed);
                continue;
            }
            /* Underrun: out is already zeroed for remaining samples */
            atomic_fetch_add_explicit(&e->audio_dropouts, 1, memory_order_relaxed);
            break;
        }
    }
}

static void ma_data_cb(ma_device* pDevice, void* pOutput, const void* pInput, ma_uint32 frameCount)
{
    (void)pInput;
    NvAudioEngine* e = (NvAudioEngine*)pDevice->pUserData;
    if (e == NULL) {
        return;
    }
    nv_process_frames(e, (float*)pOutput, (uint32_t)frameCount);
}

NV_API NvAudioEngine* nv_audio_create(uint32_t sample_rate, uint32_t channels, uint64_t ring_capacity_frames, int use_null_device)
{
    if (sample_rate == 0 || channels == 0 || ring_capacity_frames < 1024) {
        return NULL;
    }

    NvAudioEngine* e = (NvAudioEngine*)calloc(1, sizeof(NvAudioEngine));
    if (e == NULL) return NULL;

    e->sample_rate = sample_rate;
    e->channels = channels;
    e->use_null_device = use_null_device;

    for (int i = 0; i < 2; i++) {
        e->rings[i].capacity_frames = ring_capacity_frames;
        e->rings[i].samples = (float*)calloc((size_t)ring_capacity_frames * channels, sizeof(float));
        if (e->rings[i].samples == NULL) {
            nv_audio_destroy(e);
            return NULL;
        }
        atomic_init(&e->rings[i].write_index, 0);
        atomic_init(&e->rings[i].read_index, 0);
    }

    atomic_init(&e->active_ring, 0);
    atomic_init(&e->pending_swap, 0);
    atomic_init(&e->is_playing, 0);
    atomic_init(&e->consumed_samples, 0);
    atomic_init(&e->output_latency_frames, 0);
    atomic_init(&e->audio_dropouts, 0);
    atomic_init(&e->swaps_applied, 0);

    if (!use_null_device) {
        if (ma_context_init(NULL, 0, NULL, &e->ma_ctx) == MA_SUCCESS) {
            e->ma_ctx_init = 1;
            ma_device_config cfg = ma_device_config_init(ma_device_type_playback);
            cfg.playback.format = ma_format_f32;
            cfg.playback.channels = channels;
            cfg.sampleRate = sample_rate;
            cfg.periodSizeInFrames = 480;
            cfg.dataCallback = ma_data_cb;
            cfg.pUserData = e;

            if (ma_device_init(&e->ma_ctx, &cfg, &e->ma_dev) == MA_SUCCESS) {
                e->ma_dev_init = 1;
                if (ma_device_start(&e->ma_dev) == MA_SUCCESS) {
                    e->device_ready = 1;
                }
            }
        }
    } else {
        e->device_ready = 1;
    }

    return e;
}

NV_API void nv_audio_destroy(NvAudioEngine* engine)
{
    if (engine == NULL) return;
    if (engine->ma_dev_init) {
        ma_device_uninit(&engine->ma_dev);
        engine->ma_dev_init = 0;
    }
    if (engine->ma_ctx_init) {
        ma_context_uninit(&engine->ma_ctx);
        engine->ma_ctx_init = 0;
    }
    for (int i = 0; i < 2; i++) {
        free(engine->rings[i].samples);
        engine->rings[i].samples = NULL;
    }
    free(engine);
}

NV_API int nv_audio_is_device_ready(const NvAudioEngine* engine)
{
    return engine != NULL ? engine->device_ready : 0;
}

NV_API void nv_audio_set_playing(NvAudioEngine* engine, int is_playing)
{
    if (engine == NULL) return;
    atomic_store_explicit(&engine->is_playing, is_playing ? 1 : 0, memory_order_release);
}

NV_API int nv_audio_get_playing(const NvAudioEngine* engine)
{
    if (engine == NULL) return 0;
    return atomic_load_explicit(&engine->is_playing, memory_order_acquire);
}

NV_API int nv_audio_get_active_ring(const NvAudioEngine* engine)
{
    if (engine == NULL) return 0;
    return atomic_load_explicit(&engine->active_ring, memory_order_acquire);
}

NV_API int nv_audio_is_swap_pending(const NvAudioEngine* engine)
{
    if (engine == NULL) return 0;
    return atomic_load_explicit(&engine->pending_swap, memory_order_acquire) != 0 ? 1 : 0;
}

NV_API uint64_t nv_audio_ring_write_available(const NvAudioEngine* engine, int ring_idx)
{
    if (engine == NULL || ring_idx < 0 || ring_idx > 1) return 0;
    const NvAudioRing* ring = &engine->rings[ring_idx];
    uint64_t w = atomic_load_explicit(&ring->write_index, memory_order_relaxed);
    uint64_t r = atomic_load_explicit(&ring->read_index, memory_order_acquire);
    uint64_t used = (w >= r) ? (w - r) : 0;
    return (ring->capacity_frames > used) ? (ring->capacity_frames - used) : 0;
}

NV_API uint64_t nv_audio_ring_read_available(const NvAudioEngine* engine, int ring_idx)
{
    if (engine == NULL || ring_idx < 0 || ring_idx > 1) return 0;
    const NvAudioRing* ring = &engine->rings[ring_idx];
    uint64_t w = atomic_load_explicit(&ring->write_index, memory_order_acquire);
    uint64_t r = atomic_load_explicit(&ring->read_index, memory_order_relaxed);
    return (w >= r) ? (w - r) : 0;
}

NV_API uint64_t nv_audio_ring_get_write_index(const NvAudioEngine* engine, int ring_idx)
{
    if (engine == NULL || ring_idx < 0 || ring_idx > 1) return 0;
    return atomic_load_explicit(&engine->rings[ring_idx].write_index, memory_order_acquire);
}

NV_API uint64_t nv_audio_ring_get_read_index(const NvAudioEngine* engine, int ring_idx)
{
    if (engine == NULL || ring_idx < 0 || ring_idx > 1) return 0;
    return atomic_load_explicit(&engine->rings[ring_idx].read_index, memory_order_acquire);
}

NV_API int nv_audio_ring_reset_retired(NvAudioEngine* engine, int ring_idx, int64_t base_timeline_frame)
{
    if (engine == NULL || ring_idx < 0 || ring_idx > 1) return 0;
    int active = atomic_load_explicit(&engine->active_ring, memory_order_acquire);
    int pending = atomic_load_explicit(&engine->pending_swap, memory_order_acquire);
    /* Reuse handshake guard: never reset a ring that is active or currently pending swap */
    if (active == ring_idx || pending != 0) {
        return 0;
    }
    NvAudioRing* ring = &engine->rings[ring_idx];
    atomic_store_explicit(&ring->write_index, 0, memory_order_release);
    atomic_store_explicit(&ring->read_index, 0, memory_order_release);
    ring->base_timeline_frame = base_timeline_frame;
    return 1;
}

NV_API uint64_t nv_audio_ring_write(NvAudioEngine* engine, int ring_idx, const float* interleaved_samples, uint64_t frame_count)
{
    if (engine == NULL || interleaved_samples == NULL || ring_idx < 0 || ring_idx > 1 || frame_count == 0)
        return 0;

    NvAudioRing* ring = &engine->rings[ring_idx];
    uint64_t w = atomic_load_explicit(&ring->write_index, memory_order_relaxed);
    uint64_t r = atomic_load_explicit(&ring->read_index, memory_order_acquire);
    uint64_t used = (w >= r) ? (w - r) : 0;
    uint64_t free_frames = (ring->capacity_frames > used) ? (ring->capacity_frames - used) : 0;
    uint64_t n = min_u64(frame_count, free_frames);
    if (n == 0) return 0;

    uint32_t ch = engine->channels;
    uint64_t cap = ring->capacity_frames;
    uint64_t w_mod = w % cap;
    uint64_t first = min_u64(n, cap - w_mod);

    memcpy(ring->samples + (size_t)w_mod * ch, interleaved_samples, (size_t)first * ch * sizeof(float));
    if (n > first) {
        memcpy(ring->samples, interleaved_samples + (size_t)first * ch, (size_t)(n - first) * ch * sizeof(float));
    }

    atomic_store_explicit(&ring->write_index, w + n, memory_order_release);
    return n;
}

NV_API int nv_audio_publish_swap(NvAudioEngine* engine, int target_ring, int64_t switch_timeline_frame, int is_seek)
{
    if (engine == NULL || target_ring < 0 || target_ring > 1) return 0;
    if (atomic_load_explicit(&engine->pending_swap, memory_order_acquire) != 0)
        return 0;

    engine->pending_target_ring = target_ring;
    engine->pending_switch_frame = switch_timeline_frame;
    atomic_store_explicit(&engine->pending_swap, is_seek ? 2 : 1, memory_order_release);
    return 1;
}

NV_API int64_t nv_audio_get_consumed_samples(const NvAudioEngine* engine)
{
    if (engine == NULL) return 0;
    return atomic_load_explicit(&engine->consumed_samples, memory_order_acquire);
}

NV_API void nv_audio_set_paused_consumed_samples(NvAudioEngine* engine, int64_t timeline_frame)
{
    if (engine == NULL) return;
    if (atomic_load_explicit(&engine->is_playing, memory_order_acquire) == 0) {
        atomic_store_explicit(&engine->consumed_samples, timeline_frame, memory_order_release);
    }
}

NV_API int64_t nv_audio_get_output_latency_frames(const NvAudioEngine* engine)
{
    if (engine == NULL) return 0;
    return atomic_load_explicit(&engine->output_latency_frames, memory_order_acquire);
}

NV_API void nv_audio_set_output_latency_frames(NvAudioEngine* engine, int64_t latency_frames)
{
    if (engine == NULL) return;
    atomic_store_explicit(&engine->output_latency_frames, latency_frames, memory_order_release);
}

NV_API uint64_t nv_audio_get_dropouts(const NvAudioEngine* engine)
{
    if (engine == NULL) return 0;
    return atomic_load_explicit(&engine->audio_dropouts, memory_order_acquire);
}

NV_API uint64_t nv_audio_get_swaps_applied(const NvAudioEngine* engine)
{
    if (engine == NULL) return 0;
    return atomic_load_explicit(&engine->swaps_applied, memory_order_acquire);
}

NV_API void nv_audio_pump_frames(NvAudioEngine* engine, uint32_t frame_count, float* out_samples)
{
    if (engine == NULL || frame_count == 0) return;
    nv_process_frames(engine, out_samples, frame_count);
}
