import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile


def output(*args):
    return subprocess.check_output(args, text=True)


def cmake_cache(build):
    entries = {}
    for line in (build / "CMakeCache.txt").read_text(encoding="utf-8").splitlines():
        if not line.startswith(("//", "#")) and "=" in line:
            key, value = line.split("=", 1)
            entries[key.split(":", 1)[0]] = value
    return entries


def references(library):
    ids = {line.strip() for line in output("otool", "-D", library).splitlines()[1:]}
    links = {}
    for line in output("otool", "-L", library).splitlines():
        if line.startswith("\t"):
            name = line.strip().rsplit(" (compatibility version ", 1)[0]
            if name not in ids and not name.startswith(("/usr/lib/", "/System/Library/")):
                links[name] = None
    return links


def rpaths(library):
    load_command = None
    for line in output("otool", "-l", library).splitlines():
        line = line.strip()
        if line.startswith("cmd "):
            load_command = line[4:]
        if load_command == "LC_RPATH" and line.startswith("path "):
            path = line[5:].rsplit(" (offset ", 1)[0]
            yield Path(path.replace("@loader_path", str(library.parent), 1))


def resolve(name, library, search):
    if name.startswith("@loader_path/"):
        candidates = [library.parent / name[len("@loader_path/"):]]
    elif name.startswith("@rpath/"):
        relative = name[len("@rpath/"):]
        candidates = [folder / relative for folder in (*rpaths(library), *search)]
    elif Path(name).is_absolute():
        candidates = [Path(name)]
    else:
        candidates = [folder / Path(name).name for folder in search]
    for candidate in candidates:
        if candidate.is_file() and candidate.suffix == ".dylib":
            return candidate.absolute()
    raise RuntimeError(f"{library.name}: 找不到动态库 {name}")


def dependency_graph(entry, search):
    graph = {}
    pending = [entry]
    while pending:
        source = pending.pop()
        existing = graph.get(source.name)
        if existing:
            if existing[0].resolve() != source.resolve():
                raise RuntimeError(f"多个依赖使用同一文件名：{existing[0]} 和 {source}")
            continue
        dependencies = references(source)
        for name in dependencies:
            dependency = resolve(name, source, search)
            dependencies[name] = dependency.name
            pending.append(dependency)
        graph[source.name] = (source, dependencies)
    return graph


def package(entry, search, destination):
    graph = dependency_graph(entry, search)
    destination.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="sdk-", dir=destination.parent) as temp:
        staging = Path(temp)
        for filename, (source, dependencies) in graph.items():
            copy = staging / filename
            shutil.copyfile(source, copy)
            changes = ["-id", f"@loader_path/{filename}"]
            for original, dependency in dependencies.items():
                relocated = f"@loader_path/{dependency}"
                if original != relocated:
                    changes.extend(("-change", original, relocated))
            subprocess.run(["install_name_tool", *changes, copy], check=True)
            subprocess.run(["codesign", "--force", "--sign", "-", copy], check=True)
            subprocess.run(["codesign", "--verify", copy], check=True)
        # 依赖都成功重定位并签名后才发布，最后替换入口文件。
        for filename in graph:
            if filename != entry.name:
                os.replace(staging / filename, destination / filename)
        os.replace(staging / entry.name, destination / entry.name)


def main():
    if sys.platform != "darwin":
        sys.exit("请在 macOS 上构建 Embeetle dylib。")
    repository = Path(__file__).resolve().parents[2]
    build = repository / "Build" / "embeetle-macos"
    manifest_directory = build / "manifest"
    manifest_directory.mkdir(parents=True, exist_ok=True)

    # 使用上游锁定的依赖，只移除浏览器前端所需的 ANGLE 和 Qt。
    manifest = json.loads((repository / "vcpkg.json").read_text(encoding="utf-8"))
    manifest["dependencies"] = [
        dependency for dependency in manifest["dependencies"]
        if not (dependency if isinstance(dependency, str) else dependency["name"]).startswith(("angle", "qt"))
    ]
    (manifest_directory / "vcpkg.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    subprocess.run([
        "cmake", "--preset", "Release", "-S", repository, "-B", build, "-DCMAKE_BUILD_TYPE=Release",
        "-DEMBEETLE_BUILD_SDK=ON", "-DENABLE_GUI_TARGETS=OFF", "-DBUILD_SHARED_LIBS=ON",
        "-DBUILD_TESTING=OFF", "-DLADYBIRD_ENABLE_UPDATE_CHECK=OFF", "-DCMAKE_INSTALL_LIBDIR=lib",
        "-DCMAKE_SHARED_LINKER_FLAGS=-Wl,-headerpad_max_install_names",
        f"-DVCPKG_MANIFEST_DIR={manifest_directory}",
        f"-DVCPKG_OVERLAY_PORTS={repository / 'Meta/CMake/vcpkg/overlay-ports'}",
    ], check=True)
    subprocess.run(["cmake", "--build", build, "--target", "Embeetle"], check=True)
    cache = cmake_cache(build)
    sdk_lib = build / "lib"
    vcpkg_lib = Path(cache["VCPKG_INSTALLED_DIR"]) / cache["VCPKG_TARGET_TRIPLET"] / "lib"
    entry = sdk_lib / "libEmbeetle.dylib"
    destination = build / "sdk"
    package(entry, (sdk_lib, vcpkg_lib), destination)
    print(destination / entry.name)


if __name__ == "__main__":
    main()
