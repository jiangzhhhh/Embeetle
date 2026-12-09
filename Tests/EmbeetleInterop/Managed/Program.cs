using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

internal static class Program
{
    private const string LibraryName = "EmbeetleInteropNative";
    private const int ScratchCapacity = 64;
    private const byte OverwrittenByte = 0xd3;

    private static readonly (ulong BaseVersion, ulong Version, string Payload)[] ExpectedBatches =
    [
        (0, 12, "full:clip,rect,text:中文"),
        (12, 13, "delta:update:text:变更"),
        (13, 14, "delta:add:text:line2"),
    ];

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void BatchCallback(uint pageId, ulong baseVersion, ulong version, nint bytes, uint length);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int EmbeetlePublishTestBatches(BatchCallback callback, nint scratch, uint capacity, int runOnWorker);

    private sealed record Batch(uint PageId, ulong BaseVersion, ulong Version, byte[] Payload, int CallbackThread);

    private sealed record Delivery(ConcurrentQueue<Batch> Batches, int CallingThread, byte[] FinalSourceBytes);

    private static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: EmbeetleInteropTests <case> <native-library>");
            return 2;
        }

        try
        {
            if (args[0] == "PaintOutputSmoke")
            {
                PaintOutputSmoke.Run(args[1]);
                return 0;
            }

            NativeLibrary.SetDllImportResolver(typeof(Program).Assembly, (name, _, _) =>
                name == LibraryName ? NativeLibrary.Load(args[1]) : nint.Zero);

            switch (args[0])
            {
                case "MetadataAndVersionOrder":
                    VerifyAndConsume(Publish(onWorker: false).Batches);
                    break;
                case "CallbackCopyLifetime":
                    VerifyCopyLifetime();
                    break;
                case "ThreadHandoff":
                    VerifyThreadHandoff(onWorker: false);
                    VerifyThreadHandoff(onWorker: true);
                    break;
                default:
                    throw new ArgumentException($"Unknown test case: {args[0]}");
            }

            Console.WriteLine($"PASS {args[0]}");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static Delivery Publish(bool onWorker)
    {
        var batches = new ConcurrentQueue<Batch>();
        ExceptionDispatchInfo? callbackError = null;
        int callingThread = Environment.CurrentManagedThreadId;
        nint scratch = Marshal.AllocHGlobal(ScratchCapacity);

        BatchCallback capture = (pageId, baseVersion, version, source, length) =>
        {
            try
            {
                Require(source == scratch, "Native fixture must use the same source buffer for each batch");
                Require(length > 0 && length <= ScratchCapacity, $"Invalid source length: {length}");
                byte[] payload = new byte[length];
                Marshal.Copy(source, payload, 0, payload.Length);
                batches.Enqueue(new Batch(pageId, baseVersion, version, payload, Environment.CurrentManagedThreadId));
            }
            catch (Exception error)
            {
                // 将异常留给托管测试线程报告，避免异常穿过原生回调边界。
                Interlocked.CompareExchange(ref callbackError, ExceptionDispatchInfo.Capture(error), null);
            }
        };

        try
        {
            int status = EmbeetlePublishTestBatches(capture, scratch, ScratchCapacity, onWorker ? 1 : 0);
            Require(status == 0, $"Native fixture failed with status {status}");
            Volatile.Read(ref callbackError)?.Throw();

            byte[] finalSourceBytes = new byte[ScratchCapacity];
            Marshal.Copy(scratch, finalSourceBytes, 0, finalSourceBytes.Length);
            return new Delivery(batches, callingThread, finalSourceBytes);
        }
        finally
        {
            GC.KeepAlive(capture);
            Marshal.FreeHGlobal(scratch);
        }
    }

    private static void VerifyCopyLifetime()
    {
        Delivery delivery = Publish(onWorker: false);
        Require(delivery.FinalSourceBytes.All(value => value == OverwrittenByte), "Native source was not overwritten after the callback");
        VerifyAndConsume(delivery.Batches);
    }

    private static void VerifyThreadHandoff(bool onWorker)
    {
        Delivery delivery = Publish(onWorker);
        void Consume()
        {
            VerifyAndConsume(delivery.Batches, batch =>
            {
                Require((batch.CallbackThread != delivery.CallingThread) == onWorker, "Callback ran on an unexpected thread");
                Require(batch.CallbackThread != Environment.CurrentManagedThreadId, "The consumer must run on another thread");
            });
        }

        if (onWorker)
        {
            // 原生线程已退出。用始终存活的调用线程消费，避免新线程复用回调线程的 ID。
            Consume();
            return;
        }

        ExceptionDispatchInfo? consumerError = null;
        var consumer = new Thread(() =>
        {
            try
            {
                Consume();
            }
            catch (Exception error)
            {
                consumerError = ExceptionDispatchInfo.Capture(error);
            }
        });
        consumer.Start();
        consumer.Join();
        consumerError?.Throw();
    }

    private static void VerifyAndConsume(ConcurrentQueue<Batch> batches, Action<Batch>? verifyThread = null)
    {
        ulong appliedVersion = 0;
        foreach (var expected in ExpectedBatches)
        {
            if (!batches.TryDequeue(out Batch? batch))
                throw new InvalidOperationException($"Missing batch for version {expected.Version}");

            Require(batch.PageId == 7, $"Unexpected page ID: {batch.PageId}");
            Require(batch.BaseVersion == appliedVersion && batch.BaseVersion == expected.BaseVersion,
                $"Unexpected base version: {batch.BaseVersion}, current version: {appliedVersion}");
            Require(batch.Version == expected.Version, $"Unexpected result version: {batch.Version}");
            Require(batch.Payload.SequenceEqual(Encoding.UTF8.GetBytes(expected.Payload)), $"Unexpected payload for version {batch.Version}");
            verifyThread?.Invoke(batch);
            appliedVersion = batch.Version;
        }

        Require(batches.IsEmpty, "Unexpected extra callback batch");
        Require(appliedVersion == 14, $"Unexpected final version: {appliedVersion}");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
