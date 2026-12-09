cmake_minimum_required(VERSION 3.20)
project(EmbeetleInteropTests LANGUAGES CXX)

enable_testing()
find_package(Threads REQUIRED)
find_program(DOTNET_EXECUTABLE NAMES dotnet REQUIRED)

add_library(EmbeetleInteropNative SHARED NativeCallbackFixture.cpp)
target_compile_features(EmbeetleInteropNative PRIVATE cxx_std_20)
target_link_libraries(EmbeetleInteropNative PRIVATE Threads::Threads)

set(managed_config "$<IF:$<BOOL:$<CONFIG>>,$<CONFIG>,Debug>")
set(managed_output "${CMAKE_CURRENT_BINARY_DIR}/managed/${managed_config}")
add_custom_target(EmbeetleInteropManaged ALL
    COMMAND "${DOTNET_EXECUTABLE}" build
        "${CMAKE_CURRENT_SOURCE_DIR}/Managed/EmbeetleInteropTests.csproj"
        --configuration "${managed_config}"
        --output "${managed_output}"
        "-p:BaseIntermediateOutputPath=${managed_output}/obj/"
    DEPENDS EmbeetleInteropNative
    VERBATIM
)

foreach(test_case IN ITEMS MetadataAndVersionOrder CallbackCopyLifetime ThreadHandoff)
    add_test(NAME ${test_case}
        COMMAND "${DOTNET_EXECUTABLE}" "${managed_output}/EmbeetleInteropTests.dll"
            "${test_case}" "$<TARGET_FILE:EmbeetleInteropNative>"
    )
    set_tests_properties(${test_case} PROPERTIES TIMEOUT 15)
endforeach()

set(EMBEETLE_SDK_LIBRARY "" CACHE FILEPATH "Absolute path to the packaged Embeetle SDK entry library")
if (EMBEETLE_SDK_LIBRARY)
    add_test(NAME PaintOutputSmoke COMMAND "${DOTNET_EXECUTABLE}" "${managed_output}/EmbeetleInteropTests.dll"
        PaintOutputSmoke "${EMBEETLE_SDK_LIBRARY}")
    set_tests_properties(PaintOutputSmoke PROPERTIES
        WORKING_DIRECTORY "${CMAKE_CURRENT_SOURCE_DIR}/../.."
        TIMEOUT 60)
endif()
