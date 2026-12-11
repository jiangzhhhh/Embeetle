set(SOURCES
    Client.cpp
    RemoteLiveSource.cpp
    RemoteMediaStream.cpp
    RemotePlaybackManager.cpp
    RemoteSourceBuffer.cpp
)

compile_ipc(../../Services/MediaServer/MediaClient.ipc ../../Services/MediaServer/MediaClientEndpoint.h)
compile_ipc(../../Services/MediaServer/MediaServer.ipc ../../Services/MediaServer/MediaServerEndpoint.h)

set(GENERATED_SOURCES
    ../../Services/MediaServer/MediaClientEndpoint.h
    ../../Services/MediaServer/MediaServerEndpoint.h
)

ladybird_lib(LibMediaClient mediaclient)
target_link_libraries(LibMediaClient PRIVATE LibCore LibGfx ${LADYBIRD_WEB_PROTOCOL_TARGET} LibMedia)
if (LADYBIRD_EMBEDDED_ONLY)
    set_property(SOURCE Client.cpp RemotePlaybackManager.cpp APPEND PROPERTY COMPILE_DEFINITIONS LADYBIRD_DISABLE_MEDIA_SERVER)
endif()
