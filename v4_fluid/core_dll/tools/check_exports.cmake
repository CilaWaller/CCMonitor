# tools/check_exports.cmake
# cmake -P script: compare ccm_* symbols in header vs exported symbols in DLL via objdump -p

if(NOT DEFINED HEADER OR "${HEADER}" STREQUAL "")
    message(FATAL_ERROR "HEADER not set")
endif()
if(NOT DEFINED DLL OR "${DLL}" STREQUAL "")
    message(FATAL_ERROR "DLL not set")
endif()
if(NOT DEFINED OBJDUMP OR "${OBJDUMP}" STREQUAL "")
    message(FATAL_ERROR "OBJDUMP not set")
endif()

# Read header
file(READ "${HEADER}" _hdr)

# Extract ccm_* function names from CCM_API declarations
# Match: CCM_API ... ccm_name(
string(REGEX MATCHALL "CCM_API[ \t\r\n]+[^\n;{]*[ \t*](ccm_[A-Za-z0-9_]+)[ \t]*[(]" _hdr_matches "${_hdr}")
set(_decls "")
foreach(_m IN LISTS _hdr_matches)
    string(REGEX REPLACE ".*CCM_API[ \t\r\n]+[^\n;{]*[ \t*](ccm_[A-Za-z0-9_]+)[ \t]*[(].*" "\\1" _fname "${_m}")
    list(APPEND _decls "${_fname}")
endforeach()
list(REMOVE_DUPLICATES _decls)
list(SORT _decls)

# Run objdump -p
execute_process(
    COMMAND "${OBJDUMP}" -p "${DLL}"
    RESULT_VARIABLE _odump_res
    OUTPUT_VARIABLE _odump_out
    ERROR_VARIABLE _odump_err
)
if(NOT _odump_res EQUAL 0)
    message(FATAL_ERROR "objdump failed (${_odump_res}): ${_odump_err}\n${_odump_out}")
endif()

# Extract ccm_* names from export table.
# MinGW objdump -p prints either:
#   [   0] ccm_abi_version
# or (newer/binutils): [   0] +base[   1]  0000 ccm_abi_version
# We scan the [Ordinal/Name Pointer] Table section when present.
set(_scan "${_odump_out}")
string(FIND "${_scan}" "[Ordinal/Name Pointer] Table" _npt_pos)
if(NOT _npt_pos EQUAL -1)
    string(SUBSTRING "${_scan}" ${_npt_pos} -1 _scan)
endif()
string(REGEX MATCHALL "(ccm_[A-Za-z0-9_]+)" _exp_matches "${_scan}")
set(_exports "")
foreach(_ename IN LISTS _exp_matches)
    list(APPEND _exports "${_ename}")
endforeach()
list(REMOVE_DUPLICATES _exports)
list(SORT _exports)

list(LENGTH _decls _decl_count)
list(LENGTH _exports _exp_count)

message(STATUS "Header ccm_* declarations: ${_decl_count}")
message(STATUS "DLL ccm_* exports:          ${_exp_count}")

set(_missing "")
set(_extra "")
foreach(_d IN LISTS _decls)
    if(NOT _d IN_LIST _exports)
        list(APPEND _missing "${_d}")
    endif()
endforeach()
foreach(_e IN LISTS _exports)
    if(NOT _e IN_LIST _decls)
        list(APPEND _extra "${_e}")
    endif()
endforeach()

if(_decl_count LESS 47 OR _decl_count GREATER 47)
    message(FATAL_ERROR "Expected exactly 47 ccm_* declarations in header, got ${_decl_count}")
endif()

if(_missing)
    message(FATAL_ERROR "Missing exports (declared but not exported): ${_missing}")
endif()
if(_extra)
    message(FATAL_ERROR "Extra exports (exported but not declared): ${_extra}")
endif()

message(STATUS "Export check passed: ${_decl_count} declarations == ${_exp_count} exports (all ccm_*).")
