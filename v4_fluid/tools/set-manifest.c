/* set-manifest.c — 把 Inno Setup 产物的 RT_MANIFEST 改成 requireAdministrator。
 *
 * 为什么需要它：
 *   Inno Setup 6.7 的 SetupLdr.e32 / Setup.e32 自带清单都是 asInvoker
 *   （提权靠装载器运行时再重新拉起自己）。两个后果：
 *     1. exe 没有 UAC 盾牌，资源管理器不提示，用户感觉「安装包没请求管理员」；
 *     2. 装载器要先把自身解压到 %TEMP%\is-XXXX.tmp。普通权限下若残留属主为
 *        BUILTIN\Administrators 的 is-*.tmp 目录就会失败并报「错误 5: 拒绝访问」，
 *        进程直接退出，连提权的机会都没有。
 *   改成 requireAdministrator 后，Windows 在进程创建时就弹 UAC。
 *
 * 为什么用「等长原地替换」而不是 BeginUpdateResource：
 *   Inno 的 Setup.exe 是「PE 镜像 + 追加在文件尾的载荷」结构。
 *   EndUpdateResource 会重写整个 PE，把尾部 overlay 丢掉 —— 实测 48MB 的
 *   安装包被截成 0.8MB，直接损坏。所以这里必须在原文件字节上就地改，
 *   一个字节都不能多、不能少。
 *
 *   可行是因为 Inno 生成的清单里，level 值后面有一串填充空格：
 *       <requestedExecutionLevel level="asInvoker"            uiAccess="false"/>
 *   "asInvoker"(9) 换成 "requireAdministrator"(20) 多出 11 字节，
 *   而填充空格刚好有 12 个，吃掉 11 个仍然等长。
 *
 * 用法： set-manifest.exe <exe> [requireAdministrator|asInvoker]
 * 退出码：0 成功或已是目标值，1 失败，2 参数错误
 */
#define _WIN32_WINNT 0x0600
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define NEEDLE_ANCHOR "<requestedExecutionLevel level=\""
#define LEVEL_ADMIN   "requireAdministrator"
#define LEVEL_USER    "asInvoker"

int wmain(int argc, wchar_t **argv)
{
    const wchar_t *path;
    const char *want;
    const char *from;
    HANDLE f;
    LARGE_INTEGER size;
    char *buf;
    DWORD read = 0;
    char *p;
    size_t i, n;
    size_t pad;
    size_t from_len, want_len, extra;
    DWORD written = 0;

    if (argc < 2) {
        wprintf(L"用法: %ls <exe> [requireAdministrator|asInvoker]\n", argv[0]);
        return 2;
    }
    path = argv[1];
    want = LEVEL_ADMIN;
    if (argc >= 3 && wcscmp(argv[2], L"asInvoker") == 0) want = LEVEL_USER;
    from = (want == (const char *)LEVEL_ADMIN) ? LEVEL_USER : LEVEL_ADMIN;

    f = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, 0, NULL,
                    OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (f == INVALID_HANDLE_VALUE) {
        wprintf(L"错误: 打不开 %ls (Win32 %lu)\n", path, GetLastError());
        return 1;
    }

    if (!GetFileSizeEx(f, &size) || size.QuadPart <= 0 || size.QuadPart > (LONGLONG)256 * 1024 * 1024) {
        wprintf(L"错误: 文件大小异常\n");
        CloseHandle(f);
        return 1;
    }
    n = (size_t)size.QuadPart;

    buf = (char *)malloc(n);
    if (!buf) { CloseHandle(f); return 1; }
    if (!ReadFile(f, buf, (DWORD)n, &read, NULL) || read != n) {
        wprintf(L"错误: 读取失败\n");
        free(buf);
        CloseHandle(f);
        return 1;
    }

    /* 定位清单里的 requestedExecutionLevel，并要求后面紧跟 level="..." */
    for (i = 0; i + strlen(NEEDLE_ANCHOR) + 8 < n; ++i) {
        if (memcmp(buf + i, NEEDLE_ANCHOR, strlen(NEEDLE_ANCHOR)) != 0) continue;

        p = buf + i + strlen(NEEDLE_ANCHOR);
        if (memcmp(p, from, strlen(from)) != 0) {
            /* 命中的是另一个值（可能已经是目标值） */
            if (memcmp(p, want, strlen(want)) == 0) {
                wprintf(L"已是 %hs，无需修改\n", want);
                free(buf);
                CloseHandle(f);
                return 0;
            }
            continue;
        }

        /* from 之后紧跟一个引号，再往后是填充空格 */
        {
            size_t q = strlen(from);
            if (p[q] != '"') continue;
            pad = 0;
            while (p[q + 1 + pad] == ' ' && (i + strlen(NEEDLE_ANCHOR) + q + 1 + pad) < n) ++pad;

            from_len = strlen(from);
            want_len = strlen(want);
            extra = want_len - from_len;   /* 需要多吃掉的填充空格数 */

            if (pad < extra) {
                wprintf(L"错误: 填充空格不足（需要 %zu，实际 %zu），无法等长替换\n", extra, pad);
                free(buf);
                CloseHandle(f);
                return 1;
            }

            /* 等长就地改写。
             *
             * 原布局：  "asInvoker" + 引号 + 12 个填充空格 + uiAccess=...
             *           9          1        12
             * 新布局必须总长一致（22 字节），否则会压到后面的 uiAccess：
             *           "requireAdministrator" + 引号 + (pad-extra) 个空格
             *           20                     1       1
             * 所以不是「向右挪」，而是「吃掉多余的空格」：
             * 写新值 → 补引号 → 补剩余空格，绝不越过原 padding 区。 */
            memcpy(p, want, want_len);
            p[want_len] = '"';
            memset(p + want_len + 1, ' ', pad - extra);

            SetFilePointer(f, 0, NULL, FILE_BEGIN);
            if (!WriteFile(f, buf, (DWORD)n, &written, NULL) || written != n) {
                wprintf(L"错误: 写回失败\n");
                free(buf);
                CloseHandle(f);
                return 1;
            }
            free(buf);
            CloseHandle(f);
            wprintf(L"清单已改为 %hs（文件长度保持不变: %llu 字节）\n",
                    want, (unsigned long long)n);
            return 0;
        }
    }

    wprintf(L"清单里没找到 level=\"%hs\"，跳过\n", from);
    free(buf);
    CloseHandle(f);
    return 0;
}
