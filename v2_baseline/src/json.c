#include "json.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define CCM_JSON_INIT_TOKENS 4096u
#define CCM_JSON_MAX_TOKENS  (1u << 20)

bool json_parse(json_t *j, const char *text)
{
    jsmn_parser p;
    size_t len;
    unsigned int cap = CCM_JSON_INIT_TOKENS;
    int rc;

    j->src = text;
    j->tok = NULL;
    j->count = 0;
    if (!text) return false;
    len = strlen(text);

    for (;;) {
        jsmntok_t *tok = (jsmntok_t *)calloc(cap, sizeof(jsmntok_t));
        if (!tok) return false;
        jsmn_init(&p);
        rc = jsmn_parse(&p, text, len, tok, cap);
        if (rc >= 0) {
            j->tok = tok;
            j->count = rc;
            return true;
        }
        free(tok);
        if (rc != JSMN_ERROR_NOMEM || cap >= CCM_JSON_MAX_TOKENS)
            return false;
        cap *= 2u;
        if (cap > CCM_JSON_MAX_TOKENS) cap = CCM_JSON_MAX_TOKENS;
    }
}

void json_free(json_t *j)
{
    if (j) {
        free(j->tok);
        j->tok = NULL;
        j->count = 0;
    }
}

int json_root(const json_t *j)
{
    return j->count > 0 ? 0 : -1;
}

static bool tok_eq(const json_t *j, int tok, const char *s)
{
    int len = (int)strlen(s);
    const jsmntok_t *t = &j->tok[tok];
    return (t->end - t->start == len) &&
           strncmp(j->src + t->start, s, (size_t)len) == 0;
}

/* End index of the subtree rooted at tok: containers span until their
 * closing token (which has the largest end within the subtree). */
static int subtree_end(const json_t *j, int tok)
{
    const jsmntok_t *t = &j->tok[tok];
    int end = t->end;
    int i;
    for (i = tok + 1; i < j->count; ++i) {
        if (j->tok[i].start > end) break;
        if (j->tok[i].end > end) end = j->tok[i].end;
    }
    return end;
}

int json_obj_get(const json_t *j, int obj_tok, const char *key)
{
    const jsmntok_t *t;
    int i;
    if (obj_tok < 0 || obj_tok >= j->count) return -1;
    t = &j->tok[obj_tok];
    if (t->type != JSMN_OBJECT) return -1;
    /* Direct children: key,value,key,value... Walk in source order,
     * skipping each value subtree. */
    i = obj_tok + 1;
    while (i < j->count && j->tok[i].start < t->end) {
        int key_tok = i;
        int val_tok, val_end;
        if (j->tok[key_tok].type != JSMN_STRING) return -1;
        val_tok = key_tok + 1;
        if (val_tok >= j->count) return -1;
        if (tok_eq(j, key_tok, key))
            return val_tok;
        val_end = subtree_end(j, val_tok);
        /* Advance to first token starting at/after the value end. */
        i = val_tok + 1;
        while (i < j->count && j->tok[i].start < val_end) ++i;
    }
    return -1;
}

int json_path(const json_t *j, const char *path)
{
    int tok = json_root(j);
    const char *seg = path;
    char buf[64];
    while (tok >= 0 && *seg) {
        const char *dot = strchr(seg, '.');
        size_t len = dot ? (size_t)(dot - seg) : strlen(seg);
        if (len >= sizeof(buf)) return -1;
        memcpy(buf, seg, len);
        buf[len] = '\0';
        tok = json_obj_get(j, tok, buf);
        seg = dot ? dot + 1 : seg + len;
    }
    return tok;
}

int json_arr_len(const json_t *j, int arr_tok)
{
    if (arr_tok < 0 || arr_tok >= j->count) return 0;
    if (j->tok[arr_tok].type != JSMN_ARRAY) return 0;
    return j->tok[arr_tok].size;
}

int json_arr_at(const json_t *j, int arr_tok, int index)
{
    int i, seen = 0;
    if (arr_tok < 0 || arr_tok >= j->count) return -1;
    if (j->tok[arr_tok].type != JSMN_ARRAY) return -1;
    for (i = arr_tok + 1; i < j->count; ++i) {
        if (j->tok[i].parent != arr_tok) continue;
        if (seen == index) return i;
        seen++;
    }
    return -1;
}

char *json_unescape(const char *src, int start, int end)
{
    char *out = (char *)malloc((size_t)(end - start) + 1);
    int o = 0, i;
    if (!out) return NULL;
    for (i = start; i < end; ++i) {
        char c = src[i];
        if (c != '\\') { out[o++] = c; continue; }
        if (++i >= end) break;
        switch (src[i]) {
        case '"': out[o++] = '"'; break;
        case '\\': out[o++] = '\\'; break;
        case '/': out[o++] = '/'; break;
        case 'b': out[o++] = '\b'; break;
        case 'f': out[o++] = '\f'; break;
        case 'n': out[o++] = '\n'; break;
        case 'r': out[o++] = '\r'; break;
        case 't': out[o++] = '\t'; break;
        case 'u': {
            /* \uXXXX -> UTF-8. BMP chars encode directly; a high surrogate
             * must pair with the following \uDC00-\uDFFF (RFC 8259 allows
             * only that pair to appear escaped), producing one 4-byte
             * sequence. Lone/orphan/invalid surrogates become U+FFFD
             * instead of being silently encoded into invalid UTF-8 (or a
             * NUL, which would truncate the string). */
            if (i + 4 < end) {
                unsigned int cp = 0;
                int k;
                bool hex_ok = true;
                for (k = 1; k <= 4; ++k) {
                    char h = src[i + k];
                    unsigned int d;
                    if (h >= '0' && h <= '9') d = (unsigned)(h - '0');
                    else if (h >= 'a' && h <= 'f') d = (unsigned)(h - 'a' + 10);
                    else if (h >= 'A' && h <= 'F') d = (unsigned)(h - 'A' + 10);
                    else { hex_ok = false; break; }
                    cp = (cp << 4) | d;
                }
                if (hex_ok) {
                    i += 4;
                    if (cp >= 0xD800 && cp <= 0xDBFF && i + 6 < end &&
                        src[i + 1] == '\\' && src[i + 2] == 'u') {
                        /* Try to pair with the immediately following escape. */
                        unsigned int lo = 0;
                        bool lo_ok = true;
                        for (k = 3; k <= 6; ++k) {
                            char h = src[i + k];
                            unsigned int d;
                            if (h >= '0' && h <= '9') d = (unsigned)(h - '0');
                            else if (h >= 'a' && h <= 'f') d = (unsigned)(h - 'a' + 10);
                            else if (h >= 'A' && h <= 'F') d = (unsigned)(h - 'A' + 10);
                            else { lo_ok = false; break; }
                            lo = (lo << 4) | d;
                        }
                        if (lo_ok && lo >= 0xDC00 && lo <= 0xDFFF) {
                            cp = 0x10000 + ((cp - 0xD800) << 10) + (lo - 0xDC00);
                            i += 6; /* consume the paired escape as well */
                        } else {
                            cp = 0xFFFD;
                        }
                    } else if (cp >= 0xD800 && cp <= 0xDFFF) {
                        cp = 0xFFFD; /* lone high / orphan low surrogate */
                    }
                    if (cp < 0x80) {
                        out[o++] = (char)cp;
                    } else if (cp < 0x800) {
                        out[o++] = (char)(0xC0 | (cp >> 6));
                        out[o++] = (char)(0x80 | (cp & 0x3F));
                    } else if (cp < 0x10000) {
                        out[o++] = (char)(0xE0 | (cp >> 12));
                        out[o++] = (char)(0x80 | ((cp >> 6) & 0x3F));
                        out[o++] = (char)(0x80 | (cp & 0x3F));
                    } else {
                        out[o++] = (char)(0xF0 | (cp >> 18));
                        out[o++] = (char)(0x80 | ((cp >> 12) & 0x3F));
                        out[o++] = (char)(0x80 | ((cp >> 6) & 0x3F));
                        out[o++] = (char)(0x80 | (cp & 0x3F));
                    }
                } else {
                    out[o++] = src[i]; /* keep the 'u' literally: malformed */
                }
            }
            break;
        }
        default: out[o++] = src[i]; break;
        }
    }
    out[o] = '\0';
    return out;
}

char *json_str(const json_t *j, int tok)
{
    if (tok < 0 || tok >= j->count) return NULL;
    if (j->tok[tok].type != JSMN_STRING) return NULL;
    return json_unescape(j->src, j->tok[tok].start, j->tok[tok].end);
}

bool json_bool(const json_t *j, int tok, bool def)
{
    if (tok < 0 || tok >= j->count) return def;
    if (j->tok[tok].type != JSMN_PRIMITIVE) return def;
    if (j->src[j->tok[tok].start] == 't') return true;
    if (j->src[j->tok[tok].start] == 'f') return false;
    return def;
}

long json_int(const json_t *j, int tok, long def)
{
    char buf[32];
    int len;
    long v;
    if (tok < 0 || tok >= j->count) return def;
    if (j->tok[tok].type != JSMN_PRIMITIVE) return def;
    len = j->tok[tok].end - j->tok[tok].start;
    if (len <= 0 || len >= (int)sizeof(buf)) return def;
    memcpy(buf, j->src + j->tok[tok].start, (size_t)len);
    buf[len] = '\0';
    if (sscanf(buf, "%ld", &v) != 1) return def;
    return v;
}

double json_num(const json_t *j, int tok, double def)
{
    char buf[48];
    int len;
    double v;
    if (tok < 0 || tok >= j->count) return def;
    if (j->tok[tok].type != JSMN_PRIMITIVE) return def;
    len = j->tok[tok].end - j->tok[tok].start;
    if (len <= 0 || len >= (int)sizeof(buf)) return def;
    memcpy(buf, j->src + j->tok[tok].start, (size_t)len);
    buf[len] = '\0';
    if (sscanf(buf, "%lf", &v) != 1) return def;
    return v;
}

bool json_is_obj(const json_t *j, int tok)
{
    return tok >= 0 && tok < j->count && j->tok[tok].type == JSMN_OBJECT;
}
bool json_is_arr(const json_t *j, int tok)
{
    return tok >= 0 && tok < j->count && j->tok[tok].type == JSMN_ARRAY;
}
bool json_is_str(const json_t *j, int tok)
{
    return tok >= 0 && tok < j->count && j->tok[tok].type == JSMN_STRING;
}

/* ---- strict validation -------------------------------------------------
 *
 * jsmn is a tokenizer, not a validator: it accepts `{"a":b}` (unquoted value),
 * `{"a":1,}` (trailing comma) and similar deviations. So json_parse() returning
 * true is NOT proof that a document is legal JSON. Anything the proxy hands to
 * a client as `arguments` must survive the *client's* parser, and a rejected
 * tool call costs the whole turn -- which is exactly how a trailing comma in a
 * model's reply became an "unusable tool-call JSON" failure.
 *
 * Recursive descent rather than a token walk: the grammar is tiny, and a depth
 * limit keeps hostile nesting from exhausting the stack. */

#define CCM_JSON_MAX_DEPTH 512

typedef struct {
    const char *p;
    int depth;
} jstrict_t;

static void js_ws(jstrict_t *s)
{
    while (*s->p == ' ' || *s->p == '\t' || *s->p == '\r' || *s->p == '\n')
        ++s->p;
}

static bool js_value(jstrict_t *s);

static bool js_hex4(const char *p)
{
    int i;
    for (i = 0; i < 4; ++i) {
        char c = p[i];
        if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') ||
              (c >= 'A' && c <= 'F')))
            return false;
    }
    return true;
}

static bool js_string(jstrict_t *s)
{
    if (*s->p != '"') return false;
    ++s->p;
    for (;;) {
        unsigned char c = (unsigned char)*s->p;
        if (c == '"') { ++s->p; return true; }
        /* Raw control characters must be escaped; NUL means unterminated. */
        if (c < 0x20) return false;
        if (c == '\\') {
            ++s->p;
            switch (*s->p) {
            case '"': case '\\': case '/': case 'b':
            case 'f': case 'n': case 'r': case 't':
                ++s->p;
                break;
            case 'u':
                if (!js_hex4(s->p + 1)) return false;
                s->p += 5;
                break;
            default:
                return false;
            }
            continue;
        }
        ++s->p;
    }
}

static bool js_number(jstrict_t *s)
{
    /* -?int frac? exp? -- no leading '+', no leading zeros. */
    if (*s->p == '-') ++s->p;
    if (*s->p == '0') {
        ++s->p;
    } else if (*s->p >= '1' && *s->p <= '9') {
        while (*s->p >= '0' && *s->p <= '9') ++s->p;
    } else {
        return false;
    }
    if (*s->p == '.') {
        ++s->p;
        if (!(*s->p >= '0' && *s->p <= '9')) return false;
        while (*s->p >= '0' && *s->p <= '9') ++s->p;
    }
    if (*s->p == 'e' || *s->p == 'E') {
        ++s->p;
        if (*s->p == '+' || *s->p == '-') ++s->p;
        if (!(*s->p >= '0' && *s->p <= '9')) return false;
        while (*s->p >= '0' && *s->p <= '9') ++s->p;
    }
    return true;
}

static bool js_literal(jstrict_t *s, const char *lit)
{
    int i;
    for (i = 0; lit[i]; ++i) {
        if (s->p[i] != lit[i]) return false;
    }
    s->p += i;
    return true;
}

static bool js_object(jstrict_t *s)
{
    ++s->p;   /* '{' */
    js_ws(s);
    if (*s->p == '}') { ++s->p; return true; }
    for (;;) {
        js_ws(s);
        if (!js_string(s)) return false;
        js_ws(s);
        if (*s->p != ':') return false;
        ++s->p;
        js_ws(s);
        if (!js_value(s)) return false;
        js_ws(s);
        if (*s->p == ',') { ++s->p; continue; }
        if (*s->p == '}') { ++s->p; return true; }
        return false;              /* a trailing comma lands here */
    }
}

static bool js_array(jstrict_t *s)
{
    ++s->p;   /* '[' */
    js_ws(s);
    if (*s->p == ']') { ++s->p; return true; }
    for (;;) {
        js_ws(s);
        if (!js_value(s)) return false;
        js_ws(s);
        if (*s->p == ',') { ++s->p; continue; }
        if (*s->p == ']') { ++s->p; return true; }
        return false;              /* a trailing comma lands here */
    }
}

static bool js_value(jstrict_t *s)
{
    unsigned char c;
    js_ws(s);
    c = (unsigned char)*s->p;
    if (c == '{' || c == '[') {
        bool ok;
        if (++s->depth > CCM_JSON_MAX_DEPTH) return false;
        ok = (c == '{') ? js_object(s) : js_array(s);
        --s->depth;
        return ok;
    }
    if (c == '"') return js_string(s);
    if (c == '-' || (c >= '0' && c <= '9')) return js_number(s);
    if (c == 't') return js_literal(s, "true");
    if (c == 'f') return js_literal(s, "false");
    if (c == 'n') return js_literal(s, "null");
    return false;
}

bool json_valid_strict(const char *text)
{
    jstrict_t s;
    if (!text) return false;
    s.p = text;
    s.depth = 0;
    if (!js_value(&s)) return false;
    js_ws(&s);
    return s.p[0] == '\0';         /* trailing garbage is invalid */
}
