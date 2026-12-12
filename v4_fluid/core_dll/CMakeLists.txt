cmake_minimum_required(VERSION 3.16)
project(CCMCoreDLL C)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_C_EXTENSIONS OFF)

# Version: single source of truth from v2_baseline/resource/resource.h
set(CCM_V2_RESOURCE_H "${CMAKE_CURRENT_SOURCE_DIR}/../../v2_baseline/resource/resource.h")
file(STRINGS "${CCM_V2_RESOURCE_H}" CCM_VERSION_LINE
     REGEX "^#define[ \t]+CCM_VERSION[ \t]+\"[0-9]+\\.[0-9]+\\.[0-9]+")
string(REGEX MATCH "\"([0-9]+\\.[0-9]+\\.[0-9]+[^\"]*)\"" _ccm_ver_match "${CCM_VERSION_LINE}")
if(NOT _ccm_ver_match)
    message(FATAL_ERROR "Cannot parse CCM_VERSION from ${CCM_V2_RESOURCE_H}")
endif()
set(CCM_VERSION_STRING "${CMAKE_MATCH_1}")
message(STATUS "CCM_VERSION_STRING=${CCM_VERSION_STRING}")

# v2 core sources (path-referenced, not copied)
set(CCM_V2_SRC "${CMAKE_CURRENT_SOURCE_DIR}/../../v2_baseline/src")
set(CCM_CORE_SOURCES
    ${CCM_V2_SRC}/config.c
    ${CMAKE_CURRENT_BINARY_DIR}/query_plugins.c
    ${CCM_V2_SRC}/query_text.c
    ${CCM_V2_SRC}/net.c
    ${CCM_V2_SRC}/crypto.c
    ${CCM_V2_SRC}/vault.c
    ${CCM_V2_SRC}/backup.c
    ${CCM_V2_SRC}/backup_crypto.c
    ${CCM_V2_SRC}/webdav.c
    ${CCM_V2_SRC}/sysmon.c
    ${CCM_V2_SRC}/log.c
    ${CCM_V2_SRC}/json.c
    ${CCM_V2_SRC}/ccm_util.c
    ${CCM_V2_SRC}/singleinstance.c
)
file(READ "${CCM_V2_SRC}/query.c" QUERY)
string(REPLACE "inst = &g_cfg->providers[idx];" "inst = &g_cfg->providers[idx]; if (!plugin_enabled(inst->kind)) return;" QUERY "${QUERY}")
string(REPLACE "g_cache[slot].result = res;" "if (!kind || !plugin_enabled((int)(kind - provider_kinds(NULL)))) { g_inflight[slot]=false; LeaveCriticalSection(&g_lock); return 0; }\n        g_cache[slot].result = res;" QUERY "${QUERY}")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/query_plugins.c" "#include \"plugin_gate.h\"\n${QUERY}")
list(APPEND CCM_CORE_SOURCES ${CCM_V2_SRC}/providers/prov_util.c src/plugin_dispatch.c)
add_library(ccm_core SHARED
    ${CCM_CORE_SOURCES}
    src/ccm_api_core.c
    src/ccm_api_ext.c
)

# MinGW prefixes shared libraries with "lib"; the ABI/doc name is ccm_core.dll.
set_target_properties(ccm_core PROPERTIES OUTPUT_NAME "ccm_core" PREFIX "")

target_include_directories(ccm_core PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/include
    ${CMAKE_CURRENT_SOURCE_DIR}/src
    ${CMAKE_CURRENT_SOURCE_DIR}/../../v2_baseline/include
    ${CMAKE_CURRENT_SOURCE_DIR}/../../v2_baseline/src
    ${CMAKE_CURRENT_SOURCE_DIR}/../../v2_baseline/src/providers
    ${CMAKE_CURRENT_SOURCE_DIR}/../../v2_baseline/libs
    ${CMAKE_CURRENT_SOURCE_DIR}/../../v2_baseline/resource
)

target_compile_definitions(ccm_core PRIVATE
    CCM_CORE_BUILDING
    UNICODE
    _UNICODE
    WINVER=0x0A00
    _WIN32_WINNT=0x0A00
    NTDDI_VERSION=0x0A000000
    _CRT_SECURE_NO_WARNINGS
    CCM_VERSION_STRING="${CCM_VERSION_STRING}"
)

target_link_libraries(ccm_core PRIVATE
    advapi32
    crypt32
    bcrypt
    shlwapi
    shell32
    ole32
    version
    dbghelp
    winhttp
    pdh
)

if(MSVC)
    target_compile_options(ccm_core PRIVATE /W4 /WX)
else()
    # -Wno-stringop-truncation: GCC 16 flags strncpy in v2_baseline/src/query.c
    # -Wno-cast-function-type: v2_baseline/src/sysmon.c GetProcAddress casts
    #   (cannot modify v2_baseline); suppressions scoped to this target.
    target_compile_options(ccm_core PRIVATE -Wall -Wextra -Wpedantic -Werror
        -Wno-stringop-truncation -Wno-cast-function-type)
endif()

# ---- tests ----
enable_testing()

# Export table check
set(CCM_EXPORTS_CHECK_SCRIPT "${CMAKE_CURRENT_SOURCE_DIR}/tools/check_exports.cmake")
add_test(NAME ccm_core.exports
    COMMAND ${CMAKE_COMMAND}
        -DHEADER=${CMAKE_CURRENT_SOURCE_DIR}/include/ccm_api.h
        -DDLL=$<TARGET_FILE:ccm_core>
        -DOBJDUMP=${CMAKE_OBJDUMP}
        -DWORKDIR=${CMAKE_CURRENT_BINARY_DIR}
        -P ${CCM_EXPORTS_CHECK_SCRIPT}
)

# ABI smoke
add_executable(ccm_abi_smoke tests/test_abi_smoke.c)
target_include_directories(ccm_abi_smoke PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)
target_link_libraries(ccm_abi_smoke PRIVATE ccm_core)
target_compile_definitions(ccm_abi_smoke PRIVATE
    CCM_VERSION_STRING="${CCM_VERSION_STRING}"
)
if(MSVC)
    target_compile_options(ccm_abi_smoke PRIVATE /W4 /WX)
else()
    target_compile_options(ccm_abi_smoke PRIVATE -Wall -Wextra -Wpedantic -Werror)
endif()

add_test(NAME ccm_core.abi_smoke COMMAND ccm_abi_smoke)
set_tests_properties(ccm_core.abi_smoke PROPERTIES
    WORKING_DIRECTORY $<TARGET_FILE_DIR:ccm_core>
)

file(READ "${CCM_V2_SRC}/providers/registry.c" REG)
# Keep legacy field slots for ABI compatibility. Credential policy lives in the DLLs.
string(FIND "${REG}" "static bool volc_has_credentials" FIRST_RULE)
string(FIND "${REG}" "/* ---- kind table" TABLE)
if(FIRST_RULE LESS 0 OR TABLE LESS FIRST_RULE)
    message(FATAL_ERROR "Unexpected legacy provider registry")
endif()
string(SUBSTRING "${REG}" 0 ${FIRST_RULE} HELPERS)
string(SUBSTRING "${REG}" ${TABLE} -1 META)
string(REGEX REPLACE "(volc|codex|key)_has_credentials" "configured" META "${META}")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/host_registry.inc" "${HELPERS}\n${META}")
target_include_directories(ccm_core PRIVATE "${CMAKE_CURRENT_BINARY_DIR}")
string(REGEX REPLACE "query_(volcengine|opencode|codex|deepseek)," "NULL," REG "${REG}")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/plugin_util.c" "${REG}")
# Check again at the transport boundary (oauth retries and proxy probes included).
file(READ "${CCM_V2_SRC}/net.c" NET)
string(REPLACE "BOOL ok = WinHttpSendRequest(" "BOOL ok = plugin_enabled(plugin_kind()) && WinHttpSendRequest(" NET "${NET}")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/provider_net.c" "#include \"plugin_gate.h\"\nextern int plugin_kind(void);\n${NET}")
add_library(provider_support OBJECT ${CMAKE_CURRENT_BINARY_DIR}/plugin_util.c
    ${CCM_V2_SRC}/providers/prov_util.c ${CMAKE_CURRENT_BINARY_DIR}/provider_net.c ${CCM_V2_SRC}/json.c
    ${CCM_V2_SRC}/crypto.c ${CCM_V2_SRC}/log.c ${CCM_V2_SRC}/ccm_util.c)
foreach(target provider_support volcengine opencode codex deepseek)
    if(NOT target STREQUAL "provider_support")
        file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/${target}_plugin.c" "#include \"plugin_gate.h\"\n#include \"providers/${target}.c\"\nint plugin_kind(void){return provider_kind_by_slug(\"${target}\");}\n__declspec(dllexport) int ccm_configured_v1(const ccm_provider_cfg *p){return p->kind==plugin_kind() && provider_kind(p->kind)->has_credentials(p);}\n__declspec(dllexport) ccm_result ccm_query_v1(const ccm_provider_cfg *cfg,const char *proxy){return query_${target}(cfg,proxy);}\n")
        add_library(${target} MODULE "${CMAKE_CURRENT_BINARY_DIR}/${target}_plugin.c" $<TARGET_OBJECTS:provider_support>)
        if(target STREQUAL "volcengine")
            target_sources(volcengine PRIVATE ${CCM_V2_SRC}/v4sign.c)
        endif()
        set_target_properties(${target} PROPERTIES PREFIX "" OUTPUT_NAME "provider" LIBRARY_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/Plugins/providers/${target}")
        target_link_libraries(${target} PRIVATE advapi32 crypt32 bcrypt shlwapi shell32 ole32 version dbghelp winhttp pdh)
    endif()
    target_include_directories(${target} PRIVATE $<TARGET_PROPERTY:ccm_core,INCLUDE_DIRECTORIES>)
    target_compile_definitions(${target} PRIVATE CCM_VERSION_STRING="${CCM_VERSION_STRING}" UNICODE _UNICODE WINVER=0x0A00 _WIN32_WINNT=0x0A00 _CRT_SECURE_NO_WARNINGS)
endforeach()
