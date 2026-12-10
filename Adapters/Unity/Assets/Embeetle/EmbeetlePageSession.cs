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
            private readonly EmbeetlePageSession owner;
            public readonly uint PageId;
            public readonly ulong Base;
            public readonly ulong Version;
            public readonly byte[] Data;
            public readonly int Length;
            public readonly int ThreadId;

            public Batch(EmbeetlePageSession owner, uint pageId, ulong baseVersion, ulong version, byte[] data, int length)
            {
                this.owner = owner;
                PageId = pageId;
                Base = baseVersion;
                Version = version;
                Data = data;
                Length = length;
                ThreadId = Environment.CurrentManagedThreadId;
            }

            public void Release() => owner.KeepBatchBuffer(Data);
        }

        private static int lastTickFrame = -1;
        private static bool lastTickSucceeded;
        private static readonly EmbeetleNative.BatchCallback callback = RouteBatch;
        private static readonly HashSet<EmbeetlePageSession> sessions = new HashSet<EmbeetlePageSession>();
        internal static bool HasOpenPages => sessions.Count != 0;
        private readonly object batchGate = new object();
        private readonly Queue<Batch> pending = new Queue<Batch>(4);
        private byte[] spareBatchBuffer;
        private GCHandle callbackContext;
        private IntPtr page;

        public uint PageId { get; }
        internal bool IsRemote { get; }
        internal bool IsInteractive { get; }
        internal bool IsClosed => page == IntPtr.Zero;
        private Exception callbackError;
        public int PendingCount { get { lock (batchGate) return pending.Count; } }
        public Exception CallbackError => Volatile.Read(ref callbackError);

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

        internal (string Navigation, string NewWindow) TakeNavigationRequests(bool sameWindow, bool hasNewWindowListener) =>
            EmbeetleNative.TakeNavigationRequests(page, sameWindow, hasNewWindowListener);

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
            lock (batchGate)
                CopyBatch(pageId, baseVersion, version, bytes, length);
        }

        private void CopyBatch(uint pageId, ulong baseVersion, ulong version, IntPtr bytes, uint length)
        {
            byte[] copy = null;
            try
            {
                int count = checked((int)length);
                // 缓冲区归还后，Web 线程可用它接收下一批。
                int previousCapacity = spareBatchBuffer?.Length ?? 0;
                if (spareBatchBuffer != null && previousCapacity >= count)
                {
                    copy = spareBatchBuffer;
                    spareBatchBuffer = null;
                }
                else
                {
                    int growth = previousCapacity <= int.MaxValue / 2 ? previousCapacity * 2 : previousCapacity;
                    copy = new byte[Math.Max(count, Math.Max(growth, 4096))];
                }
                Marshal.Copy(bytes, copy, 0, count);
                pending.Enqueue(new Batch(this, pageId, baseVersion, version, copy, count));
            }
            catch (Exception error)
            {
                if (copy != null)
                    KeepBatchBuffer(copy);
                Volatile.Write(ref callbackError, error);
            }
        }

        public bool TryTake(out Batch batch)
        {
            lock (batchGate)
                return pending.TryDequeue(out batch);
        }

        internal void AcknowledgeFrame(ulong version) => EmbeetleNative.AcknowledgeFrame(page, version);

        public bool RequestFullSnapshot()
        {
            DiscardPending();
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
            DiscardPending();
            spareBatchBuffer = null;
            if (callbackContext.IsAllocated)
                callbackContext.Free();
        }

        private void DiscardPending()
        {
            while (TryTake(out Batch batch))
                batch.Release();
        }

        private void KeepBatchBuffer(byte[] buffer)
        {
            lock (batchGate)
            {
                if (spareBatchBuffer == null || buffer.Length > spareBatchBuffer.Length)
                    spareBatchBuffer = buffer;
            }
        }
    }
}
