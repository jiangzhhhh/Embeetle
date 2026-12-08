import ctypes
import os
import struct
import sys


# 消息用小端序长度分帧，协议流与 LibWeb 的日志输出分开。
MAX_FRAME = 64 * 1024 * 1024
PROTOCOL_VERSION = 1
CALLBACK = ctypes.CFUNCTYPE(
    None, ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint64, ctypes.c_uint64,
    ctypes.c_void_p, ctypes.c_uint32,
)


def read_exact(pipe, length):
    result = bytearray(length)
    remaining = memoryview(result)
    while remaining:
        count = pipe.readinto(remaining)
        if not count:
            raise EOFError()
        remaining = remaining[count:]
    return result


def respond(pipe, status, payload=b""):
    if len(payload) > MAX_FRAME - 4:
        status, payload = -1, b"Embeetle response exceeds 64 MiB"
    remaining = memoryview(struct.pack("<Ii", len(payload) + 4, status) + payload)
    while remaining:
        count = pipe.write(remaining)
        if not count:
            raise EOFError()
        remaining = remaining[count:]


class Runtime:
    def __init__(self, dll, resources, expected_abi):
        if sys.platform == "win32":
            self.library = ctypes.CDLL(dll, winmode=0x00001100)
        else:
            self.library = ctypes.CDLL(dll)
        self.pages = {}
        self.next_page = 1
        self.batches = bytearray()
        self.batch_error = None
        self.callback = CALLBACK(self.collect_batch)
        self.abi = self.bind("GetAbiVersion", ctypes.c_uint32)()
        if self.abi != expected_abi:
            raise RuntimeError(f"Embeetle ABI {self.abi}, expected {expected_abi}")

        self.initialize = self.bind("Initialize", ctypes.c_int, ctypes.c_char_p, ctypes.c_uint32)
        self.create = self.bind("CreatePage", ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32,
                                ctypes.c_uint32, ctypes.c_char_p, ctypes.c_uint32, CALLBACK, ctypes.c_void_p)
        self.tick = self.bind("Tick", ctypes.c_int)
        self.snapshot = self.bind("RequestFullSnapshot", ctypes.c_int, ctypes.c_void_p)
        self.close = self.bind("ClosePage", ctypes.c_int, ctypes.c_void_p)
        self.close_all = self.bind("CloseAllPages", ctypes.c_int)
        self.css_supported = self.bind("IsCssPropertySupported", ctypes.c_int, ctypes.c_char_p, ctypes.c_uint32)
        path = resources.encode("utf-8")
        if not self.initialize(path, len(path)):
            raise RuntimeError("Embeetle_Initialize failed")

    def bind(self, name, result, *args):
        function = getattr(self.library, "Embeetle_" + name)
        function.restype = result
        function.argtypes = args
        return function

    def collect_batch(self, key, page_id, base, version, data, length):
        try:
            header = struct.pack("<IIQQI", key, page_id, base, version, length)
            if len(self.batches) + len(header) + length > MAX_FRAME - 4:
                raise RuntimeError("Embeetle delta exceeds the worker response limit")
            self.batches.extend(header)
            self.batches.extend(ctypes.string_at(data, length))
        except Exception as error:
            self.batch_error = error

    def dispatch(self, command, payload):
        if command == 1:
            page_id, width, height = struct.unpack_from("<III", payload)
            html = bytes(payload[12:])
            key = self.next_page
            page = self.create(page_id, width, height, html, len(html), self.callback, key)
            if not page:
                return 0, b""
            self.pages[key] = page
            self.next_page += 1
            return 1, struct.pack("<I", key)
        if command == 2:
            self.batches.clear()
            self.batch_error = None
            status = self.tick()
            if self.batch_error:
                raise self.batch_error
            return status, bytes(self.batches) if status else b""
        if command in (3, 4):
            key, = struct.unpack("<I", payload)
            page = self.pages[key]
            if command == 3:
                return self.snapshot(page), b""
            status = self.close(page)
            if status:
                del self.pages[key]
            return status, b""
        if command == 5:
            status = self.close_all()
            if status:
                self.pages.clear()
            return status, b""
        if command == 6:
            return self.css_supported(bytes(payload), len(payload)), b""
        raise ValueError(f"Unknown Embeetle command {command}")


def run(requests, responses, dll, resources, expected_abi):
    try:
        runtime = Runtime(dll, resources, int(expected_abi))
    except Exception as error:
        respond(responses, -1, str(error).encode("utf-8"))
        return
    respond(responses, 1, struct.pack("<II", PROTOCOL_VERSION, runtime.abi))
    try:
        while True:
            length, = struct.unpack("<I", read_exact(requests, 4))
            if not 4 <= length <= MAX_FRAME:
                raise ValueError("Invalid Embeetle request length")
            frame = read_exact(requests, length)
            command, = struct.unpack_from("<I", frame)
            try:
                status, payload = runtime.dispatch(command, frame[4:])
            except Exception as error:
                status, payload = -1, str(error).encode("utf-8")
            respond(responses, status, payload)
    except (EOFError, BrokenPipeError):
        runtime.close_all()


def main(transport, *arguments):
    if transport == "--stdio":
        with os.fdopen(os.dup(sys.stdout.fileno()), "wb", buffering=0) as responses:
            # 原生代码也可能写 stdout，加载库前把该描述符转给 stderr。
            if sys.stderr is None:
                with open(os.devnull, "wb") as fallback:
                    os.dup2(fallback.fileno(), sys.stdout.fileno())
            else:
                os.dup2(sys.stderr.fileno(), sys.stdout.fileno())
            run(sys.stdin.buffer.raw, responses, *arguments)
        return

    with open("\\\\.\\pipe\\" + transport, "r+b", buffering=0) as pipe:
        run(pipe, pipe, *arguments)


if __name__ == "__main__":
    main(*sys.argv[1:])
    # 退出进程时由系统回收 LibWeb 的全局状态和线程。
    os._exit(0)
