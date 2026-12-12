/**
 * @file log.h
 * @brief Diagnostic logging with rotation + crash minidump.
 */
#ifndef CCM_LOG_H
#define CCM_LOG_H

#include <stdarg.h>

#ifdef __cplusplus
extern "C" {
#endif

void log_init(void);
void log_line(const char *fmt, ...);
void log_close(void);

/** Install unhandled-exception filter writing a .dmp next to the log. */
void log_install_crash_handler(void);

#ifdef __cplusplus
}
#endif

#endif /* CCM_LOG_H */
