#ifndef NINJAVIDEO_AUDIO_H
#define NINJAVIDEO_AUDIO_H

#include <stdint.h>

#ifdef _WIN32
  #define NV_API __declspec(dllexport)
#else
  #define NV_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct NvAudioEngine NvAudioEngine;

NV_API NvAudioEngine* nv_audio_create(uint32_t sample_rate, uint32_t channels, uint64_t ring_capacity_frames, int use_null_device);
NV_API void nv_audio_destroy(NvAudioEngine* engine);

NV_API int nv_audio_is_device_ready(const NvAudioEngine* engine);
NV_API void nv_audio_set_playing(NvAudioEngine* engine, int is_playing);
NV_API int nv_audio_get_playing(const NvAudioEngine* engine);

NV_API int nv_audio_get_active_ring(const NvAudioEngine* engine);
NV_API int nv_audio_is_swap_pending(const NvAudioEngine* engine);

NV_API uint64_t nv_audio_ring_write_available(const NvAudioEngine* engine, int ring_idx);
NV_API uint64_t nv_audio_ring_read_available(const NvAudioEngine* engine, int ring_idx);
NV_API uint64_t nv_audio_ring_get_write_index(const NvAudioEngine* engine, int ring_idx);
NV_API uint64_t nv_audio_ring_get_read_index(const NvAudioEngine* engine, int ring_idx);

/* Producer-only on a retired ring (activeRing != ring_idx && pendingSwap == 0) */
NV_API int nv_audio_ring_reset_retired(NvAudioEngine* engine, int ring_idx, int64_t base_timeline_frame);

/* Producer-only: writes up to frame_count interleaved f32 frames into ring_idx */
NV_API uint64_t nv_audio_ring_write(NvAudioEngine* engine, int ring_idx, const float* interleaved_samples, uint64_t frame_count);

/* Producer-only: publishes standby swap (is_seek=0) or seek swap (is_seek=1) */
NV_API int nv_audio_publish_swap(NvAudioEngine* engine, int target_ring, int64_t switch_timeline_frame, int is_seek);

/* Master clock & telemetry */
NV_API int64_t nv_audio_get_consumed_samples(const NvAudioEngine* engine);
NV_API void nv_audio_set_paused_consumed_samples(NvAudioEngine* engine, int64_t timeline_frame);
NV_API int64_t nv_audio_get_output_latency_frames(const NvAudioEngine* engine);
NV_API void nv_audio_set_output_latency_frames(NvAudioEngine* engine, int64_t latency_frames);
NV_API uint64_t nv_audio_get_dropouts(const NvAudioEngine* engine);
NV_API uint64_t nv_audio_get_swaps_applied(const NvAudioEngine* engine);

/* Headless/test pump executing the exact pure-C audio callback into out_samples (may be NULL) */
NV_API void nv_audio_pump_frames(NvAudioEngine* engine, uint32_t frame_count, float* out_samples);

#ifdef __cplusplus
}
#endif

#endif
