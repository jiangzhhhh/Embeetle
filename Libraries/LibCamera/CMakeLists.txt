set(SOURCES
    CaptureStream.cpp
    ClientConnection.cpp
    DeviceInfo.cpp
    Devices.cpp
)

set(GENERATED_SOURCES
    CameraClientEndpoint.h
    CameraServerEndpoint.h
    ../../Services/CameraServer/CameraServerControlClientEndpoint.h
    ../../Services/CameraServer/CameraServerControlEndpoint.h
)

compile_ipc(CameraClient.ipc CameraClientEndpoint.h)
compile_ipc(CameraServer.ipc CameraServerEndpoint.h)
compile_ipc(../../Services/CameraServer/CameraServerControl.ipc ../../Services/CameraServer/CameraServerControlEndpoint.h)
compile_ipc(../../Services/CameraServer/CameraServerControlClient.ipc ../../Services/CameraServer/CameraServerControlClientEndpoint.h)

if (LADYBIRD_EMBEDDED_ONLY)
    # 嵌入宿主没有 CameraServer，保留设备枚举的空列表和捕获失败行为。
    set(SOURCES Devices.cpp CaptureUnavailable.cpp)
    set(GENERATED_SOURCES CameraClientEndpoint.h CameraServerEndpoint.h)
    ladybird_lib(LibCamera camera TYPE STATIC)
    target_compile_definitions(LibCamera PRIVATE LADYBIRD_EMBEDDED_ONLY)
    target_link_libraries(LibCamera PRIVATE LibCore)
else()
    ladybird_lib(LibCamera camera)
    target_link_libraries(LibCamera PRIVATE LibCore ${LADYBIRD_WEB_PROTOCOL_TARGET})
endif()
