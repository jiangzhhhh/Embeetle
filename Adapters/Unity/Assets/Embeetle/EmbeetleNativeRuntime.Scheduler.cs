#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Embeetle.Unity
{
    internal static partial class EmbeetleNativeRuntime
    {
        private sealed class HostedPage
        {
            public readonly object Gate = new object();
            public bool DocumentPending;
            public EmbeetleNative.LoadedDocument? Document;
            public Exception LoadError;
            public bool PollNavigation;
            public bool TakeSameWindow;
            public bool TakeNewWindow;
            public string Navigation;
            public string NewWindow;
            public bool SnapshotRequested;
            public ulong AppliedVersion;
        }

        private static readonly Dictionary<IntPtr, HostedPage> hostedPages = new Dictionary<IntPtr, HostedPage>();
        private static readonly SendOrPostCallback ServiceFontRequest = _ => ServicePostedFontRequests();
        private static SynchronizationContext unityContext;
        private static bool fontServicePosted;
        private static bool eventLoopRunning;
        private static int frameRequested;
        private static Exception schedulerError;

        private static void QueueFontService()
        {
            lock (fontState)
            {
                if (!fontPending || fontServicePosted)
                    return;
                fontServicePosted = true;
            }
            unityContext.Post(ServiceFontRequest, null);
        }

        private static void ServicePostedFontRequests()
        {
            try
            {
                // 冷字体的查询由 Web 逐个提交。一次服务最多再给后续查询约 1 ms，
                // 避免每个冷字形都等到下一个 Unity 帧。
                long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 1000;
                if (!ProcessFontRequest())
                    return;
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    if (!ProcessFontRequest())
                        Thread.Yield();
                }
            }
            finally
            {
                lock (fontState)
                    fontServicePosted = false;
                QueueFontService();
            }
        }

        private static void InitializeScheduler()
        {
            Volatile.Write(ref schedulerError, null);
            Volatile.Write(ref frameRequested, 0);
            Volatile.Write(ref eventLoopRunning, true);
        }

        private static void StopScheduler()
        {
            Volatile.Write(ref eventLoopRunning, false);
            Volatile.Write(ref frameRequested, 0);
        }

        private static void WakeScheduler()
        {
            if (Volatile.Read(ref eventLoopRunning))
                WakeEvents();
        }

        private static int ScheduleFrame()
        {
            if (Volatile.Read(ref schedulerError) is Exception error)
                throw new InvalidOperationException("Embeetle 无法推进 Web 事件循环。", error);
            if (Interlocked.Exchange(ref frameRequested, 1) == 0)
                WakeScheduler();
            return 1;
        }

        private static IntPtr TrackPage(IntPtr page, bool documentPending = false)
        {
            if (page != IntPtr.Zero)
            {
                lock (hostedPages)
                    hostedPages.Add(page, new HostedPage { DocumentPending = documentPending });
            }
            return page;
        }

        private static HostedPage GetHostedPage(IntPtr page)
        {
            lock (hostedPages)
                return hostedPages[page];
        }

        private static EmbeetleNative.LoadedDocument? ReadDocumentResult(IntPtr page)
        {
            var hosted = GetHostedPage(page);
            lock (hosted.Gate)
            {
                if (hosted.LoadError != null)
                    throw hosted.LoadError;
                return hosted.Document;
            }
        }

        private static (string Navigation, string NewWindow) ReadNavigationResults(IntPtr page, bool sameWindow, bool hasNewWindowListener)
        {
            var hosted = GetHostedPage(page);
            lock (hosted.Gate)
            {
                var result = (hosted.Navigation, hasNewWindowListener ? hosted.NewWindow : null);
                hosted.Navigation = hosted.NewWindow = null;
                hosted.TakeSameWindow = sameWindow;
                hosted.TakeNewWindow = hasNewWindowListener;
                hosted.PollNavigation = true;
                return result;
            }
        }

        internal static void AcknowledgeFrame(IntPtr page, ulong version)
        {
            var hosted = GetHostedPage(page);
            lock (hosted.Gate)
                hosted.AppliedVersion = version;
            WakeScheduler();
        }

        private static int QueueSnapshot(IntPtr page)
        {
            var hosted = GetHostedPage(page);
            lock (hosted.Gate)
            {
                hosted.SnapshotRequested = true;
                hosted.AppliedVersion = 0;
            }
            WakeScheduler();
            return 1;
        }

        private static void ProcessFrameReceipts()
        {
            // 只有 Web 线程增删此表。Unity 只读取表和页面的交接状态。
            foreach (var entry in hostedPages)
            {
                var hosted = entry.Value;
                ulong applied;
                bool snapshot;
                lock (hosted.Gate)
                {
                    applied = hosted.AppliedVersion;
                    snapshot = hosted.SnapshotRequested;
                    hosted.AppliedVersion = 0;
                    hosted.SnapshotRequested = false;
                }
                if (applied != 0 && NativeAcknowledgeFrame(entry.Key, applied) == 0)
                    throw new InvalidOperationException("Embeetle 拒绝了绘制版本回执。");
                if (snapshot && (NativeRequestFullSnapshot(entry.Key) == 0 || NativeRequestFrame() == 0))
                    throw new InvalidOperationException("Embeetle 无法请求完整绘制状态。");
            }
        }

        private static void CollectPageEvents()
        {
            foreach (var entry in hostedPages)
            {
                var page = entry.Value;
                if (page.DocumentPending)
                {
                    try
                    {
                        var document = PollLoadedDocument(entry.Key);
                        if (document.HasValue)
                        {
                            lock (page.Gate)
                                page.Document = document;
                            page.DocumentPending = false;
                        }
                    }
                    catch (InvalidOperationException error)
                    {
                        lock (page.Gate)
                            page.LoadError = error;
                        page.DocumentPending = false;
                    }
                }
                bool sameWindow, popup;
                lock (page.Gate)
                {
                    if (!page.PollNavigation || page.Navigation != null || page.NewWindow != null)
                        continue;
                    page.PollNavigation = false;
                    sameWindow = page.TakeSameWindow;
                    popup = page.TakeNewWindow;
                }
                PollNavigation(entry.Key, sameWindow, popup);
                if (navigation == null && newWindow == null)
                    continue;
                lock (page.Gate)
                {
                    page.Navigation = navigation;
                    page.NewWindow = newWindow;
                }
                navigation = newWindow = null;
            }
        }

        private static void RunScheduler()
        {
            try
            {
                ProcessFrameReceipts();
                if (Interlocked.Exchange(ref frameRequested, 0) != 0 && NativeRequestFrame() == 0)
                    throw new InvalidOperationException("Embeetle 无法请求渲染机会。");
                if (PumpEvents(1) == 0)
                    throw new InvalidOperationException("Embeetle 无法处理事件或交付绘制增量。");
                CollectPageEvents();
            }
            catch (Exception error)
            {
                Volatile.Write(ref schedulerError, error);
                StopScheduler();
            }
        }

#if UNITY_EDITOR
        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int PumpEventsExport(int wait);
        [UnmanagedFunctionPointer(Cdecl)]
        private delegate void WakeEventsExport();
        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int RequestFrameExport();
        [UnmanagedFunctionPointer(Cdecl)]
        private delegate int AcknowledgeFrameExport(IntPtr page, ulong version);

        private static int PumpEvents(int wait) => exports.PumpEvents(wait);
        private static void WakeEvents() => exports.WakeEvents();
        private static int NativeRequestFrame() => exports.RequestFrame();
        private static int NativeAcknowledgeFrame(IntPtr page, ulong version) => exports.AcknowledgeFrame(page, version);
#else
        [DllImport(Library, EntryPoint = "Embeetle_PumpEvents", CallingConvention = Cdecl)]
        private static extern int PumpEvents(int wait);
        [DllImport(Library, EntryPoint = "Embeetle_WakeEvents", CallingConvention = Cdecl)]
        private static extern void WakeEvents();
        [DllImport(Library, EntryPoint = "Embeetle_RequestFrame", CallingConvention = Cdecl)]
        private static extern int NativeRequestFrame();
        [DllImport(Library, EntryPoint = "Embeetle_AcknowledgeFrame", CallingConvention = Cdecl)]
        private static extern int NativeAcknowledgeFrame(IntPtr page, ulong version);
#endif
    }
}
#endif
