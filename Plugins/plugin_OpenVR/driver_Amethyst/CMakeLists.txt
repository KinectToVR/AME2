# CMakeLists.txt : Unified pure-SHM 00Amethyst OpenVR driver

set(DRIVER_TARGET_NAME driver_00Amethyst)

set(driver_HDR
    include/BodyTracker.h
    include/Hooking.h
    include/InterfaceHookInjector.h
    include/Logging.h
    include/ServerProvider.h
    include/ShmProtocol.h
    include/ShmTransport.h
)

set(driver_SRC
    src/BodyTracker.cpp
    src/Hooking.cpp
    src/InterfaceHookInjector.cpp
    src/ServerProvider.cpp
    src/ShmTransport.cpp
)

source_group(TREE "${CMAKE_CURRENT_SOURCE_DIR}/include" PREFIX "Header Files" FILES ${driver_HDR})
source_group(TREE "${CMAKE_CURRENT_SOURCE_DIR}/src" PREFIX "Source Files" FILES ${driver_SRC})

if(MSVC)
    add_compile_options(
        $<$<CONFIG:>:/MT>
        $<$<CONFIG:Debug>:/MTd>
        $<$<CONFIG:Release>:/MT>
    )
endif()

# ----------------------- OpenVR (vendor) ----------------------
set(OPENVR_ROOT "${CMAKE_CURRENT_LIST_DIR}/../vendor/openvr")
set(OPENVR_INCLUDE_DIR "${OPENVR_ROOT}/headers")

if(WIN32)
    link_directories("${OPENVR_ROOT}/lib/win64")
    link_directories("${OPENVR_ROOT}/bin/win64")
elseif(UNIX AND NOT APPLE)
    link_directories("${OPENVR_ROOT}/lib/linux64")
endif()

# ----------------------- Main Target --------------------------
add_library(${DRIVER_TARGET_NAME} SHARED ${driver_HDR} ${driver_SRC})
target_include_directories(${DRIVER_TARGET_NAME} PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/include"
    "${OPENVR_INCLUDE_DIR}"
)

set_property(TARGET ${DRIVER_TARGET_NAME} PROPERTY CXX_STANDARD 20)
set_property(TARGET ${DRIVER_TARGET_NAME} PROPERTY CXX_STANDARD_REQUIRED ON)

target_link_libraries(${DRIVER_TARGET_NAME} PRIVATE openvr_api)

if(UNIX AND NOT APPLE)
    target_link_libraries(${DRIVER_TARGET_NAME} PRIVATE dl pthread)
    set_target_properties(${DRIVER_TARGET_NAME} PROPERTIES
        BUILD_RPATH "$ORIGIN"
        INSTALL_RPATH "$ORIGIN"
    )
endif()

# ----------------------- Packaging (Pack/00Amethyst) ----------
set(PACK_ROOT "${CMAKE_CURRENT_BINARY_DIR}/Pack/00Amethyst")

if(WIN32)
    set(PACK_BIN_DIR "${PACK_ROOT}/bin/win64")
elseif(UNIX AND NOT APPLE)
    set(PACK_BIN_DIR "${PACK_ROOT}/bin/linux64")
else()
    set(PACK_BIN_DIR "${PACK_ROOT}/bin")
endif()

set(MANIFEST_SRC "${CMAKE_CURRENT_LIST_DIR}/../external/00driver_resources/driver.vrdrivermanifest")

add_custom_command(TARGET ${DRIVER_TARGET_NAME} POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E make_directory "${PACK_BIN_DIR}"
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "${MANIFEST_SRC}" "${PACK_ROOT}/driver.vrdrivermanifest"
    COMMENT "Packing unified 00Amethyst driver files to ${PACK_ROOT}"
    VERBATIM
)

if(UNIX AND NOT APPLE)
    add_custom_command(TARGET ${DRIVER_TARGET_NAME} POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_if_different
        "$<TARGET_FILE:${DRIVER_TARGET_NAME}>"
        "${PACK_BIN_DIR}/$<TARGET_FILE_BASE_NAME:${DRIVER_TARGET_NAME}>$<TARGET_FILE_SUFFIX:${DRIVER_TARGET_NAME}>"
        COMMENT "Copying driver_00Amethyst.so without lib prefix"
        VERBATIM
    )
else()
    add_custom_command(TARGET ${DRIVER_TARGET_NAME} POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_if_different "$<TARGET_FILE:${DRIVER_TARGET_NAME}>" "${PACK_BIN_DIR}"
        COMMENT "Copying driver_00Amethyst.dll"
        VERBATIM
    )
endif()
