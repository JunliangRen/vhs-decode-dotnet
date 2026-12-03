cmake_minimum_required(VERSION 3.20)
project(VHSDecodeIppNative LANGUAGES CXX)

if(NOT CMAKE_SYSTEM_NAME MATCHES "^(Linux|Darwin)$" OR
   NOT CMAKE_SYSTEM_PROCESSOR MATCHES "^(x86_64|amd64|AMD64)$" OR
   NOT CMAKE_SIZEOF_VOID_P EQUAL 8 OR
   (APPLE AND CMAKE_OSX_ARCHITECTURES AND NOT CMAKE_OSX_ARCHITECTURES STREQUAL "x86_64"))
    message(FATAL_ERROR "This build targets Linux x64 or macOS x64. Use the vcxproj for Windows.")
endif()

set(IPP_ROOT "" CACHE PATH "Root of the verified Intel IPP development package")
set(ipp_header_dir include/ipp)
if(APPLE)
    set(ipp_header_dir include)
endif()
foreach(path ${ipp_header_dir}/ippcore.h ${ipp_header_dir}/ipps.h ${ipp_header_dir}/ippvm.h
             lib/libipps.a lib/libippvm.a lib/libippcore.a)
    if(NOT EXISTS "${IPP_ROOT}/${path}")
        message(FATAL_ERROR "Missing ${IPP_ROOT}/${path}; prepare the IPP development package for this platform.")
    endif()
endforeach()

find_package(Threads REQUIRED)
add_library(vhsdecode_ipp SHARED
    src/vhsdecode_ipp_runtime.cpp
    src/vhsdecode_ipp_transforms.cpp
    src/vhsdecode_ipp_filters.cpp
    src/vhsdecode_ipp_vectors.cpp)
target_compile_features(vhsdecode_ipp PRIVATE cxx_std_20)
target_compile_definitions(vhsdecode_ipp PRIVATE VHSDECODE_IPP_EXPORTS)
target_include_directories(vhsdecode_ipp PUBLIC include)
target_include_directories(vhsdecode_ipp SYSTEM PRIVATE "${IPP_ROOT}/include")
target_compile_options(vhsdecode_ipp PRIVATE -Wall -Wextra -Wpedantic -Werror)
set_target_properties(vhsdecode_ipp PROPERTIES
    CXX_VISIBILITY_PRESET hidden
    VISIBILITY_INLINES_HIDDEN YES
    POSITION_INDEPENDENT_CODE YES
    BUILD_WITH_INSTALL_RPATH YES
    INSTALL_RPATH "")
set(ipp_archives
    "${IPP_ROOT}/lib/libipps.a"
    "${IPP_ROOT}/lib/libippvm.a"
    "${IPP_ROOT}/lib/libippcore.a")
# Use the PIC sequential archives, never lib/nonpic or the OpenMP/TBB layers.
if(APPLE)
    target_compile_definitions(vhsdecode_ipp PRIVATE VHSDECODE_IPP_MAC_LEGACY)
    target_link_libraries(vhsdecode_ipp PRIVATE ${ipp_archives} Threads::Threads)
    target_link_options(vhsdecode_ipp PRIVATE "LINKER:-exported_symbol,_vhsdecode_ipp_*")
    set_target_properties(vhsdecode_ipp PROPERTIES INSTALL_NAME_DIR "@rpath")
else()
    target_compile_options(vhsdecode_ipp PRIVATE -fno-gnu-unique)
    target_link_libraries(vhsdecode_ipp PRIVATE "-Wl,--start-group" ${ipp_archives} "-Wl,--end-group" Threads::Threads m)
    target_link_options(vhsdecode_ipp PRIVATE
        "-Wl,--no-undefined,--exclude-libs,ALL,-z,relro,-z,now"
        "-Wl,--version-script=${CMAKE_CURRENT_SOURCE_DIR}/vhsdecode_ipp.map")
    set_property(TARGET vhsdecode_ipp APPEND PROPERTY LINK_DEPENDS
        "${CMAKE_CURRENT_SOURCE_DIR}/vhsdecode_ipp.map")
endif()

install(TARGETS vhsdecode_ipp LIBRARY DESTINATION lib)

include(CTest)
if(BUILD_TESTING)
    add_executable(vhsdecode_ipp_smoke tests/smoke.cpp)
    target_compile_features(vhsdecode_ipp_smoke PRIVATE cxx_std_20)
    target_compile_options(vhsdecode_ipp_smoke PRIVATE -Wall -Wextra -Wpedantic -Werror)
    target_link_libraries(vhsdecode_ipp_smoke PRIVATE vhsdecode_ipp Threads::Threads)
    if(APPLE)
        set_target_properties(vhsdecode_ipp_smoke PROPERTIES BUILD_RPATH "@loader_path")
    else()
        set_target_properties(vhsdecode_ipp_smoke PROPERTIES BUILD_RPATH "$ORIGIN")
    endif()
    add_test(NAME ipp_native_smoke COMMAND vhsdecode_ipp_smoke)
    set_tests_properties(ipp_native_smoke PROPERTIES TIMEOUT 120)

    # Export presence is tested separately from transform execution. Generate
    # inert exports from the public header so new ABI entries cannot silently
    # turn every loader fixture into an unrelated missing-export failure.
    file(READ "${CMAKE_CURRENT_SOURCE_DIR}/include/vhsdecode_ipp.h" ABI_HEADER)
    string(REGEX MATCHALL "vhsdecode_ipp_[a-z0-9_]+[ \t\r\n]*\\(" ABI_FUNCTIONS "${ABI_HEADER}")
    set(FIXTURE_EXPORTS "")
    foreach(declaration IN LISTS ABI_FUNCTIONS)
        string(REGEX REPLACE "[ \t\r\n]*\\($" "" name "${declaration}")
        if(NOT name MATCHES "^vhsdecode_ipp_(get_abi_version|get_runtime_info|status_string)$")
            if(name STREQUAL "vhsdecode_ipp_fft32_create")
                string(APPEND FIXTURE_EXPORTS "#ifndef FIXTURE_MISSING_EXPORT\n")
            endif()
            string(APPEND FIXTURE_EXPORTS "extern \"C\" __attribute__((visibility(\"default\"))) void ${name}() {}\n")
            if(name STREQUAL "vhsdecode_ipp_fft32_create")
                string(APPEND FIXTURE_EXPORTS "#endif\n")
            endif()
        endif()
    endforeach()
    configure_file(tests/probe_fixture.cpp.in probe_fixture.cpp @ONLY)
    foreach(kind valid missing_export wrong_abi wrong_info_abi wrong_size runtime_rejected init_rejected warning)
        set(target "ipp_probe_${kind}")
        add_library(${target} SHARED "${CMAKE_CURRENT_BINARY_DIR}/probe_fixture.cpp")
        target_compile_definitions(${target} PRIVATE
            FIXTURE_ABI=$<IF:$<STREQUAL:${kind},wrong_abi>,0x00010005,0x00010004>
            FIXTURE_INFO_ABI=$<IF:$<STREQUAL:${kind},wrong_info_abi>,0x00010005,0x00010004>
            FIXTURE_SIZE=$<IF:$<STREQUAL:${kind},wrong_size>,239,240>
            FIXTURE_STATUS=$<IF:$<STREQUAL:${kind},runtime_rejected>,-10006,$<IF:$<STREQUAL:${kind},warning>,1,0>>
            FIXTURE_INIT_STATUS=$<IF:$<STREQUAL:${kind},init_rejected>,-10006,$<IF:$<STREQUAL:${kind},warning>,1,0>>
            $<$<STREQUAL:${kind},missing_export>:FIXTURE_MISSING_EXPORT>)
        set_target_properties(${target} PROPERTIES
            CXX_VISIBILITY_PRESET hidden
            LIBRARY_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/probe-fixtures")
    endforeach()
endif()
