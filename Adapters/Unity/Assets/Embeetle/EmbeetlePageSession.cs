using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

namespace Embeetle.Unity
{
    internal sealed class EmbeetlePageSession : IDisposable
    {
        internal const int PreviewWidth = 1440;
        internal const int PreviewHeight = 810;
        internal readonly struct Batch
        {
            public readonly uint PageId;
            public readonly ulong Base;
            public readonly ulong Version;
            public readonly byte[] Data;
            public readonly int ThreadId;

            public Batch(uint pageId, ulong baseVersion, ulong version, byte[] data)
            {
                PageId = pageId;
                Base = baseVersion;
                Version = version;
                Data = data;
                ThreadId = Thread.CurrentThread.ManagedThreadId;
            }
        }

        private static int lastTickFrame = -1;
        private static bool lastTickSucceeded;
        private static readonly EmbeetleNative.BatchCallback callback = RouteBatch;
        private static readonly HashSet<EmbeetlePageSession> sessions = new HashSet<EmbeetlePageSession>();
        internal static bool HasOpenPages => sessions.Count != 0;
        private readonly Queue<Batch> pending = new Queue<Batch>();
        private GCHandle callbackContext;
        private IntPtr page;

        public uint PageId { get; }
        internal bool IsRemote { get; }
        internal bool IsInteractive { get; }
        internal bool IsClosed => page == IntPtr.Zero;
        public int PendingCount => pending.Count;
        public Exception CallbackError { get; private set; }

        public EmbeetlePageSession(uint id, byte[] html)
            : this(id, html, null)
        {
        }

        internal EmbeetlePageSession(uint id, string url, byte[] html = null)
            : this(id, html, url)
        {
        }

        private EmbeetlePageSession(uint id, byte[] html, string url)
        {
            PageId = id;
            IsInteractive = url != null;
            IsRemote = IsInteractive && html == null;
            callbackContext = GCHandle.Alloc(this);
            try
            {
                IntPtr context = GCHandle.ToIntPtr(callbackContext);
                if (IsRemote)
                    page = EmbeetleNative.LoadUrl(id, PreviewWidth, PreviewHeight, url, callback, context);
                else if (IsInteractive)
                    page = EmbeetleNative.CreateInteractivePage(id, PreviewWidth, PreviewHeight, url, html, callback, context);
                else
                    page = EmbeetleNative.CreatePage(id, 1024, 900, html, callback, context);
            }
            finally
            {
                if (page == IntPtr.Zero)
                    callbackContext.Free();
            }
            if (page == IntPtr.Zero)
                throw new InvalidOperationException("Embeetle 无法创建页面。");
            sessions.Add(this);
        }

        internal EmbeetleNative.LoadedDocument? ReadLoadedDocument() => EmbeetleNative.ReadLoadedDocument(page);

        internal bool SendPointer(EmbeetleNative.PointerEvent type, int x, int y, float wheelX, float wheelY) =>
            EmbeetleNative.SendPointer(page, type, x, y, wheelX, wheelY);

        internal string TakeNavigation() => EmbeetleNative.TakeNavigation(page);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForPlay() => CloseAll();

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void RegisterEditorLifecycle()
        {
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += CloseAll;
            UnityEditor.EditorApplication.playModeStateChanged += state =>
            {
                if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode)
                    CloseAll();
            };
        }
#endif

        internal static void CloseAll()
        {
            lastTickFrame = -1;
            if (sessions.Count == 0)
                return;
            if (EmbeetleNative.CloseAllPages() == 0)
                throw new InvalidOperationException("Embeetle 无法关闭页面运行时。");
            foreach (EmbeetlePageSession session in sessions)
                session.ReleaseCallback();
            sessions.Clear();
        }

        public static bool TickCurrentFrame()
        {
            int frame = Time.frameCount;
            if (frame != lastTickFrame)
            {
                lastTickFrame = frame;
                lastTickSucceeded = EmbeetleNative.Tick() != 0;
            }
            return lastTickSucceeded;
        }

        [AOT.MonoPInvokeCallback(typeof(EmbeetleNative.BatchCallback))]
        private static void RouteBatch(IntPtr context, uint pageId, ulong baseVersion, ulong version, IntPtr bytes, uint length)
        {
            var session = (EmbeetlePageSession)GCHandle.FromIntPtr(context).Target;
            session.OnBatch(pageId, baseVersion, version, bytes, length);
        }

        private void OnBatch(uint pageId, ulong baseVersion, ulong version, IntPtr bytes, uint length)
        {
            try
            {
                var copy = new byte[checked((int)length)];
                Marshal.Copy(bytes, copy, 0, copy.Length);
                pending.Enqueue(new Batch(pageId, baseVersion, version, copy));
            }
            catch (Exception error)
            {
                CallbackError = error;
            }
        }

        public bool TryTake(out Batch batch) => pending.TryDequeue(out batch);

        public bool RequestFullSnapshot()
        {
            pending.Clear();
            return EmbeetleNative.RequestFullSnapshot(page) != 0;
        }

        public void Dispose()
        {
            if (page == IntPtr.Zero)
                return;
            if (EmbeetleNative.ClosePage(page) == 0)
                throw new InvalidOperationException("Embeetle 无法关闭 sampler 页面。");
            ReleaseCallback();
            sessions.Remove(this);
        }

        private void ReleaseCallback()
        {
            page = IntPtr.Zero;
            pending.Clear();
            if (callbackContext.IsAllocated)
                callbackContext.Free();
        }
    }
}
