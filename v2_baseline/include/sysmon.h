/**
 * @file sysmon.h
 * @brief System status sampler.
 *
 *   CPU   GetSystemTimes differential
 *   RAM   GlobalMemoryStatusEx
 *   CUDA  PDH "\GPU Engine(*engtype_Cuda)\Utilization Percentage"
 *   VRAM  nvml.dll loaded at runtime (silently absent without an N-card)
 *
 * CUDA deliberately comes from the Windows "GPU Engine" performance counters
 * and NOT from NVML's nvmlDeviceGetUtilizationRates(), whose "gpu" field is a
 * *combined* engine utilisation (render/3D + compute + copy). Labelling that
 * number "CUDA" would overstate what it measures; the engine counters expose
 * engtype_Cuda as its own series, which is what Task Manager's CUDA column
 * reads.
 *
 * Usage: sysmon_init() once, then sysmon_sample() periodically (the first
 * sample establishes the baseline and reports -1 CPU, matching psutil's
 * cpu_percent(interval=None) first-call semantics).
 */
#ifndef CCM_SYSMON_H
#define CCM_SYSMON_H

#include <stdbool.h>
#include <stddef.h>

typedef struct {
    double cpu;    /* 0..100, -1 if unavailable */
    double mem;    /* 0..100 */
    double cuda;   /* 0..100 busiest CUDA engine, -1 if no CUDA engine */
    double vram;   /* 0..100, -1 if no NVIDIA GPU */
    bool   has_gpu;   /* NVML usable (VRAM known) */
    bool   has_cuda;  /* CUDA engine counter available */
} ccm_sys_stats;

/* ---- CUDA engine aggregation (pure, unit-tested) ----------------------- */

/* Build the grouping key for a PDH GPU-engine instance name, e.g.
 * "pid_1234_luid_0x1_phys_0_eng_2_engtype_Cuda" (also accepts the
 * "GPU Engine(...)" wrapper form). The "pid_<digits>_" prefix is stripped so
 * the same physical engine seen in
 * several processes collapses to one group; the key is
 * "luid_<l>_phys_<n>_eng_<e>" (up to, but excluding, "_engtype"). */
void sysmon_cuda_engine_key(const wchar_t *inst, wchar_t *out, size_t cap);

/* Aggregate per-instance utilisation readings (names[i] <-> values[i]) by
 * physical engine and return the busiest engine's summed utilisation in
 * [0,100]. -1 means no valid samples. Different pids of the SAME engine are
 * summed; different physical engines compete for the max. */
double sysmon_cuda_aggregate(const wchar_t *const *names, const double *values,
                             int count);

/* Initialize samplers (memory + NVML probe). Safe to call once. */
void sysmon_init(void);

/* Take a differential sample. CPU is -1 on the first call (baseline). */
ccm_sys_stats sysmon_sample(void);

void sysmon_shutdown(void);

#endif /* CCM_SYSMON_H */
