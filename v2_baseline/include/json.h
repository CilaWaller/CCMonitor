/**
 * @file json.h
 * @brief jsmn wrapper: token tree with path lookup and type conversion.
 *
 * Whitelist-style accessors (no DOM mutation) matching the CCMonitor parsing
 * needs. All returned char* are malloc'd (caller frees) unless noted.
 */
#ifndef CCM_JSON_H
#define CCM_JSON_H

#include <stdbool.h>
#include <stddef.h>

#include "jsmn/jsmn.h"

typedef struct {
    const char *src;      /* NUL-terminated JSON text (not owned) */
    jsmntok_t *tok;       /* token array (owned) */
    int count;
} json_t;

/* Parse text into a json_t (makes no copy of src; src must outlive json_t).
 * Returns false on parse error. */
bool json_parse(json_t *j, const char *text);
void json_free(json_t *j);

/* Root token index (0) or -1. */
int json_root(const json_t *j);

/* Object child lookup: returns token index of the VALUE for `key`, or -1. */
int json_obj_get(const json_t *j, int obj_tok, const char *key);

/* Dot-path lookup, e.g. "bar.bg_color". Returns token index or -1. */
int json_path(const json_t *j, const char *path);

/* Array element count for an ARRAY token. */
int json_arr_len(const json_t *j, int arr_tok);

/* Array element token index by position (0-based), or -1. */
int json_arr_at(const json_t *j, int arr_tok, int index);

/* Extract unescaped UTF-8 string value (malloc'd) or NULL. */
char *json_str(const json_t *j, int tok);

/* Typed conversions with defaults. */
bool json_bool(const json_t *j, int tok, bool def);
long json_int(const json_t *j, int tok, long def);
double json_num(const json_t *j, int tok, double def);

/* Token type checks. */
bool json_is_obj(const json_t *j, int tok);
bool json_is_arr(const json_t *j, int tok);
bool json_is_str(const json_t *j, int tok);

/* Unescape a JSON string literal slice directly (used by tests/fixtures). */
char *json_unescape(const char *src, int start, int end);

/* Strict JSON grammar check (RFC 8259). json_parse() above is jsmn-backed and
 * deliberately tolerant -- it tokenizes `{"a":b}` and `{"a":1,}` -- so it must
 * never be used to validate text handed to another parser. Use this when the
 * exact bytes matter, e.g. a tool call's `arguments` string. */
bool json_valid_strict(const char *text);

#endif /* CCM_JSON_H */
