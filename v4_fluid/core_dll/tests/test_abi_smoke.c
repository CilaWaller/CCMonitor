/*
 * ccm_core.dll ABI smoke test (S0 gate).
 *
 * Covers the parts that do not need the network or a GUI:
 *   #1-#5   version / capabilities / error / free
 *   #6-#20  create -> provider add/get/set_field/get_field(masked) -> save
 *   #22-#23 offline query start/poll/refresh/stop (no credential on enabled accounts)
 *   #36-#44 vault open -> add -> set_field -> get_field(masked) -> save -> close
 *   #51     sysmon sample
 *   #52     singleinstance acquire (result depends on other instances)
 *
 * A throw-away CCM_APPDATA keeps the developer's real %APPDATA%\CCMonitor
 * untouched. No network, no GUI.
 */
#include "ccm_api.h"

#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>

static int g_fail = 0;

#define CHECK(cond, msg) do { \
    if (!(cond)) { \
        fprintf(stderr, "FAIL: %s (%s:%d)\n", (msg), __FILE__, __LINE__); \
        g_fail++; \
    } else { \
        fprintf(stdout, "ok: %s\n", (msg)); \
    } \
} while (0)

static wchar_t g_tmp[MAX_PATH];

static int make_tmp_appdata(void)
{
    wchar_t base[MAX_PATH];
    DWORD n = GetTempPathW(MAX_PATH, base);
    if (n == 0 || n >= MAX_PATH) return 0;
    _snwprintf(g_tmp, MAX_PATH, L"%sccm_abi_smoke_%lu", base,
               (unsigned long)GetCurrentProcessId());
    g_tmp[MAX_PATH - 1] = L'\0';
    CreateDirectoryW(g_tmp, NULL);
    SetEnvironmentVariableW(L"CCM_APPDATA", g_tmp);
    _wputenv_s(L"CCM_APPDATA", g_tmp); /* v2 reads the CRT copy via _wgetenv */
    return 1;
}

static void cleanup_tmp_appdata(void)
{
    wchar_t path[MAX_PATH + 32];
    /* ccm_config_dir() appends "CCMonitor" to CCM_APPDATA. */
    _snwprintf(path, MAX_PATH, L"%s\\CCMonitor\\config.json", g_tmp);
    DeleteFileW(path);
    _snwprintf(path, MAX_PATH, L"%s\\CCMonitor\\vault.json", g_tmp);
    DeleteFileW(path);
    _snwprintf(path, MAX_PATH, L"%s\\CCMonitor", g_tmp);
    RemoveDirectoryW(path);
    RemoveDirectoryW(g_tmp);
}

int main(void)
{
    ccm_result_t rc;
    char buf[256];
    size_t out_len = 0;

    CHECK(make_tmp_appdata(), "temporary CCM_APPDATA created");

    /* #1 abi_version */
    uint32_t abi = ccm_abi_version();
    CHECK(abi == (uint32_t)CCM_ABI_VERSION, "ccm_abi_version == CCM_ABI_VERSION");

    /* #2 core_version */
    rc = ccm_core_version(buf, sizeof(buf), &out_len);
    CHECK(rc == CCM_OK && out_len > 0 && buf[0] != '\0', "ccm_core_version");
#ifdef CCM_VERSION_STRING
    CHECK(strcmp(buf, CCM_VERSION_STRING) == 0, "core_version == CCM_VERSION_STRING");
#endif

    /* #3 capabilities */
    uint64_t caps = 0;
    rc = ccm_capabilities(&caps);
    CHECK(rc == CCM_OK, "ccm_capabilities returns CCM_OK");
    CHECK((caps & CCM_CAP_CONFIG) != 0u, "capabilities has CONFIG");
    CHECK((caps & CCM_CAP_QUERY) != 0u, "capabilities has QUERY");
    CHECK((caps & CCM_CAP_SYSMON) != 0u, "capabilities has SYSMON");
    CHECK((caps & CCM_CAP_VAULT) != 0u, "capabilities has VAULT");
    CHECK((caps & CCM_CAP_BACKUP) != 0u, "capabilities has BACKUP");
    CHECK((caps & CCM_CAP_WEBDAV) != 0u, "capabilities has WEBDAV");

    /* #4 last_error_message(NULL) */
    out_len = 1234;
    rc = ccm_last_error_message(NULL, buf, sizeof(buf), &out_len);
    CHECK(rc == CCM_OK && buf[0] == '\0', "last_error_message(NULL) empty");
    CHECK(out_len == 1, "last_error_message(NULL) out_len includes NUL");

    /* #5 free */
    ccm_free(NULL);
    CHECK(1, "ccm_free(NULL) safe");

    /* #6 create */
    ccm_create_options_v1 opt;
    ccm_core_t *core = NULL;
    memset(&opt, 0, sizeof(opt));
    opt.struct_size = (uint32_t)sizeof(opt);
    opt.abi_version = (uint32_t)CCM_ABI_VERSION;
    rc = ccm_core_create(&opt, &core);
    CHECK(rc == CCM_OK && core != NULL, "ccm_core_create");
    if (!core) return 1;

    /* #12-#20 provider CRUD */
    size_t count = 99;
    rc = ccm_provider_count(core, &count);
    CHECK(rc == CCM_OK && count == 0, "provider_count == 0 on fresh config");

    char id[64];
    out_len = 0;
    rc = ccm_provider_add(core, 3 /* CCM_KIND_DEEPSEEK */, "smoke-deepseek",
                          id, sizeof(id), &out_len);
    CHECK(rc == CCM_OK && id[0] != '\0', "provider_add");
    rc = ccm_provider_count(core, &count);
    CHECK(rc == CCM_OK && count == 1, "provider_count == 1");

    size_t index = 99;
    rc = ccm_provider_find(core, id, &index);
    CHECK(rc == CCM_OK && index == 0, "provider_find");

    ccm_provider_info_v1 info;
    memset(&info, 0, sizeof(info));
    info.struct_size = (uint32_t)sizeof(info);
    rc = ccm_provider_get(core, 0, &info);
    CHECK(rc == CCM_OK && info.kind == 3 && info.id[0] != '\0', "provider_get");

    rc = ccm_provider_set_field(core, id, 3 /* CCM_F_API_KEY */, "sk-smoke");
    CHECK(rc == CCM_OK, "provider_set_field");

    out_len = 0;
    rc = ccm_provider_get_field(core, id, 3, 0, buf, sizeof(buf), &out_len);
    CHECK(rc == CCM_OK && buf[0] != '\0' && strcmp(buf, "sk-smoke") != 0,
          "provider_get_field masked");

    out_len = 0;
    rc = ccm_provider_get_field(core, id, 3, 1, buf, sizeof(buf), &out_len);
    CHECK(rc == CCM_OK && strcmp(buf, "sk-smoke") == 0, "provider_get_field revealed");

    /* #21 kind info */
    ccm_provider_kind_v1 kind;
    memset(&kind, 0, sizeof(kind));
    kind.struct_size = (uint32_t)sizeof(kind);
    rc = ccm_provider_kind_info(3, &kind);
    CHECK(rc == CCM_OK && kind.slug[0] != '\0', "provider_kind_info");

    /* Startup automatically queries enabled providers. Never send even
     * a synthetic key to a real service during this offline test. */
    rc = ccm_provider_set_enabled(core, id, 0);
    CHECK(rc == CCM_OK, "disabled fixture before query_start");
    /* #22-#29 query start/poll/stop */
    ccm_event_sink_v1 sink;
    memset(&sink, 0, sizeof(sink));
    sink.struct_size = (uint32_t)sizeof(sink);
    rc = ccm_query_start(core, sink, NULL);
    CHECK(rc == CCM_OK, "query_start");
    ccm_event_v1 ev;
    memset(&ev, 0, sizeof(ev));
    ev.struct_size = (uint32_t)sizeof(ev);
    rc = ccm_query_poll_event(core, &ev, 0);
    CHECK(rc == CCM_OK && ev.type == CCM_EVENT_NONE, "query_poll_event empty");
    ccm_provider_snapshot_v1 snapshot = {0};
    rc = ccm_query_get_snapshot(core, id, &snapshot);
    CHECK(rc == CCM_OK && strcmp(snapshot.error, "disabled") == 0, "disabled snapshot");
    rc = ccm_provider_set_field(core, id, CCM_PROVIDER_FIELD_COUNT, "bad-field");
    CHECK(rc == CCM_ERR_INVALID_ARG, "unknown field refused");
    rc = ccm_provider_set_field(core, id, CCM_PROVIDER_FIELD_API_KEY, "changed-fixture");
    CHECK(rc == CCM_OK, "provider field changed");
    rc = ccm_query_get_snapshot(core, id, &snapshot);
    CHECK(rc == CCM_OK && strcmp(snapshot.error, "disabled") != 0, "credential edit invalidates old cache");
    rc = ccm_provider_set_field(core, id, CCM_PROVIDER_FIELD_API_KEY, "sk-smoke");
    CHECK(rc == CCM_OK, "restore disabled fixture field");
    CHECK(ccm_query_refresh_one(core, "missing") == CCM_ERR_NOT_FOUND, "unknown provider refused");
    CHECK(ccm_query_refresh_one(core, id) == CCM_OK, "manual refresh dispatched");
    CHECK(ccm_provider_set_enabled(core, id, 1) == CCM_OK, "reenable provider");
    rc = ccm_query_get_snapshot(core, id, &snapshot);
    CHECK(rc == CCM_OK && snapshot.enabled && strcmp(snapshot.error, "disabled") != 0, "enable drops disabled cache");
    CHECK(ccm_provider_set_enabled(core, id, 0) == CCM_OK, "disable again before refresh");
    CHECK(ccm_core_save_config(core) == CCM_OK, "persist disabled profile");
    ccm_config_load_status_v1 load = {0};
    CHECK(ccm_core_load_config(core, &load) == CCM_OK && load.status == 0, "reload during query session");
    CHECK(ccm_query_refresh_all(core, 1) == CCM_OK, "refresh rebound profile");
    rc = ccm_query_get_snapshot(core, id, &snapshot);
    CHECK(rc == CCM_OK && !snapshot.enabled && strcmp(snapshot.error, "disabled") == 0, "reloaded profile matches");
    char offline_id[64];
    rc = ccm_provider_add(core, CCM_PROVIDER_KIND_DEEPSEEK, "offline-no-key", offline_id, sizeof(offline_id), &out_len);
    CHECK(rc == CCM_OK, "add empty-key local error fixture");
    if (rc == CCM_OK) {
        CHECK(ccm_query_refresh_one(core, offline_id) == CCM_OK, "dispatch empty-key query");
        rc = ccm_query_poll_event(core, &ev, 3000);
        CHECK(rc == CCM_OK && ev.type == CCM_EVENT_QUERY_DONE, "receive completion event");
        rc = ccm_query_get_snapshot(core, offline_id, &snapshot);
        CHECK(rc == CCM_OK && snapshot.status != 0 && snapshot.window_count == 0, "missing key is not healthy");
        CHECK(ccm_provider_remove(core, offline_id) == CCM_OK, "remove local fixture");
    }
    rc = ccm_query_stop(core);
    CHECK(rc == CCM_OK, "query_stop");

    /* #9 save */
    rc = ccm_core_save_config(core);
    CHECK(rc == CCM_OK, "core_save_config");

    /* #10 config JSON (secrets must be masked) */
    char *json = NULL;
    rc = ccm_core_get_config_json(core, &json);
    CHECK(rc == CCM_OK && json != NULL, "core_get_config_json");
    if (json) {
        CHECK(strstr(json, "sk-smoke") == NULL, "config JSON masks secrets");
        CHECK(strstr(json, "\"providers\"") != NULL, "config JSON has providers");
        ccm_free(json);
    }

    /* #36-#44 vault */
    ccm_vault_t *vault = NULL;
    rc = ccm_vault_open(core, &vault);
    CHECK(rc == CCM_OK && vault != NULL, "vault_open");
    if (vault) {
        size_t vcount = 0;
        rc = ccm_vault_count(vault, &vcount);
        CHECK(rc == CCM_OK && vcount == 0, "vault_count == 0");

        size_t vidx = 99;
        rc = ccm_vault_add(vault, 0 /* CCM_VK_API */, "smoke-entry", &vidx);
        CHECK(rc == CCM_OK && vidx == 0, "vault_add");

        rc = ccm_vault_set_field(vault, 0, 1 /* CCM_VF_KEY */, "vault-secret");
        CHECK(rc == CCM_OK, "vault_set_field");

        out_len = 0;
        rc = ccm_vault_get_field(vault, 0, 1, 0, buf, sizeof(buf), &out_len);
        CHECK(rc == CCM_OK && strcmp(buf, "vault-secret") != 0, "vault_get_field masked");

        out_len = 0;
        rc = ccm_vault_get_field(vault, 0, 1, 1, buf, sizeof(buf), &out_len);
        CHECK(rc == CCM_OK && strcmp(buf, "vault-secret") == 0, "vault_get_field revealed");

        ccm_vault_item_view_v1 item;
        memset(&item, 0, sizeof(item));
        item.struct_size = (uint32_t)sizeof(item);
        rc = ccm_vault_get_item(vault, 0, &item);
        CHECK(rc == CCM_OK && item.name[0] != '\0', "vault_get_item");

        rc = ccm_vault_save(vault);
        CHECK(rc == CCM_OK, "vault_save");
        rc = ccm_vault_close(vault);
        CHECK(rc == CCM_OK, "vault_close");
    }

    /* #45 backup parameter validation only (no network) */
    char err[160];
    rc = ccm_backup_test(NULL, err, sizeof(err));
    CHECK(rc == CCM_ERR_INVALID_ARG, "backup_test(NULL) -> INVALID_ARG");

    /* #51 sysmon */
    ccm_sysmon_sample_v1 sys;
    memset(&sys, 0, sizeof(sys));
    sys.struct_size = (uint32_t)sizeof(sys);
    rc = ccm_sysmon_sample(&sys);
    CHECK(rc == CCM_OK && sys.mem >= 0.0 && sys.mem <= 100.0, "sysmon_sample");
    CHECK(sys.cpu >= -1.0 && sys.cpu <= 100.0, "sysmon cpu range");

    /* #52 single instance: result depends on a running CCMonitor, only
     * check the call is well-formed. */
    uint8_t is_first = 0xFF, create_failed = 0xFF;
    rc = ccm_singleinstance_acquire(&is_first, &create_failed);
    CHECK(rc == CCM_OK && is_first <= 1 && create_failed <= 1,
          "singleinstance_acquire");

    /* #7 destroy */
    rc = ccm_core_destroy(core);
    CHECK(rc == CCM_OK, "ccm_core_destroy");

    cleanup_tmp_appdata();

    if (g_fail == 0) {
        fprintf(stdout, "ALL PASS\n");
        return 0;
    }
    fprintf(stderr, "%d failure(s)\n", g_fail);
    return 1;
}