/*
 * Minimal JSMN-compatible JSON tokenizer (MIT).
 * Subset of Serge Zaitsev's jsmn (https://github.com/zserge/jsmn):
 * jsmn_init / jsmn_parse producing OBJECT/ARRAY/STRING/PRIMITIVE tokens
 * with start/end offsets (into the source), size = direct child count
 * (for objects: key+value pairs counted individually), parent index.
 */
#ifndef JSMN_H
#define JSMN_H

#include <stddef.h>

#if defined(__GNUC__)
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wunused-function"
#endif

typedef enum {
    JSMN_UNDEFINED = 0,
    JSMN_OBJECT = 1,
    JSMN_ARRAY = 2,
    JSMN_STRING = 3,
    JSMN_PRIMITIVE = 4
} jsmntype_t;

enum jsmnerr {
    JSMN_ERROR_NOMEM = -1,
    JSMN_ERROR_INVAL = -2,
    JSMN_ERROR_PART = -3
};

typedef struct {
    jsmntype_t type;
    int start;
    int end;
    int size;
    int parent;
} jsmntok_t;

typedef struct {
    size_t pos;
    unsigned int toknext;
    int toksuper;
} jsmn_parser;

#ifndef JSMN_MAX_DEPTH
#define JSMN_MAX_DEPTH 64
#endif

static void jsmn_init(jsmn_parser *parser)
{
    parser->pos = 0;
    parser->toknext = 0;
    parser->toksuper = -1;
}

/* Allocate a token. `count_in_parent` true means this token is a direct
 * child (key/value/element) and must bump the parent's size. A container
 * opening itself passes false so it never counts into its own size. */
static int jsmn_alloc(jsmn_parser *p, jsmntok_t *t, unsigned int n,
                      jsmntype_t type, size_t start, int parent,
                      int count_in_parent)
{
    int idx;
    if (p->toknext >= n) return JSMN_ERROR_NOMEM;
    idx = (int)p->toknext++;
    t[idx].type = type;
    t[idx].start = (int)start;
    t[idx].end = -1;
    t[idx].size = 0;
    t[idx].parent = parent;
    if (count_in_parent && parent >= 0) t[parent].size++;
    return idx;
}

static const char *skip_ws(const char *s, size_t len, size_t *pos)
{
    while (*pos < len) {
        char c = s[*pos];
        if (c != ' ' && c != '\t' && c != '\r' && c != '\n') break;
        (*pos)++;
    }
    return *pos < len ? s + *pos : NULL;
}

/* Parse one value starting at parser->pos; opens a token with given parent. */
static int jsmn_parse_value(jsmn_parser *p, const char *s, size_t len,
                            jsmntok_t *t, unsigned int n, int parent, int depth);

static int jsmn_parse_string(jsmn_parser *p, const char *s, size_t len,
                             jsmntok_t *t, unsigned int n, int parent,
                             int *out_idx)
{
    size_t start = p->pos + 1; /* skip opening quote */
    int idx;
    p->pos++;
    while (p->pos < len) {
        char c = s[p->pos];
        if (c == '\\') { p->pos += 2; continue; }
        if (c == '"') {
            idx = jsmn_alloc(p, t, n, JSMN_STRING, start, parent, 1);
            if (idx < 0) return idx;
            t[idx].end = (int)p->pos;
            p->pos++; /* consume closing quote; pos now just after value */
            if (out_idx) *out_idx = idx;
            return 0;
        }
        p->pos++;
    }
    return JSMN_ERROR_PART;
}

static int jsmn_parse_primitive(jsmn_parser *p, const char *s, size_t len,
                                jsmntok_t *t, unsigned int n, int parent)
{
    size_t start = p->pos;
    int idx;
    while (p->pos < len) {
        char c = s[p->pos];
        if (c == ',' || c == '}' || c == ']' || c == ' ' ||
            c == '\t' || c == '\r' || c == '\n')
            break;
        p->pos++;
    }
    if (p->pos == start) return JSMN_ERROR_INVAL;
    idx = jsmn_alloc(p, t, n, JSMN_PRIMITIVE, start, parent, 1);
    if (idx < 0) return idx;
    t[idx].end = (int)p->pos;
    /* pos points just past the primitive (at delimiter or one past end),
     * matching strings/containers which stop after their close char. */
    return 0;
}

static int jsmn_parse_container(jsmn_parser *p, const char *s, size_t len,
                                jsmntok_t *t, unsigned int n, int parent,
                                jsmntype_t type, char close, int depth)
{
    int idx;
    if (depth > JSMN_MAX_DEPTH) return JSMN_ERROR_INVAL;
    idx = jsmn_alloc(p, t, n, type, p->pos, parent, parent >= 0);
    if (idx < 0) return idx;
    p->pos++; /* skip open brace */
    for (;;) {
        const char *c;
        if (!skip_ws(s, len, &p->pos)) return JSMN_ERROR_PART;
        c = s + p->pos;
        if (*c == close) {
            t[idx].end = (int)p->pos + 1;
            p->pos++;
            return 0;
        }
        if (type == JSMN_OBJECT) {
            int key_idx = -1;
            int rc;
            if (*c != '"') return JSMN_ERROR_INVAL;
            /* key: pos already at opening quote; string leaves pos after
             * the closing quote. */
            rc = jsmn_parse_string(p, s, len, t, n, idx, &key_idx);
            if (rc < 0) return rc;
            skip_ws(s, len, &p->pos);
            if (p->pos >= len || s[p->pos] != ':') return JSMN_ERROR_INVAL;
            p->pos++; /* consume ':' */
            skip_ws(s, len, &p->pos);
            if (p->pos >= len) return JSMN_ERROR_PART;
            rc = jsmn_parse_value(p, s, len, t, n, idx, depth + 1);
            if (rc < 0) return rc;
        } else {
            int rc = jsmn_parse_value(p, s, len, t, n, idx, depth + 1);
            if (rc < 0) return rc;
        }
        skip_ws(s, len, &p->pos);
        if (p->pos >= len) return JSMN_ERROR_PART;
        c = s + p->pos;
        if (*c == ',') { p->pos++; continue; }
        if (*c == close) {
            t[idx].end = (int)p->pos + 1;
            p->pos++;
            return 0;
        }
        return JSMN_ERROR_INVAL;
    }
}

static int jsmn_parse_value(jsmn_parser *p, const char *s, size_t len,
                            jsmntok_t *t, unsigned int n, int parent, int depth)
{
    const char *c;
    skip_ws(s, len, &p->pos);
    if (p->pos >= len) return JSMN_ERROR_PART;
    c = s + p->pos;
    if (*c == '{')
        return jsmn_parse_container(p, s, len, t, n, parent,
                                    JSMN_OBJECT, '}', depth);
    if (*c == '[')
        return jsmn_parse_container(p, s, len, t, n, parent,
                                    JSMN_ARRAY, ']', depth);
    if (*c == '"') {
        int dummy = -1;
        return jsmn_parse_string(p, s, len, t, n, parent, &dummy);
    }
    return jsmn_parse_primitive(p, s, len, t, n, parent);
}

/* Parse JSON `js` (length len) into tokens[num_tokens]. Returns token count
 * (>=1) or a negative jsmnerr_t. */
static int jsmn_parse(jsmn_parser *parser, const char *js, size_t len,
                      jsmntok_t *tokens, unsigned int num_tokens)
{
    int rc = jsmn_parse_value(parser, js, len, tokens, num_tokens, -1, 0);
    if (rc < 0) return rc;
    skip_ws(js, len, &parser->pos);
    if (parser->pos < len) return JSMN_ERROR_INVAL; /* trailing garbage */
    return (int)parser->toknext;
}

#if defined(__GNUC__)
#pragma GCC diagnostic pop
#endif

#endif /* JSMN_H */
