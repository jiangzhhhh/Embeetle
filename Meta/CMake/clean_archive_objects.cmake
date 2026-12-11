# 清掉上一次解包留下的对象。归档成员名可能会随 Rust feature 改变。
if (NOT IS_ABSOLUTE "${archive_object_directory}" OR NOT IS_DIRECTORY "${archive_object_directory}")
    message(FATAL_ERROR "Invalid archive object directory: ${archive_object_directory}")
endif()
file(GLOB objects LIST_DIRECTORIES FALSE "${archive_object_directory}/*.o")
if (objects)
    file(REMOVE ${objects})
endif()
