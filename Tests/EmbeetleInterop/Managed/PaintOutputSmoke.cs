using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Net.Sockets;
using System.Text;

internal static class PaintOutputSmoke
{
    private const string Html = """
        <!doctype html><style>
        body{margin:0;min-height:720px;background:white}
        #clip{position:absolute;left:20px;top:25px;width:80px;height:40px;overflow:hidden}
        #child{width:150px;height:38px;background:rgb(0,255,0)}
        #front,#back{position:absolute;left:120px;top:25px;width:40px;height:40px}
        #front{z-index:2;background:rgb(255,0,0)} #back{z-index:1;background:rgb(0,0,255)}
        #button{position:absolute;left:30px;top:110px;width:110px;height:45px;border:0;appearance:none;background:#345686;color:white}
        #below{position:absolute;left:30px;top:410px}
        </style>
        <div id="clip"><div id="child">CLIPPED CONTENT</div></div>
        <div id="front"></div><div id="back"></div>
        <button id="button">ONE</button><div id="below">BELOW</div><script>
        document.getElementById("button").onclick=()=>document.getElementById("button").textContent="TWO";
        </script>
        """;

    private const string LayoutChangedAfterLoad = """
        <!doctype html>
        <style>html{width:320px}body{margin:0}#box{width:150px;background:red}</style>
        <div id="box">BEFORE</div>
        <script>
        addEventListener("load", () => {
            let remaining = 32;
            const interval = setInterval(() => {
                document.documentElement.style.width = (280 + --remaining) + "px";
                if (remaining === 0) {
                    clearInterval(interval);
                    document.getElementById("box").textContent = "AFTER";
                }
            }, 0);
        });
        </script>
        """;

    internal static void Run(string library)
    {
        string root = Directory.GetCurrentDirectory();
        if (!Directory.Exists(Path.Combine(root, "Base", "res")))
            throw new DirectoryNotFoundException("Run the smoke test from the Embeetle repository root.");
        string resources = Path.Combine(root, "Base", "res");
        library = Path.GetFullPath(library);
        RunOnWebThread(library, resources, VerifyWebStorage);
        RunOnWebThread(library, resources, VerifyPaint);
        RunOnWebThread(library, resources, VerifyNetwork);
        RunOnWebThread(library, resources, VerifyHostFont);
        RunOnWebThread(library, resources, runtime =>
        {
            VerifyNewWindowNavigation(runtime);
            if (runtime.SupportsFrameReceipts)
                VerifyFrameReceipts(runtime);
        });
        Console.WriteLine("PASS direct SDK shutdown and unload five times in one process");
        if (Environment.GetEnvironmentVariable("EMBEETLE_TEST_OMISSIONS") is { Length: > 0 } omissions)
            RunOnWebThread(library, resources, runtime =>
            {
                VerifyCapabilityOmissions(runtime, omissions.Split(','));
                VerifyUnitySamples(runtime, Path.Combine(root, "Adapters", "Unity", "Assets", "Resources"));
            });
    }

    private static void VerifyUnitySamples(PageRuntime runtime, string resources)
    {
        VerifyUnitySample(runtime, resources, "InteractiveSample.html", """
            document.getElementById("update").click();
            window.scrollTo(0, 250);
            setTimeout(() => report(
                document.getElementById("message").textContent === "页面已响应 1 次" &&
                document.getElementById("scroll").textContent === "滚动距离 250"), 200);
            """);
        VerifyUnitySample(runtime, resources, "DomCssSampler.html", """
            setTimeout(() => report(
                getComputedStyle(document.querySelector(".samples")).display === "grid" &&
                document.querySelector('[data-node="updated"]').textContent === "已出发" &&
                document.querySelector('[data-node="added"]').textContent === "新成员" &&
                !document.querySelector('[data-node="removed"]')), 700);
            """);
    }

    private static void VerifyUnitySample(PageRuntime runtime, string resources, string name, string assertions)
    {
        string html = File.ReadAllText(Path.Combine(resources, name));
        int insertion = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (insertion < 0)
            insertion = html.LastIndexOf("</html>", StringComparison.OrdinalIgnoreCase);
        Require(insertion >= 0, $"Missing document close in {name}");
        string observer = $$"""
            <div id="sample-test-status" style="position:fixed;left:2px;top:2px;z-index:9999;background:white;color:black">SAMPLE_WAIT</div>
            <script>
            addEventListener("load", () => {
                const report = passed => document.getElementById("sample-test-status").textContent =
                    passed ? "SAMPLE_OK" : "SAMPLE_ERROR";
                try {
                    {{assertions}}
                } catch (error) {
                    console.error(error);
                    report(false);
                }
            });
            </script>
            """;
        nint page = runtime.OpenHtml(html.Insert(insertion, observer), width: 960, height: 640);
        try
        {
            runtime.WaitFor(() => runtime.HasText("SAMPLE_OK") || runtime.HasText("SAMPLE_ERROR"));
            Require(runtime.HasText("SAMPLE_OK"), $"Unity behavior regressed in {name}");
        }
        finally
        {
            runtime.Close(page);
        }
        Console.WriteLine($"PASS Unity sample {name}");
    }

    private static void VerifyCapabilityOmissions(PageRuntime runtime, string[] omissions)
    {
        string features = System.Text.Json.JsonSerializer.Serialize(omissions);
        nint page = runtime.OpenHtml($$"""
            <!doctype html>
            <div id="result">PROFILE_WAIT</div>
            <img id="svg" width="16" height="16"
                 src="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='16' height='16'%3E%3Crect width='16' height='16' fill='green'/%3E%3C/svg%3E">
            <script>
            const result = document.getElementById("result");
            const removed = {{features}};
            const require = (condition, message) => {
                if (!condition) throw new Error(message);
            };
            addEventListener("load", () => {
                try {
                    if (removed.includes("xml")) {
                        require(typeof XPathEvaluator === "undefined" && typeof document.evaluate === "undefined", "XPath");
                        require(typeof XMLSerializer === "undefined" && typeof XMLDocument === "undefined", "XML globals");
                        require(typeof document.implementation.createDocument === "undefined", "XML document creation");
                        const parser = new DOMParser();
                        require(parser.parseFromString("<p>html</p>", "text/html").body.textContent === "html", "HTML parsing");
                        let rejected = false;
                        try { parser.parseFromString("<item/>", "application/xml"); }
                        catch (error) { rejected = error.name === "NotSupportedError"; }
                        require(rejected, "XML parsing");
                        require(document.getElementById("svg").naturalWidth === 16, "SVG image");
                    }
                    if (removed.includes("accessibility")) {
                        require(!("ariaLabel" in result) && !("role" in result), "ARIA reflection");
                        result.setAttribute("aria-label", "plain attribute");
                        require(document.querySelector("[aria-label='plain attribute']") === result, "DOM attributes");
                    }
                    if (removed.includes("printing")) {
                        require(typeof window.print === "undefined", "printing");
                        require(!("onbeforeprint" in window) && !("onafterprint" in window), "print events");
                        const style = document.createElement("style");
                        style.textContent = "@page { margin: 1cm } #result { color: black }";
                        document.head.append(style);
                        require(style.sheet.cssRules.length === 1 &&
                            style.sheet.cssRules[0].selectorText === "#result", "print-only CSS");
                    }
                    if (removed.includes("intl")) {
                        require(typeof Intl === "undefined", "Intl");
                        require(new Date(0).toISOString() === "1970-01-01T00:00:00.000Z", "Date");
                        require((1234).toLocaleString() === "1234" && (1234n).toLocaleString() === "1234", "plain numeric formatting");
                        require("abc".localeCompare("xyz") < 0 && "abc".toLocaleUpperCase() === "ABC", "plain string operations");
                        require("e\u0301".normalize() === "\u00e9", "Unicode normalization");
                    }
                    const observer = new MutationObserver(records => {
                        observer.disconnect();
                        result.textContent = records[0]?.attributeName === "data-observed" ? "PROFILE_OK" : "PROFILE_ERROR";
                    });
                    observer.observe(result, { attributes: true });
                    result.setAttribute("data-observed", "yes");
                } catch (error) {
                    result.textContent = "PROFILE_ERROR";
                    console.error(error);
                }
            });
            </script>
            """);
        try
        {
            runtime.WaitFor(() => runtime.HasText("PROFILE_OK") || runtime.HasText("PROFILE_ERROR"));
            Require(runtime.HasText("PROFILE_OK"), $"Capability check failed for: {string.Join(", ", omissions)}");
        }
        finally
        {
            runtime.Close(page);
        }
        Console.WriteLine($"PASS capability omissions: {string.Join(", ", omissions)}");
    }

    private static void VerifyFrameReceipts(PageRuntime runtime)
    {
        nint page = runtime.OpenHtml("""
            <!doctype html><button style="width:200px;height:80px" onclick="this.textContent='AFTER'">BEFORE</button>
            """);
        runtime.WaitFor(() => runtime.HasText("BEFORE"), asynchronous: true);
        ulong first = runtime.Version;
        runtime.Pointer(page, 1, 35, 35);
        runtime.Pointer(page, 2, 35, 35);
        Require(!runtime.Acknowledge(page, first + 1), "A receipt for the wrong version was accepted");
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 200)
        {
            runtime.PumpFrame();
            Thread.Sleep(10);
        }
        Require(runtime.Version == first, "An unacknowledged frame was replaced");
        Require(runtime.Acknowledge(page, first), "The actual frame version was not acknowledged");
        runtime.WaitFor(() => runtime.HasText("AFTER"), asynchronous: true);
        Require(runtime.LastBaseVersion == first, "The next delta did not use the acknowledged base");

        ulong second = runtime.Version;
        runtime.RequestSnapshot(page);
        runtime.WaitFor(() => runtime.Version > second, asynchronous: true);
        Require(runtime.LastBaseVersion == 0 && runtime.HasText("AFTER"), "Snapshot did not replace the unacknowledged delta");
        Require(runtime.Acknowledge(page, runtime.Version), "The snapshot could not be acknowledged");
        runtime.Close(page);
        Console.WriteLine("PASS asynchronous frames, receipt version checking and snapshot recovery");
    }

    private static void VerifyNewWindowNavigation(PageRuntime runtime)
    {
        nint page = runtime.OpenHtml("""
            <!doctype html><base href="/news/"><style>
            a{position:absolute;left:10px;width:180px;height:40px;line-height:40px}
            #same{top:10px}#blank{top:70px}
            </style>
            <a id="same" href="same" target="_self">SAME</a>
            <a id="blank" href="article?id=2#head" target="_BLANK">BLANK</a>
            <script>document.getElementById('blank').onclick = event => event.currentTarget.textContent = 'CLICKED';</script>
            """);
        try
        {
            runtime.WaitFor(() => runtime.HasText("BLANK"));
            runtime.Pointer(page, 1, 35, 30);
            runtime.Pointer(page, 2, 35, 30);
            string? same = null;
            runtime.WaitFor(() => (same = runtime.TakeNavigation(page)) != null);
            Require(same == "https://paint-test.invalid/news/same", $"Unexpected same-window URL: {same}");
            Require(runtime.TakeNewWindow(page) == null, "_self also requested a new window");

            runtime.Pointer(page, 1, 35, 90);
            runtime.Pointer(page, 2, 35, 90);
            runtime.WaitFor(() => runtime.HasText("CLICKED"));
            string? popup = runtime.TakeNewWindow(page);
            Require(popup == "https://paint-test.invalid/news/article?id=2#head", $"Clicked _blank link, expected new-window URL, got {popup ?? "no request"}");
            Require(runtime.TakeNewWindow(page) == null, "New-window request was delivered twice");
            Require(runtime.TakeNavigation(page) == null, "_blank changed the source window");
        }
        finally
        {
            runtime.Close(page);
        }
        Console.WriteLine("PASS _blank publishes one resolved URL to the host while _self stays on the existing navigation path");
    }

    private static void VerifyWebStorage(PageRuntime runtime)
    {
        void Check(string code, string origin = "https://storage-test.invalid/")
        {
            nint page = runtime.OpenHtml($$"""
                <!doctype html><div id="result">STORAGE_WAIT</div>
                <script>
                const output = document.getElementById("result");
                try {
                    {{code}}
                    output.textContent = "STORAGE_OK";
                } catch {
                    output.textContent = "STORAGE_ERROR";
                }
                </script>
                """, origin);
            try
            {
                runtime.WaitFor(() => runtime.HasText("STORAGE_OK") || runtime.HasText("STORAGE_ERROR"));
                Require(runtime.HasText("STORAGE_OK"), "The embedded page failed to write or read Web Storage");
            }
            finally
            {
                runtime.Close(page);
            }
        }

        Check("""
            localStorage.setItem("value", "1");
            sessionStorage.setItem("session", "1");
            if (localStorage.getItem("value") !== "1" || sessionStorage.getItem("session") !== "1")
                throw new Error();
            localStorage.setItem("keep", "2");
            for (let i = 0; i < 32; ++i) {
                localStorage.setItem("temporary", String(i));
                localStorage.removeItem("temporary");
            }
            if (localStorage.length !== 2 || localStorage.key(0) !== "value")
                throw new Error();
            """);
        Check("""
            if (localStorage.getItem("value") !== "1" || sessionStorage.getItem("session") !== null)
                throw new Error();
            localStorage.clear();
            if (localStorage.length !== 0) throw new Error();
            """, "https://storage-test.invalid/next");
        Check("""
            localStorage.setItem("value", "3");
            """);
        Check("""
            if (localStorage.getItem("value") !== null) throw new Error();
            """, "https://other-storage-test.invalid/");
        Console.WriteLine("PASS Web Storage reads, mutations, same-origin sharing and session isolation");
    }

    private static void VerifyHostFont(PageRuntime runtime)
    {
        string font = Convert.ToBase64String(File.ReadAllBytes(Path.Combine("Base", "res", "fonts", "SerenitySans-Regular.ttf")));
        nint page = runtime.OpenHtml($$"""
            <!doctype html><style>#sample{font:bold italic 20px sans-serif}</style>
            <span id="sample">MMMM</span><div id="width"></div><div id="font"></div>
            <script>
            document.getElementById("width").textContent = "HOST_WIDTH_" + Math.round(document.getElementById("sample").getBoundingClientRect().width);
            const font = Uint8Array.from(atob('{{font}}'), c => c.charCodeAt(0));
            new FontFace("FileFont", font.buffer).load().catch(() => {
                document.getElementById("font").textContent = "FONT_FILE_REJECTED";
            });
            </script>
            """);
        runtime.WaitFor(() => runtime.HasText("HOST_WIDTH_148") && runtime.HasText("FONT_FILE_REJECTED"));
        runtime.Close(page);
        Console.WriteLine("PASS host glyph advances drive browser layout and page font files are rejected");
    }

    private static void VerifyPaint(PageRuntime runtime)
    {
        nint page = runtime.OpenHtml(LayoutChangedAfterLoad);
        runtime.WaitFor(() => runtime.HasText("AFTER"), intervalMs: 5);
        Require(runtime.Widgets.Keys.All(key => key.StartsWith("paint-", StringComparison.Ordinal)), "Layout update fell back to DOM widgets");
        runtime.Close(page);

        page = runtime.OpenHtml(Html);
        runtime.WaitFor(() => runtime.HasText("ONE"));
        Require(runtime.Widgets.Keys.All(key => key.StartsWith("paint-", StringComparison.Ordinal)), "Paint commands were not used");
        var (stableId, green) = runtime.Widgets.Single(widget => widget.Value.Background == "rgb(0, 255, 0)");
        Require(green.Rect == (20, 25, 150, 38), $"Unexpected green rectangle: {green.Rect}");
        Widget clip = runtime.Widgets[green.Parent];
        Require(clip.Tag == "paint-clip" && clip.Rect == (20, 25, 80, 40), $"Unexpected clip: {clip}");
        uint Rank(string color) => runtime.Widgets.Values.Single(widget => widget.Background == color).Rank;
        Require(Rank("rgb(255, 0, 0)") > Rank("rgb(0, 0, 255)"), "Foreground was ordered behind the background");

        runtime.Pointer(page, 1, 70, 135);
        runtime.Pointer(page, 2, 70, 135);
        runtime.WaitFor(() => runtime.HasText("TWO"));
        Require(runtime.Widgets.ContainsKey(stableId) && runtime.Version > 1, "Click lost the stable paint ID");
        runtime.Pointer(page, 3, 200, 150, 400);
        runtime.WaitFor(() => runtime.HasText("BELOW"));
        Require(!runtime.Widgets.ContainsKey(stableId), "Scrolled-out widget remains visible");
        runtime.Pointer(page, 3, 200, 150, -400);
        runtime.WaitFor(() => runtime.Widgets.ContainsKey(stableId));
        runtime.Close(page);

        page = runtime.OpenHtml("""
            <!doctype html><body style="margin:0;min-height:1500px">
            <div style="width:80px;height:80px;background:linear-gradient(red,blue)">GRADIENT</div>
            <div style="margin-top:550px">AFTER_GRADIENT_SCROLL</div>
            """);
        runtime.WaitFor(() => runtime.HasText("GRADIENT"));
        Require(runtime.Widgets.Keys.All(key => key.StartsWith("paint-", StringComparison.Ordinal)) &&
            runtime.Widgets.Values.Any(widget => widget.Gradient.StartsWith("linear-gradient(", StringComparison.Ordinal)),
            "Gradient did not arrive in the recorded first frame");
        runtime.Pointer(page, 3, 200, 150, 550);
        runtime.WaitFor(() => runtime.HasText("AFTER_GRADIENT_SCROLL"));
        Require(runtime.Widgets.Keys.All(key => key.StartsWith("paint-", StringComparison.Ordinal)),
            "Scrolling did not preserve the recorded output");
        runtime.Close(page);

        page = runtime.OpenHtml("""
            <!doctype html><div id="status">WAITING</div><script>
            navigator.mediaDevices.enumerateDevices();
            setTimeout(() => document.getElementById("status").textContent = "ENUMERATION_REQUESTED", 0);
            </script>
            """);
        runtime.WaitFor(() => runtime.HasText("ENUMERATION_REQUESTED"));
        runtime.Close(page);
        Console.WriteLine("PASS media enumeration request and page closure without a camera server");

        page = runtime.OpenHtml("""
            <!doctype html><div id="status">CHECKING</div><script>
            let rtcError;
            try {
                new RTCPeerConnection();
            } catch (error) {
                rtcError = error.name;
            }
            document.getElementById("status").textContent =
                navigator.webdriver === false && !("internals" in window) && rtcError === "OperationError"
                ? "EMBEDDED_CAPABILITIES_OK" : "EMBEDDED_CAPABILITIES_CHANGED";
            </script>
            """);
        runtime.WaitFor(() => runtime.HasText("EMBEDDED_CAPABILITIES_OK") || runtime.HasText("EMBEDDED_CAPABILITIES_CHANGED"));
        Require(runtime.HasText("EMBEDDED_CAPABILITIES_OK"), "Browser automation or unavailable WebRTC behavior changed");
        runtime.Close(page);
        Console.WriteLine("PASS browser automation stays hidden and WebRTC reports the expected error");

        page = runtime.OpenHtml("""
            <!doctype html><div id="media-status">MEDIA_WAIT</div>
            <video id="preview" width="160" height="90" autoplay muted
                poster="data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j1YQAAAAASUVORK5CYII="></video>
            <script>
            const video = document.getElementById("preview");
            video.addEventListener("error", () => {
                document.getElementById("media-status").textContent = "MEDIA_REJECTED";
            });
            video.src = "data:video/webm;base64,GkXfow==";
            </script>
            """);
        runtime.WaitFor(() => runtime.HasText("MEDIA_REJECTED"));
        Require(runtime.Widgets.Values.Any(widget => widget.Tag == "img" && widget.Image.Length > 0),
            "Failed media source suppressed the recorded video poster");
        runtime.Close(page);
        Console.WriteLine("PASS unavailable media reports an error and preserves the recorded poster");

        Console.WriteLine("PASS layout synchronization, recorded order, clip, text delta, scrolling, stable ID and recorded gradient");
    }

    private static void VerifyNetwork(PageRuntime runtime)
    {
        using var server = new NetworkFixture();
        nint page = runtime.OpenUrl(server.Url);
        runtime.WaitFor(() => runtime.HasText("NATIVE_FETCH"));
        runtime.WaitFor(() => runtime.HasText("LOCAL_PORT") && runtime.HasText("SHARED_WORKER_ERROR"));
        // 网络请求已经发出，但测试仍扣着图片响应。首帧必须独立于该响应先到。
        Require(server.ImageRequested.Task.Wait(TimeSpan.FromSeconds(10)), "Slow image was not requested");
        Require(runtime.Widgets.Values.Any(widget => widget.Background == "rgb(0, 255, 0)"), "External CSS did not affect the page");
        Document document = runtime.ReadDocument(page);
        Require(document.Status == 200 && document.Length > 0, "Invalid native HTTP status or body size");
        Require(document.Url == server.Url + "page", "Final URL after redirect did not match");
        Require(document.Title == "Native network", "Document title did not match");

        ulong version = runtime.Version;
        server.ReleaseImage.TrySetResult();
        runtime.WaitFor(() => runtime.Widgets.Values.Any(widget => widget.Tag == "img" && widget.Image.Length > 0));
        Widget image = runtime.Widgets.Values.First(widget => widget.Tag == "img" && widget.Image.Length > 0);
        Require(runtime.Widgets.Keys.All(key => key.StartsWith("paint-", StringComparison.Ordinal)),
            "The decoded image caused the page to leave recorded output");
        Require(Convert.FromBase64String(image.Image).AsSpan().StartsWith(new byte[] { 0x89, 80, 78, 71, 13, 10, 26, 10 })
            && runtime.Version > version, "Decoded PNG did not arrive in a newer batch");
        runtime.Close(page);
        page = runtime.OpenUrl(server.Url + "cancel");
        runtime.WaitFor(() => server.CancelRequested.Task.IsCompleted);
        runtime.Close(page);
        runtime.WaitFor(() => server.CancelDisconnected.Task.IsCompleted);
        Require(runtime.Version == 0, "Closed navigation published a frame");
        Console.WriteLine("PASS native URL, redirect, CSS, scripts, local MessagePort transfer, SharedWorker error, early first frame, decoded image delta and closing a pending request");
    }

    private static string ReadText(BinaryReader reader, uint length) => Encoding.UTF8.GetString(ReadBytes(reader, length));

    private static byte[] ReadBytes(BinaryReader reader, uint length)
    {
        int count = checked((int)length);
        byte[] bytes = reader.ReadBytes(count);
        Require(bytes.Length == count, "Truncated paint batch");
        return bytes;
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidDataException(reason);
    }

    private sealed record Widget(string Tag, string Parent, string Text, string Background, uint Rank,
        (float X, float Y, float Width, float Height) Rect, string Image, string Gradient);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint LoadLibraryExW(string name, nint file, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);

    private static void RunOnWebThread(string library, string resources, Action<PageRuntime> verify)
    {
        nint handle = OperatingSystem.IsWindows() ? LoadLibraryExW(library, 0, 0x100 | 0x1000) : NativeLibrary.Load(library);
        Require(handle != 0, $"Could not load the SDK (Windows error {Marshal.GetLastWin32Error()})");
        bool unloadable = true;
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var runtime = new PageRuntime(handle, resources);
                unloadable = false;
                try
                {
                    verify(runtime);
                }
                finally
                {
                    runtime.ShutDown();
                    unloadable = true;
                }
            }
            catch (Exception exception)
            {
                error = ExceptionDispatchInfo.Capture(exception);
            }
        }, 8 * 1024 * 1024);
        thread.Start();
        thread.Join();
        if (unloadable)
            NativeLibrary.Free(handle);
        error?.Throw();
        if (OperatingSystem.IsWindows())
            Require(GetModuleHandleW(Path.GetFileName(library)) == 0 && GetModuleHandleW("lagom-web.dll") == 0, "SDK modules remain mapped after unload");
    }

    private sealed record Document(uint Status, uint Length, string Url, string Title);

    private sealed class PageRuntime
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint Abi();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int InitializeWithFont(byte[] resources, uint length, MeasureFont callback, nint context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int MeasureFont(nint context, uint codePoint, float size, uint style, out FontMetrics metrics);

        [StructLayout(LayoutKind.Sequential)]
        private struct FontMetrics
        {
            internal float Advance, Left, Top, Width, Height, Ascent, Descent, LineGap;
        }

        private static readonly MeasureFont hostFont = Measure;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void BatchCallback(nint context, uint page, ulong baseVersion, ulong version, nint bytes, uint length);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint OpenNative(uint page, uint width, uint height, byte[] data, uint length, BatchCallback callback, nint context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint OpenResponse(uint page, uint width, uint height, byte[] address, uint addressLength,
            byte[] mime, uint mimeLength, nint csp, uint cspLength, byte[] html, uint htmlLength, BatchCallback callback, nint context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PageAction(nint page);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int RuntimeAction();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PumpEvents(int wait);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FrameReceipt(nint page, ulong version);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SendPointer(nint page, uint type, int x, int y, float dx, float dy);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadResponse(nint page, out uint status, out uint length);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void DocumentCallback(nint context, nint url, uint urlLength, nint title, uint titleLength);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadParsedDocument(nint page, DocumentCallback callback, nint context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void UrlCallback(nint context, nint url, uint urlLength);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadNavigation(nint page, UrlCallback callback, nint context);

        private readonly OpenNative openUrl;
        private readonly OpenResponse openResponse;
        private readonly PageAction closePage;
        private readonly RuntimeAction closeAll, tick, shutdown;
        private readonly RuntimeAction? requestFrame;
        private readonly PumpEvents? pumpEvents;
        private readonly FrameReceipt? acknowledgeFrame;
        private readonly PageAction? requestSnapshot;
        private readonly SendPointer sendPointer;
        private readonly ReadResponse readResponse;
        private readonly ReadParsedDocument readDocument;
        private readonly ReadNavigation readNavigation;
        private readonly ReadNavigation? readNewWindow;
        private readonly BatchCallback captureBatch;
        private readonly List<(ulong BaseVersion, ulong Version, byte[] Bytes)> pending = new();

        internal readonly Dictionary<string, Widget> Widgets = new();
        internal ulong Version { get; private set; }
        internal ulong LastBaseVersion { get; private set; }
        internal bool SupportsFrameReceipts => acknowledgeFrame != null;

        internal PageRuntime(nint library, string resources)
        {
            T Bind<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, "Embeetle_" + name));
            uint abi = Bind<Abi>("GetAbiVersion")();
            Require(abi is 6 or 7 or 8 or 9, "Unexpected SDK ABI");
            openUrl = Bind<OpenNative>("CreatePageFromUrl");
            openResponse = Bind<OpenResponse>("CreatePageFromResponse");
            closePage = Bind<PageAction>("ClosePage");
            closeAll = Bind<RuntimeAction>("CloseAllPages");
            tick = Bind<RuntimeAction>("Tick");
            shutdown = Bind<RuntimeAction>("Shutdown");
            if (abi is 8 or 9)
            {
                requestFrame = Bind<RuntimeAction>("RequestFrame");
                pumpEvents = Bind<PumpEvents>("PumpEvents");
                acknowledgeFrame = Bind<FrameReceipt>("AcknowledgeFrame");
                requestSnapshot = Bind<PageAction>("RequestFullSnapshot");
            }
            sendPointer = Bind<SendPointer>("SendPointer");
            readResponse = Bind<ReadResponse>("GetHttpResponse");
            readDocument = Bind<ReadParsedDocument>("GetParsedDocument");
            readNavigation = Bind<ReadNavigation>("TakeNavigation");
            if (NativeLibrary.TryGetExport(library, "Embeetle_TakeNewWindowRequest", out nint newWindowExport))
                readNewWindow = Marshal.GetDelegateForFunctionPointer<ReadNavigation>(newWindowExport);
            captureBatch = CaptureBatch;
            byte[] directory = Encoding.UTF8.GetBytes(resources);
            int initialized = Bind<InitializeWithFont>("InitializeWithFont")(directory, (uint)directory.Length, hostFont, 0);
            Require(initialized == 1, "Could not initialize the SDK");
        }

        private static int Measure(nint context, uint codePoint, float size, uint style, out FontMetrics metrics)
        {
            float advance = codePoint == 'M' && style == 3 ? size * 1.85f : size * .5f;
            metrics = new FontMetrics { Advance = advance, Width = advance, Top = size * .8f,
                Height = size, Ascent = size * .8f, Descent = size * .2f };
            return 1;
        }

        internal nint OpenHtml(string html, string url = "https://paint-test.invalid/", uint width = 320, uint height = 240)
        {
            byte[] address = Encoding.UTF8.GetBytes(url);
            byte[] mime = Encoding.UTF8.GetBytes("text/html; charset=utf-8");
            byte[] text = Encoding.UTF8.GetBytes(html);
            ResetPage();
            nint page = openResponse(1, width, height, address, (uint)address.Length, mime, (uint)mime.Length,
                0, 0, text, (uint)text.Length, captureBatch, 0);
            Require(page != 0, "Could not open HTML");
            Require(shutdown() == 0, "SDK allowed shutdown with an open page");
            return page;
        }

        internal nint OpenUrl(string url)
        {
            byte[] address = Encoding.UTF8.GetBytes(url);
            ResetPage();
            nint page = openUrl(1, 320, 240, address, (uint)address.Length, captureBatch, 0);
            Require(page != 0, "Could not open URL");
            return page;
        }

        private void ResetPage()
        {
            Widgets.Clear();
            pending.Clear();
            Version = 0;
            LastBaseVersion = 0;
        }

        internal bool HasText(string text) => Widgets.Values.Any(widget => widget.Text == text);

        internal void Close(nint page) => Require(closePage(page) == 1, "Could not close page");

        internal void Pointer(nint page, uint type, int x, int y, float scroll = 0) =>
            Require(sendPointer(page, type, x, y, 0, scroll) == 1, "Could not send pointer input");

        internal string? TakeNavigation(nint page) => ReadUrl(page, readNavigation);
        internal string? TakeNewWindow(nint page) => ReadUrl(page, readNewWindow);

        private static string? ReadUrl(nint page, ReadNavigation? read)
        {
            string? address = null;
            read?.Invoke(page, (_, url, length) => address = Marshal.PtrToStringUTF8(url, checked((int)length)), 0);
            return address;
        }

        internal Document ReadDocument(nint page)
        {
            Require(readResponse(page, out uint status, out uint length) == 1, "Missing HTTP response");
            Document? document = null;
            Require(readDocument(page, (_, url, urlLength, title, titleLength) =>
            {
                document = new Document(status, length, Marshal.PtrToStringUTF8(url, checked((int)urlLength))!,
                    Marshal.PtrToStringUTF8(title, checked((int)titleLength))!);
            }, 0) == 1 && document != null, "Document metadata was not published");
            return document!;
        }

        private void CaptureBatch(nint _, uint page, ulong baseVersion, ulong version, nint bytes, uint length)
        {
            byte[] copy = new byte[checked((int)length)];
            Marshal.Copy(bytes, copy, 0, copy.Length);
            pending.Add((baseVersion, version, copy));
        }

        private void Tick()
        {
            Require(tick() == 1, "Could not advance the SDK");
            ApplyBatches();
        }

        internal void PumpFrame()
        {
            Require(requestFrame!() == 1 && pumpEvents!(0) == 1, "Could not advance an asynchronous frame");
            ApplyBatches();
        }

        internal bool Acknowledge(nint page, ulong version) => acknowledgeFrame!(page, version) == 1;

        internal void RequestSnapshot(nint page) => Require(requestSnapshot!(page) == 1, "Could not request a full snapshot");

        private void ApplyBatches()
        {
            foreach (var (baseVersion, version, bytes) in pending)
            {
                Require((baseVersion == 0 || baseVersion == Version) && version > Version, "Out-of-order paint batch");
                if (baseVersion == 0)
                    Widgets.Clear();
                Version = version;
                LastBaseVersion = baseVersion;
                using var nodes = new BinaryReader(new MemoryStream(bytes));
                uint count = nodes.ReadUInt32();
                for (uint i = 0; i < count; ++i)
                {
                    string[] fields = new string[15];
                    for (int field = 0; field < fields.Length; ++field)
                        fields[field] = ReadText(nodes, nodes.ReadUInt16());
                    string image = ReadText(nodes, nodes.ReadUInt32());
                    uint rank = nodes.ReadUInt32();
                    var rect = (nodes.ReadSingle(), nodes.ReadSingle(), nodes.ReadSingle(), nodes.ReadSingle());
                    nodes.ReadSingle();
                    Widgets[fields[0]] = new Widget(fields[1], fields[2], fields[3], fields[6], rank, rect, image, fields[7]);
                }
                uint removed = nodes.ReadUInt32();
                for (uint i = 0; i < removed; ++i)
                    Require(Widgets.Remove(ReadText(nodes, nodes.ReadUInt16())), "Delta removed an unknown widget");
                Require(nodes.BaseStream.Position == nodes.BaseStream.Length, "Unexpected data after widget batch");
            }
            pending.Clear();
        }

        internal void WaitFor(Func<bool> predicate, int intervalMs = 20, bool asynchronous = false)
        {
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (asynchronous)
                    PumpFrame();
                else
                    Tick();
                if (predicate())
                    return;
                Thread.Sleep(intervalMs);
            }
            throw new InvalidDataException($"Timed out at paint version {Version}: {string.Join(", ", Widgets.Values.Select(w => w.Text).Where(text => text.Length != 0))}");
        }

        internal void ShutDown()
        {
            Require(closeAll() == 1 && shutdown() == 1, "Could not safely shut down the SDK");
        }
    }

    private sealed class NetworkFixture : IDisposable
    {
        private const int MessageSize = 640 * 1024;
        private static readonly string Message = "NATIVE_FETCH" + new string('x', MessageSize - "NATIVE_FETCH".Length - 4) + "DONE";
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cancellation = new();
        private readonly Task accept;
        private readonly List<Task> connections = new();
        internal readonly TaskCompletionSource ImageRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseImage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource CancelRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource CancelDisconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly string Url;

        internal NetworkFixture()
        {
            listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            accept = Accept();
        }

        private async Task Accept()
        {
            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(cancellation.Token);
                connections.Add(Respond(client));
            }
        }

        private async Task Respond(TcpClient client)
        {
            using (client)
            {
                NetworkStream stream = client.GetStream();
                using var request = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string? line = await request.ReadLineAsync(cancellation.Token);
                string[]? fields = line?.Split(' ');
                if (fields is not ["GET", _, _])
                    return;
                while (await request.ReadLineAsync(cancellation.Token) is { Length: > 0 }) { }
                string path = fields[1];
                if (path == "/cancel")
                {
                    CancelRequested.TrySetResult();
                    try
                    {
                        if (await request.ReadAsync(new char[1], cancellation.Token) == 0)
                            CancelDisconnected.TrySetResult();
                    }
                    catch (IOException)
                    {
                        CancelDisconnected.TrySetResult();
                    }
                    return;
                }
                if (path == "/slow-image")
                {
                    ImageRequested.TrySetResult();
                    await ReleaseImage.Task.WaitAsync(cancellation.Token);
                    var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAEElEQVR4AQEFAPr/AP8AAP8FAAH/+lyI0QAAAABJRU5ErkJggg==");
                    await WriteResponse("200 OK", "image/png", png);
                    return;
                }

                var (status, mime, body, headers) = path switch
                {
                    "/" => ("302 Found", "text/plain", "", "Location: /page\r\n"),
                    "/page" => ("200 OK", "text/html; charset=utf-8", """
                        <!doctype html><title>Native network</title>
                        <link rel="stylesheet" href="/style.css"><div id="box">BEFORE</div><img src="/slow-image" width="32" height="32">
                        <div id="port"></div><div id="shared"></div>
                        <script src="/interaction.js"></script>
                        """, "Content-Security-Policy: script-src 'self'; connect-src 'self'\r\n"),
                    "/style.css" => ("200 OK", "text/css", "body{margin:0}#box{background:rgb(0,255,0);width:100px;height:40px}", ""),
                    "/interaction.js" => ("200 OK", "application/javascript", $$"""
                        fetch('/message').then(r => r.text()).then(body => {
                            if (body.length === {{MessageSize}} && body.endsWith('DONE'))
                                document.querySelector('#box').textContent = body.slice(0, 12);
                        });
                        const local = new MessageChannel();
                        const transferred = new MessageChannel();
                        transferred.port1.onmessage = event => document.querySelector('#port').textContent = event.data;
                        local.port1.onmessage = event => event.ports[0].postMessage('LOCAL_PORT');
                        local.port2.postMessage(null, [transferred.port2]);
                        const worker = new SharedWorker('/shared.js');
                        worker.onerror = () => document.querySelector('#shared').textContent = 'SHARED_WORKER_ERROR';
                        """, ""),
                    "/message" => ("200 OK", "text/plain", Message, ""),
                    _ => ("404 Not Found", "text/plain", "", ""),
                };
                await WriteResponse(status, mime, Encoding.UTF8.GetBytes(body), headers);

                async Task WriteResponse(string status, string mime, byte[] body, string headers = "")
                {
                    string head = $"HTTP/1.1 {status}\r\nContent-Type: {mime}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n{headers}\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellation.Token);
                    await stream.WriteAsync(body, cancellation.Token);
                }
            }
        }

        public void Dispose()
        {
            cancellation.Cancel();
            try
            {
                accept.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { }
            finally
            {
                listener.Stop();
            }
            try
            {
                Task.WhenAll(connections).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { }
            cancellation.Dispose();
        }
    }
}
