/**
 * @file ccm_api_ext.c
 * @brief ABI adapter extension functions (#36-#50, #52). S0.1 skeleton -> S0.4 impl.
 */
#include "ccm_api_internal.h"

#include <stdlib.h>
#include <string.h>

/* ---- #36-#44: vault ---- */

CCM_API ccm_result_t ccm_vault_open(ccm_core_t *core, ccm_vault_t **out_vault) {
    if (out_vault) *out_vault = NULL;
    if (!out_vault) return CCM_ERR_INVALID_ARG;
    if (!core) return CCM_ERR_INVALID_ARG;

    ccm_vault_t *h = (ccm_vault_t *)calloc(1, sizeof(ccm_vault_t));
    if (!h) return CCM_ERR_NO_MEM;
    memset(&h->v, 0, sizeof(h->v));
    h->loaded = false;
    h->load_error = false;
    h->owner = core;

    bool migrated = false;
    ccm_vault_load_status st = CCM_VAULT_LOAD_OK;
    (void)vault_load_ex(&h->v, &migrated, &st);
    if (st == CCM_VAULT_LOAD_ERROR) {
        h->load_error = true;
        h->loaded = false;
    } else {
        h->load_error = false;
        h->loaded = true;
        /* 2026-12-09: opening the vault is also the migration point from old
         * enc: blobs to plaintext. Save immediately so the next launch does
         * not have to decrypt again. */
        if (migrated) (void)vault_save(&h->v);
    }
    *out_vault = h;
    return CCM_OK;
}

CCM_API ccm_result_t ccm_vault_close(ccm_vault_t *vault) {
    if (!vault) return CCM_ERR_INVALID_ARG;
    vault_free(&vault->v);
    free(vault);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_vault_save(ccm_vault_t *vault) {
    if (!vault) return CCM_ERR_INVALID_ARG;
    if (vault->load_error) return CCM_ERR_STATE;
    if (!vault_save(&vault->v)) return CCM_ERR_IO;
    return CCM_OK;
}

CCM_API ccm_result_t ccm_vault_count(const ccm_vault_t *vault, size_t *out_count) {
    if (out_count) *out_count = 0;
    if (!vault || !out_count) return CCM_ERR_INVALID_ARG;
    *out_count = (size_t)vault->v.count;
    return CCM_OK;
}

CCM_API ccm_result_t ccm_vault_get_item(const ccm_vault_t *vault, size_t index,
                                         ccm_vault_item_view_v1 *out_item) {
    if (!vault || !out_item) return CCM_ERR_INVALID_ARG;
    if (out_item->struct_size < sizeof(ccm_vault_item_view_v1)) return CCM_ERR_INVALID_ARG;
    if (index >= (size_t)vault->v.count) return CCM_ERR_NOT_FOUND;

    const ccm_vault_item *it = &vault->v.items[index];
    memset(out_item, 0, sizeof(ccm_vault_item_view_v1));
    out_item->struct_size = (uint32_t)sizeof(ccm_vault_item_view_v1);
    out_item->kind = it->kind;
    ccm_copy_cstr(out_item->name, sizeof(out_item->name), it->name ? it->name : "");

    int nfields = CCM_VF_COUNT;
    if (nfields > 7) nfields = 7;
    for (int i = 0; i < nfields; ++i) {
        const char *m = vault_first_masked(it, i);
        ccm_copy_cstr(out_item->masked[i], sizeof(out_item->masked[i]), m ? m : "");
    }
    return CCM_OK;
}

CCM_API ccm_result_t ccm_vault_add(ccm_vault_t *vault, int32_t kind,
                                    const char *name_utf8, size_t *out_index) {
    if (!vault) return CCM_ERR_INVALID_ARG;
    if (out_index) *out_index = (size_t)-1;
    if (kind < 0 || kind >= CCM_VK_COUNT) return CCM_ERR_INVALID_ARG;
    if (vault->load_error) return CCM_ERR_STATE;

    int idx = vault_add(&vault->v, (int)kind, name_utf8);
    if (idx < 0) {
        if (vault->v.count >= CCM_VAULT_MAX) return CCM_ERR_NO_MEM;
        return CCM_ERR_STATE;
    }
    if (out_index) *out_index = (size_t)idx;
    return CCM_OK;
}

CCM_API ccm_result_t ccm_vault_set_field(ccm_vault_t *vault, size_t index,
                                         int32_t field, const char *plain_utf8) {
    if (!vault) return CCM_ERR_INVALID_ARG;
    if (vault->load_error) return CCM_ERR_STATE;
    if (field < 0) {
        /* treat negative as name field */
        if (index >= (size_t)vault->v.count) return CCM_ERR_NOT_FOUND;
        if (!vault_set_name(&vault->v, (int)index, plain_utf8)) return CCM_ERR_STATE;
        return CCM_OK;
    }
    if (field >= CCM_VF_COUNT) return CCM_ERR_INVALID_ARG;
    if (index >= (size_t)vault->v.count) return CCM_ERR_NOT_FOUND;

    if (!vault_set(&vault->v, (int)index, (int)field, plain_utf8)) {
        return CCM_ERR_STATE;
    }
    return CCM_OK;
}

CCM_API ccm_result_t ccm_vault_get_field(ccm_vault_t *vault, size_t index,
                                         int32_t field, uint8_t reveal_secret,
                                         char *buf, size_t cap, size_t *out_len) {
    if (out_len) *out_len = 0;
    if (buf && cap) buf[0] = '\0';
    if (!vault || !buf) return CCM_ERR_INVALID_ARG;
    if (index >= (size_t)vault->v.count) return CCM_ERR_NOT_FOUND;

    const ccm_vault_item *it = &vault->v.items[index];
    if (field < 0) {
        /* name */
        return ccm_copy_out_buf(it->name ? it->name : "", buf, cap, out_len);
    }
    if (field >= CCM_VF_COUNT) return CCM_ERR_INVALID_ARG;

    if (reveal_secret == 0) {
        const char *m = vault_first_masked(it, (int)field);
        return ccm_copy_out_buf(m ? m : "", buf, cap, out_len);
    } else {
        bool ok = true;
        char *plain = vault_plain_checked(it, (int)field, &ok);
        if (!ok) {
            if (plain) free(plain);
            return CCM_ERR_CRYPTO;
        }
        if (!plain) {
            return ccm_copy_out_buf("", buf, cap, out_len);
        }
        ccm_result_t r = ccm_copy_out_buf(plain, buf, cap, out_len);
        free(plain);
        return r;
    }
}

CCM_API ccm_result_t ccm_vault_remove(ccm_vault_t *vault, size_t index) {
    if (!vault) return CCM_ERR_INVALID_ARG;
    if (index >= (size_t)vault->v.count) return CCM_ERR_INVALID_ARG;
    vault_remove(&vault->v, (int)index);
    return CCM_OK;
}

/* ---- #45-#50: backup/webdav ---- */

static void ccm_backup_cfg_v1_to_v2(const ccm_backup_cfg_v1 *src, ccm_backup_cfg *dst) {
    memset(dst, 0, sizeof(*dst));
    if (!src) return;
    dst->enabled = src->enabled ? true : false;
    dst->daily_snapshot = src->daily_snapshot ? true : false;
    dst->keep_days = src->keep_days;
    dst->auto_interval = src->auto_interval;
    dst->last_run = src->last_run;
    dst->last_try = src->last_try;
    dst->url = (char *)src->url;
    dst->save_path = (char *)src->save_path;
    dst->user = (char *)src->user;
    dst->pass = (char *)src->pass;
    dst->passphrase = (char *)src->passphrase;
}

CCM_API ccm_result_t ccm_backup_test(const ccm_backup_cfg_v1 *cfg,
                                     char *err, size_t err_cap) {
    if (err && err_cap) err[0] = '\0';
    if (!cfg) {
        if (err && err_cap) ccm_copy_cstr(err, err_cap, "no config");
        return CCM_ERR_INVALID_ARG;
    }
    ccm_backup_cfg bc;
    ccm_backup_cfg_v1_to_v2(cfg, &bc);
    char lerr[256];
    lerr[0] = '\0';
    char *eff = backup_effective_url(&bc, lerr, sizeof(lerr));
    if (!eff) {
        if (err && err_cap) ccm_copy_cstr(err, err_cap, lerr[0] ? lerr : "bad url");
        return CCM_ERR_NETWORK;
    }
    char terr[256];
    terr[0] = '\0';
    bool ok = webdav_test(eff, bc.user, bc.pass, terr, sizeof(terr));
    free(eff);
    if (!ok) {
        if (err && err_cap) ccm_copy_cstr(err, err_cap, terr[0] ? terr : "test failed");
        return CCM_ERR_NETWORK;
    }
    return CCM_OK;
}

CCM_API ccm_result_t ccm_backup_run(const ccm_backup_cfg_v1 *cfg,
                                    char *err, size_t err_cap) {
    if (err && err_cap) err[0] = '\0';
    if (!cfg) {
        if (err && err_cap) ccm_copy_cstr(err, err_cap, "no config");
        return CCM_ERR_INVALID_ARG;
    }
    ccm_backup_cfg bc;
    ccm_backup_cfg_v1_to_v2(cfg, &bc);
    char lerr[256];
    lerr[0] = '\0';
    bool ok = backup_run(&bc, lerr, sizeof(lerr));
    if (!ok) {
        if (err && err_cap) ccm_copy_cstr(err, err_cap, lerr[0] ? lerr : "backup failed");
        return CCM_ERR_IO;
    }
    return CCM_OK;
}

CCM_API ccm_result_t ccm_backup_list_snapshots(const ccm_backup_cfg_v1 *cfg,
                                               ccm_snapshot_v1 *out, size_t cap,
                                               size_t *out_count,
                                               char *err, size_t err_cap) {
    if (out_count) *out_count = 0;
    if (err && err_cap) err[0] = '\0';
    if (!cfg) {
        if (err && err_cap) ccm_copy_cstr(err, err_cap, "no config");
        return CCM_ERR_INVALID_ARG;
    }
    ccm_backup_cfg bc;
    ccm_backup_cfg_v1_to_v2(cfg, &bc);
    ccm_snapshot *arr = NULL;
    int n = 0;
    char lerr[256];
    lerr[0] = '\0';
    if (!backup_list_snapshots(&bc, &arr, &n, lerr, sizeof(lerr))) {
        if (err && err_cap) ccm_copy_cstr(err, err_cap, lerr[0] ? lerr : "list failed");
        return CCM_ERR_NETWORK;
    }
    if (out_count) *out_count = (size_t)n;
    if ((size_t)n > cap) {
        backup_snapshots_free(arr);
        if (err && err_cap) ccm_copy_cstr(err, err_cap, "buffer too small");
        return CCM_ERR_BUFFER_TOO_SMALL;
    }
    for (int i = 0; i < n; ++i) {
        memset(&out[i], 0, sizeof(ccm_snapshot_v1));
        ccm_copy_cstr(out[i].name, sizeof(out[i].name), arr[i].name);
        out[i].size = (int64_t)arr[i].size;
        out[i].mtime = (int64_t)arr[i].date;
    }
    backup_snapshots_free(arr);
    return CCM_OK;
}

CCM_API ccm_result_t ccm_backup_preview_open(const ccm_backup_cfg_v1 *cfg,
                                             const char *snapshot_name_utf8,
                                             ccm_backup_preview_t **out_preview,
                                             int32_t *out_items,
                                             char *err, size_t err_cap) {
    if (out_preview) *out_preview = NULL;
    if (out_items) *out_items = 0;
    if (err && err_cap) err[0] = '\0';
    if (!cfg || !out_preview) {
        if (err && err_cap) ccm_copy_cstr(err, err_cap, "no config");
        return CCM_ERR_INVALID_ARG;
    }
    ccm_backup_cfg bc;
    ccm_backup_cfg_v1_to_v2(cfg, &bc);
    ccm_backup_preview *vp = NULL;
    int items = 0;
    char lerr[256];
    lerr[0] = '\0';
    if (!backup_preview_open(&bc, snapshot_name_utf8, &vp, &items, lerr, sizeof(lerr))) {
        if (err && err_cap) ccm_copy_cstr(err, err_cap, lerr[0] ? lerr : "preview open failed");
        return CCM_ERR_IO;
    }
    ccm_backup_preview_t *h = (ccm_backup_preview_t *)calloc(1, sizeof(ccm_backup_preview_t));
    if (!h) {
        backup_preview_free(vp);
        if (err && err_cap) ccm_copy_cstr(err, err_cap, "oom");
        return CCM_ERR_NO_MEM;
    }
    h->p = vp;
    *out_preview = h;
    if (out_items) *out_items = (int32_t)items;
    return CCM_OK;
}

CCM_API ccm_result_t ccm_backup_restore_preview(ccm_backup_preview_t *preview,
                                               uint8_t merge,
                                               char *err, size_t err_cap) {
    if (err && err_cap) err[0] = '\0';
    if (!preview || !preview->p) return CCM_ERR_INVALID_ARG;
    char lerr[256];
    lerr[0] = '\0';
    bool ok = backup_restore_preview(preview->p, merge ? true : false, lerr, sizeof(lerr));
    if (!ok) {
        if (err && err_cap) ccm_copy_cstr(err, err_cap, lerr[0] ? lerr : "restore failed");
        return CCM_ERR_IO;
    }
    return CCM_OK;
}

CCM_API ccm_result_t ccm_backup_preview_free(ccm_backup_preview_t *preview) {
    if (!preview) return CCM_ERR_INVALID_ARG;
    if (preview->p) {
        backup_preview_free(preview->p);
        preview->p = NULL;
    }
    free(preview);
    return CCM_OK;
}

/* ---- #52: singleinstance ---- */

CCM_API ccm_result_t ccm_singleinstance_acquire(uint8_t *out_is_first,
                                                uint8_t *out_create_failed) {
    if (!out_is_first || !out_create_failed) return CCM_ERR_INVALID_ARG;
    bool create_failed = false;
    bool is_first = singleinstance_acquire(&create_failed);
    *out_is_first = is_first ? 1u : 0u;
    *out_create_failed = create_failed ? 1u : 0u;
    return CCM_OK;
}
