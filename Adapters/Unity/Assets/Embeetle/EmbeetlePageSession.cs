using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

namespace Embeetle.Unity
{
    internal sealed class EmbeetlePageSession : IDisposable
    {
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
        private readonly Queue<Batch> pending = new Queue<Batch>();
        private GCHandle callbackContext;
        private IntPtr page;

        public uint PageId { get; }
        internal bool IsClosed => page == IntPtr.Zero;
        public int PendingCount => pending.Count;
        public Exception CallbackError { get; private set; }

        public EmbeetlePageSession(uint id, byte[] html)
        {
            PageId = id;
            callbackContext = GCHandle.Alloc(this);
            try
            {
                page = EmbeetleNative.CreatePage(id, 1024, 900, html, callback, GCHandle.ToIntPtr(callbackContext));
            }
            finally
            {
                if (page == IntPtr.Zero)
                    callbackContext.Free();
            }
            if (page == IntPtr.Zero)
                throw new InvalidOperationException("Embeetle 无法创建 sampler 页面。");
            sessions.Add(this);
        }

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
            callbackContext.Free();
        }
    }
}
