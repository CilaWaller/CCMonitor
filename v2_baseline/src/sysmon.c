#include "sysmon.h"
#include "log.h"

#include <windows.h>
#include <pdh.h>
#include <pdhmsg.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* ---- CUDA engine utilisation via the Windows "GPU Engine" counters --------
 *
 * NVML's nvmlDeviceGetUtilizationRates().gpu is a *combined* engine figure
 * (render/3D + compute + copy), so it cannot be labelled CUDA. The engine
 * performance counters expose engtype_Cuda as its own series, which is what
 * Task Manager's CUDA column reads.
 *
 * Instance names look like
 *   pid_<p>_luid_<l>_phys_<n>_eng_<e>_engtype_Cuda
 * so the same physical engine appears once per process: utilisation is summed
 * over pid and the busiest engine is reported.
 *
 * PdhAddEnglishCounterW is used on purpose: counter names are localised, and
 * this machine runs Chinese Windows.
 */
#define CudaQuery L"\\GPU Engine(*engtype_Cuda)\\Utilization Percentage"
#define CUDA_MAX_ENGINES 32

/* ---- CUDA engine aggregation (pure) ------------------------------------ */

void sysmon_cuda_engine_key(const wchar_t *inst, wchar_t *out, size_t cap)
{
    const wchar_t *p, *e;
    size_t n;
    if (!out || cap == 0) return;
    out[0] = L'\0';
    if (!inst) return;
    /* Instance names arrive as "...\\pid_<p>_luid_..._engtype_Cuda" (or
     * wrapped as "GPU Engine(pid_<p>_...)"); anchor on the "pid_" token so
     * either shape yields the same physical-engine key. */
    p = wcsstr(inst, L"pid_");
    if (!p) p = inst;
    /* Strip the leading "pid_<digits>_" so processes of the same physical
     * engine produce the same key (B29). */
    if (wcsncmp(p, L"pid_", 4) == 0) {
        const wchar_t *q = p + 4;
        while (*q >= L'0' && *q <= L'9') ++q;
        if (*q == L'_') p = q + 1;   /* keep "luid_..._engtype_Cuda" */
    }
    /* Cut at "_engtype": only LUID / physical device / engine id identify the
     * engine; the engtype suffix and any pid are irrelevant to grouping. */
    e = wcsstr(p, L"_engtype");
    n = e ? (size_t)(e - p) : wcslen(p);
    if (n >= cap) n = cap - 1;
    memcpy(out, p, n * sizeof(wchar_t));
    out[n] = L'\0';
}

double sysmon_cuda_aggregate(const wchar_t *const *names, const double *values,
                             int count)
{
    wchar_t keys[CUDA_MAX_ENGINES][160];
    double sums[CUDA_MAX_ENGINES];
    int n = 0, i, k;
    double best = 0.0;
    bool any = false;

    if (!names || !values || count <= 0) return -1.0;
    for (i = 0; i < count; ++i) {
        wchar_t key[160];
        int slot = -1;
        double v = values[i];
        if (!names[i]) continue;
        sysmon_cuda_engine_key(names[i], key, 160);
        if (!key[0]) continue;
        for (k = 0; k < n; ++k) {
            if (wcscmp(keys[k], key) == 0) { slot = k; break; }
        }
        if (slot < 0) {
            if (n >= CUDA_MAX_ENGINES) continue;
            slot = n++;
            wcscpy(keys[slot], key);
            sums[slot] = 0.0;
        }
        sums[slot] += v;
        any = true;
    }
    if (!any) return 0.0;
    for (k = 0; k < n; ++k)
        if (sums[k] > best) best = sums[k];
    if (best < 0) best = 0;
    if (best > 100) best = 100;
    return best;
}

static struct {
    HQUERY   query;
    HCOUNTER counter;
    bool     ready;
    bool     collected;   /* a first collection only establishes the baseline */
} g_pdh;

/* Failure-log backoff for the CUDA counter: the sampler thread calls
 * pdh_open() on EVERY sample while the counter is unavailable, so a plain
 * log_line would flood ccmmon.log once per refresh tick. Log the first
 * failure (state change), then at most one line per 5 minutes; a success
 * re-arms the state change. */
static struct {
    bool     logged_once;
    DWORD    last_tick;   /* GetTickCount of the last emitted failure line */
} g_pdh_log;

#define PDH_LOG_BACKOFF_MS (5u * 60u * 1000u)

static void pdh_log_failure(const char *what, PDH_STATUS st)
{
    DWORD now = GetTickCount();
    if (!g_pdh_log.logged_once ||
        now - g_pdh_log.last_tick >= PDH_LOG_BACKOFF_MS) {
        g_pdh_log.logged_once = true;
        g_pdh_log.last_tick = now;
        log_line("sysmon: %s (%08lx)", what, (unsigned long)st);
    }
}

static bool pdh_open(void)
{
    PDH_STATUS st;
    if (g_pdh.ready) return true;
    st = PdhOpenQueryW(NULL, 0, &g_pdh.query);
    if (st != PDH_CSTATUS_VALID_DATA) {
        g_pdh.query = NULL;
        pdh_log_failure("PDH query open failed", st);
        return false;
    }
    st = PdhAddEnglishCounterW(g_pdh.query, CudaQuery, 0, &g_pdh.counter);
    if (st != PDH_CSTATUS_VALID_DATA) {
        PdhCloseQuery(g_pdh.query);
        g_pdh.query = NULL;
        pdh_log_failure("CUDA engine counter unavailable", st);
        return false;
    }
    g_pdh.ready = true;
    g_pdh_log.logged_once = false; /* state change: re-arm on next failure */
    log_line("sysmon: CUDA engine counter ok");
    return true;
}

/* Sum per-engine utilisation across processes; return the busiest engine.
 * Called from the sampler thread only, which is also where the query is
 * opened (lazily) so the handle lives with its consumer. */
static double pdh_sample(void)
{
    PDH_STATUS st;
    DWORD buf_sz = 0, item_sz = 0;
    PPDH_FMT_COUNTERVALUE_ITEM_W items = NULL;
    double best = 0.0;
    bool any = false;
    DWORD i;

    if (!g_pdh.ready && !pdh_open()) return -1.0;
    st = PdhCollectQueryData(g_pdh.query);
    /* Any collect failure means "no data this round" (-1.0), including
     * before the baseline is established: 0.0 would draw a fake idle
     * reading. sysmon.h: -1 = unavailable. */
    if (st != PDH_CSTATUS_VALID_DATA) return -1.0;
    /* Percentage counters are rate counters: the first collection only seeds
     * the baseline and yields no data. */
    if (!g_pdh.collected) { g_pdh.collected = true; return -1.0; }

    st = PdhGetFormattedCounterArrayW(g_pdh.counter, PDH_FMT_DOUBLE,
                                      &buf_sz, &item_sz, NULL);
    /* The pdhmsg.h constants widen to unsigned long; PDH_STATUS is signed. */
    if (st == (PDH_STATUS)PDH_NO_DATA) return 0.0;
    if (st != (PDH_STATUS)PDH_MORE_DATA) return -1.0;
    items = (PPDH_FMT_COUNTERVALUE_ITEM_W)malloc(buf_sz);
    if (!items) return -1.0;
    if (PdhGetFormattedCounterArrayW(g_pdh.counter, PDH_FMT_DOUBLE, &buf_sz,
                                    &item_sz, items) != PDH_CSTATUS_VALID_DATA) {
        free(items);
        return -1.0;
    }
    {
        /* Collect valid per-instance readings, then aggregate by physical
         * engine (pid stripped) with the pure helper so multi-process CUDA
         * usage is summed rather than reported as the single busiest process.
         * Named items are capped at the helper's engine capacity. */
        const wchar_t *names[CUDA_MAX_ENGINES];
        double vals[CUDA_MAX_ENGINES];
        int m = 0;
        for (i = 0; i < item_sz; ++i) {
            if (items[i].FmtValue.CStatus != PDH_CSTATUS_VALID_DATA &&
                items[i].FmtValue.CStatus != PDH_CSTATUS_NEW_DATA)
                continue;
            if (m >= CUDA_MAX_ENGINES) break;
            names[m] = items[i].szName;
            vals[m] = items[i].FmtValue.doubleValue;
            ++m;
            any = true;
        }
        best = sysmon_cuda_aggregate(names, vals, m);
    }
    free(items);
    if (!any) return 0.0;
    return best;
}

/* ---- NVML runtime binding (VRAM only, absent without an N-card) ---------- */

typedef struct nvml_memory_st {
    unsigned long long total;
    unsigned long long free;
    unsigned long long used;
} nvml_memory_t;

typedef int (*nvmlInit_t)(void);
typedef int (*nvmlShutdown_t)(void);
typedef int (*nvmlDeviceGetCount_t)(unsigned int *);
typedef int (*nvmlDeviceGetHandleByIndex_t)(unsigned int, void **);
typedef int (*nvmlDeviceGetMemoryInfo_t)(void *, nvml_memory_t *);

static struct {
    HMODULE dll;
    nvmlInit_t init;
    nvmlShutdown_t shutdown;
    nvmlDeviceGetCount_t get_count;
    nvmlDeviceGetHandleByIndex_t get_handle;
    nvmlDeviceGetMemoryInfo_t get_mem;
    void *handles[8];
    unsigned int count;
    bool available;
} g_nvml;

static void nvml_probe(void)
{
    HMODULE dll = LoadLibraryW(L"nvml.dll");
    if (!dll) {
        log_line("sysmon: nvml.dll not found (no NVIDIA GPU metrics)");
        return;
    }
    g_nvml.dll = dll;
    g_nvml.init = (nvmlInit_t)GetProcAddress(dll, "nvmlInit_v2");
    if (!g_nvml.init)
        g_nvml.init = (nvmlInit_t)GetProcAddress(dll, "nvmlInit");
    g_nvml.shutdown = (nvmlShutdown_t)GetProcAddress(dll, "nvmlShutdown");
    g_nvml.get_count = (nvmlDeviceGetCount_t)
        GetProcAddress(dll, "nvmlDeviceGetCount_v2");
    if (!g_nvml.get_count)
        g_nvml.get_count = (nvmlDeviceGetCount_t)
            GetProcAddress(dll, "nvmlDeviceGetCount");
    g_nvml.get_handle = (nvmlDeviceGetHandleByIndex_t)
        GetProcAddress(dll, "nvmlDeviceGetHandleByIndex_v2");
    if (!g_nvml.get_handle)
        g_nvml.get_handle = (nvmlDeviceGetHandleByIndex_t)
            GetProcAddress(dll, "nvmlDeviceGetHandleByIndex");
    g_nvml.get_mem = (nvmlDeviceGetMemoryInfo_t)
        GetProcAddress(dll, "nvmlDeviceGetMemoryInfo");

    if (g_nvml.init && g_nvml.get_count && g_nvml.get_handle &&
        g_nvml.get_mem && g_nvml.init() == 0) {
        unsigned int count = 0;
        if (g_nvml.get_count(&count) == 0) {
            unsigned int i;
            if (count > 8) count = 8;
            /* B30: pack ONLY successful handles into a dense [0,count)
             * range. The old code stored handle i at index i but advanced
             * g_nvml.count only on success, so a failed early index left a
             * NULL slot that sampling would read (and skip a valid later
             * GPU). Sampling iterates 0..g_nvml.count-1, so keep them tight. */
            for (i = 0; i < count; ++i) {
                void *h = NULL;
                if (g_nvml.get_handle(i, &h) == 0 && h)
                    g_nvml.handles[g_nvml.count++] = h;
            }
            g_nvml.available = g_nvml.count > 0;
            log_line("sysmon: nvml ok gpus=%u", g_nvml.count);
        }
    } else {
        log_line("sysmon: nvml init/proc failed");
    }
}

void sysmon_init(void)
{
    static bool done = false;
    if (done) return;
    done = true;
    ZeroMemory(&g_nvml, sizeof(g_nvml));
    nvml_probe();
    /* The CUDA counter query opens lazily on the sampler thread (see
     * pdh_sample), which is also where it is collected. */
}

void sysmon_shutdown(void)
{
    if (g_pdh.ready) {
        PdhCloseQuery(g_pdh.query);
        g_pdh.query = NULL;
        g_pdh.ready = false;
    }
    if (g_nvml.available && g_nvml.shutdown) g_nvml.shutdown();
    if (g_nvml.dll) FreeLibrary(g_nvml.dll);
    g_nvml.dll = NULL;
    g_nvml.available = false;
}

/* ---- CPU differential (GetSystemTimes) -------------------------------- */

static ULONGLONG filetime_to_ull(const FILETIME *ft)
{
    ULARGE_INTEGER u;
    u.LowPart = ft->dwLowDateTime;
    u.HighPart = ft->dwHighDateTime;
    return u.QuadPart;
}

static bool g_cpu_baseline;
static ULONGLONG g_idle_prev, g_kernel_prev, g_user_prev;

static double sample_cpu(void)
{
    FILETIME idle, kernel, user;
    ULONGLONG i, k, u;
    ULONGLONG di, dk, du, total;
    double pct;
    if (!GetSystemTimes(&idle, &kernel, &user))
        return -1.0;
    i = filetime_to_ull(&idle);
    k = filetime_to_ull(&kernel);  /* includes idle */
    u = filetime_to_ull(&user);
    if (!g_cpu_baseline) {
        g_idle_prev = i; g_kernel_prev = k; g_user_prev = u;
        g_cpu_baseline = true;
        return -1.0; /* first call establishes baseline (psutil semantics) */
    }
    di = i - g_idle_prev;
    dk = k - g_kernel_prev;
    du = u - g_user_prev;
    total = dk + du;            /* kernel includes idle */
    g_idle_prev = i; g_kernel_prev = k; g_user_prev = u;
    if (total == 0) return -1.0;
    pct = (double)(total - di) * 100.0 / (double)total;
    if (pct < 0) pct = 0;
    if (pct > 100) pct = 100;
    return pct;
}

static double sample_mem(void)
{
    MEMORYSTATUSEX ms;
    ms.dwLength = sizeof(ms);
    if (!GlobalMemoryStatusEx(&ms)) return -1.0;
    return (double)ms.dwMemoryLoad;
}

/* VRAM only. NVML's utilization "gpu" field is deliberately NOT used: it is
 * the *combined* engine utilisation (render/3D + compute + copy), so it cannot
 * honestly be labelled CUDA. The CUDA figure comes from pdh_sample() above. */
static double sample_vram(void)
{
    unsigned int i;
    double best = -1.0;
    if (!g_nvml.available) return -1.0;
    for (i = 0; i < g_nvml.count; ++i) {
        nvml_memory_t mem;
        if (g_nvml.get_mem(g_nvml.handles[i], &mem) == 0 && mem.total > 0) {
            double pct = (double)mem.used * 100.0 / (double)mem.total;
            if (best < 0 || pct > best) best = pct;
        }
    }
    return best;
}

ccm_sys_stats sysmon_sample(void)
{
    ccm_sys_stats s;
    s.cpu = sample_cpu();
    s.mem = sample_mem();
    s.cuda = pdh_sample();
    s.vram = sample_vram();
    s.has_gpu = g_nvml.available;
    s.has_cuda = g_pdh.ready;
    return s;
}
