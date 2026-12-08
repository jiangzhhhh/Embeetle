#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
#if UNITY_EDITOR_WIN
using System.ComponentModel;
using System.IO.Pipes;
using Microsoft.Win32.SafeHandles;
#endif

namespace Embeetle.Unity
{
    internal sealed class EmbeetleDllWorker : IDisposable
    {
        internal enum Command : uint { Create = 1, Tick, Snapshot, Close, CloseAll, CssSupported }

        private const int MaxFrame = 64 * 1024 * 1024;
        private const int ProtocolVersion = 1;
        private const int StartupTimeout = 15000;
        private const int RequestTimeout = 5000;
#if UNITY_EDITOR_WIN
        internal const string LibraryExtension = "dll";
        internal const string DefaultLibrary = "Build/embeetle-windows/bin/Embeetle.dll";
        private const uint PipeAccessDuplex = 0x00000003;
        private const uint FirstPipeInstance = 0x00080000;
        private const uint Overlapped = 0x40000000;
        private const uint RejectRemoteClients = 0x00000008;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafePipeHandle CreateNamedPipeW(string name, uint access, uint mode,
            uint maxInstances, uint outputBufferSize, uint inputBufferSize, uint timeout, IntPtr security);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
#else
        internal const string LibraryExtension = "dylib";
        internal const string DefaultLibrary = "Build/embeetle-macos/sdk/libEmbeetle.dylib";
#endif

        private readonly Dictionary<uint, (EmbeetleNative.BatchCallback Callback, IntPtr Context)> pages = new();
        private readonly string stagingDirectory;
        private Stream requestStream;
        private Stream responseStream;
        private Process process;
        private static string LibraryPattern => "*." + LibraryExtension;

        internal string DllPath { get; }
        internal uint AbiVersion { get; }
        internal int ProcessId => process.Id;
        internal bool IsRunning => process != null && !process.HasExited;

        internal EmbeetleDllWorker(string dllPath)
        {
            DllPath = Path.GetFullPath(dllPath);
            if (!File.Exists(DllPath))
                throw new FileNotFoundException("找不到 Embeetle 动态库，请先构建 SDK。", DllPath);

            string pipeName = "Embeetle-" + Guid.NewGuid().ToString("N");
            stagingDirectory = Path.Combine(EmbeetleNative.RepositoryPath("Adapters/Unity/Temp"), pipeName);
            try
            {
                Directory.CreateDirectory(stagingDirectory);
                foreach (string file in Directory.EnumerateFiles(Path.GetDirectoryName(DllPath), LibraryPattern))
                    File.Copy(file, Path.Combine(stagingDirectory, Path.GetFileName(file)));

                string stagedDll = Path.Combine(stagingDirectory, Path.GetFileName(DllPath));
                string script = EmbeetleNative.RepositoryPath("Adapters/Unity/EmbeetleDllWorker.py");
                string resources = EmbeetleNative.RepositoryPath("Base/res").Replace('\\', '/');
                var start = new ProcessStartInfo
                {
                    FileName = FindPython(),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                start.ArgumentList.Add("-I");
                start.ArgumentList.Add("-S");
                start.ArgumentList.Add("-B");
                start.ArgumentList.Add(script);
#if UNITY_EDITOR_WIN
                var pipe = CreatePipe(pipeName);
                requestStream = responseStream = pipe;
                start.ArgumentList.Add(pipeName);
#else
                start.RedirectStandardInput = true;
                start.RedirectStandardOutput = true;
                // Mono 的 StandardInput writer 会写入编码前导字节，二进制协议不应带 BOM。
                start.StandardInputEncoding = new UTF8Encoding(false);
                start.ArgumentList.Add("--stdio");
#endif
                start.ArgumentList.Add(stagedDll);
                start.ArgumentList.Add(resources);
                start.ArgumentList.Add(EmbeetleNative.ExpectedAbiVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
                process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Embeetle 动态库调试进程。");

#if UNITY_EDITOR_WIN
                Wait(ConnectAsync(pipe), StartupTimeout);
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint clientId) || clientId != process.Id)
                    throw new IOException("Embeetle 管道的客户端进程与启动的调试进程不一致。");
#else
                requestStream = process.StandardInput.BaseStream;
                responseStream = process.StandardOutput.BaseStream;
#endif
                using BinaryReader reply = Wait(ReadResponseAsync(), StartupTimeout);
                if (ReadStatus(reply) != 1 || reply.ReadUInt32() != ProtocolVersion)
                    throw new InvalidDataException("Embeetle DLL 加载器协议版本不匹配。");
                AbiVersion = reply.ReadUInt32();
                if (AbiVersion != EmbeetleNative.ExpectedAbiVersion)
                    throw new InvalidDataException($"Embeetle ABI {AbiVersion} 与适配层不匹配。");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static string FindPython()
        {
            string configured = Environment.GetEnvironmentVariable("EMBEETLE_PYTHON");
            if (!string.IsNullOrEmpty(configured))
                return configured;
#if UNITY_EDITOR_WIN
            return "python.exe";
#else
            foreach (string path in new[] { "/opt/homebrew/bin/python3", "/usr/local/bin/python3" })
            {
                if (File.Exists(path))
                    return path;
            }
            return "python3";
#endif
        }

#if UNITY_EDITOR_WIN
        private static NamedPipeServerStream CreatePipe(string name)
        {
            // Unity Mono 没有实现 PipeOptions.CurrentUserOnly 所需的 WindowsIdentity.Owner。
            SafePipeHandle handle = CreateNamedPipeW(@"\\.\pipe\" + name, PipeAccessDuplex | FirstPipeInstance | Overlapped,
                RejectRemoteClients, 1, 65536, 65536, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "无法创建 Embeetle 调试管道。");
            }
            try
            {
                return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private async Task ConnectAsync(NamedPipeServerStream pipe)
        {
            Task connecting = pipe.WaitForConnectionAsync();
            while (!connecting.IsCompleted)
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"Embeetle DLL 调试进程启动失败，退出码 {process.ExitCode}。");
                await Task.WhenAny(connecting, Task.Delay(50)).ConfigureAwait(false);
            }
            await connecting.ConfigureAwait(false);
        }
#endif

        internal IntPtr CreatePage(uint pageId, uint width, uint height, byte[] html,
            EmbeetleNative.BatchCallback callback, IntPtr context)
        {
            using BinaryReader reply = Request(Command.Create, data =>
            {
                data.Write(pageId);
                data.Write(width);
                data.Write(height);
                data.Write(html);
            });
            if (ReadStatus(reply) == 0)
                return IntPtr.Zero;
            uint key = reply.ReadUInt32();
            pages.Add(key, (callback, context));
            return new IntPtr((long)key);
        }

        internal int Tick()
        {
            using BinaryReader reply = Request(Command.Tick);
            int status = ReadStatus(reply);
            while (status != 0 && reply.BaseStream.Position < reply.BaseStream.Length)
            {
                uint key = reply.ReadUInt32();
                uint pageId = reply.ReadUInt32();
                ulong baseVersion = reply.ReadUInt64();
                ulong version = reply.ReadUInt64();
                int length = reply.ReadInt32();
                if (length < 0 || length > reply.BaseStream.Length - reply.BaseStream.Position)
                    throw new InvalidDataException("Embeetle DLL 调试进程返回了无效的增量长度。");
                byte[] bytes = reply.ReadBytes(length);
                var target = pages[key];
                GCHandle buffer = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                try
                {
                    target.Callback(target.Context, pageId, baseVersion, version, buffer.AddrOfPinnedObject(), (uint)length);
                }
                finally
                {
                    buffer.Free();
                }
            }
            return status;
        }

        internal int PageCommand(Command command, IntPtr page)
        {
            using BinaryReader reply = Request(command, data => data.Write(checked((uint)page.ToInt64())));
            return ReadStatus(reply);
        }

        internal int ClosePage(IntPtr page)
        {
            int status;
            try
            {
                status = PageCommand(Command.Close, page);
            }
            catch when (!IsRunning)
            {
                // 调试进程已退出，对应页面和回调也已经释放。
                return 1;
            }
            if (status != 0)
                pages.Remove(checked((uint)page.ToInt64()));
            return status;
        }

        internal int CloseAllPages()
        {
            int status;
            try
            {
                using BinaryReader reply = Request(Command.CloseAll);
                status = ReadStatus(reply);
            }
            catch when (!IsRunning)
            {
                return 1;
            }
            if (status != 0)
                pages.Clear();
            return status;
        }

        internal bool IsCssPropertySupported(byte[] name)
        {
            using BinaryReader reply = Request(Command.CssSupported, data => data.Write(name));
            return ReadStatus(reply) != 0;
        }

        private BinaryReader Request(Command command, Action<BinaryWriter> arguments = null)
        {
            using var frame = new MemoryStream();
            using var data = new BinaryWriter(frame);
            data.Write(0);
            data.Write((uint)command);
            arguments?.Invoke(data);
            int size = checked((int)frame.Length);
            if (size - 4 > MaxFrame)
                throw new InvalidDataException("Embeetle DLL 调试请求超过 64 MiB。");
            frame.Position = 0;
            data.Write(size - 4);
            try
            {
                return Wait(ExchangeAsync(frame.GetBuffer(), size), RequestTimeout);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private async Task<BinaryReader> ExchangeAsync(byte[] frame, int size)
        {
            await requestStream.WriteAsync(frame, 0, size).ConfigureAwait(false);
            if (requestStream != responseStream)
                await requestStream.FlushAsync().ConfigureAwait(false);
            return await ReadResponseAsync().ConfigureAwait(false);
        }

        private async Task<BinaryReader> ReadResponseAsync()
        {
            var prefix = new byte[4];
            await ReadExactAsync(prefix).ConfigureAwait(false);
            int length = BitConverter.ToInt32(prefix, 0);
            if (length < 4 || length > MaxFrame)
                throw new InvalidDataException("Embeetle DLL 调试进程返回了无效的消息长度。");
            var response = new byte[length];
            await ReadExactAsync(response).ConfigureAwait(false);
            return new BinaryReader(new MemoryStream(response, false));
        }

        private async Task ReadExactAsync(byte[] bytes)
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                int count = await responseStream.ReadAsync(bytes, offset, bytes.Length - offset).ConfigureAwait(false);
                if (count == 0)
                    throw new EndOfStreamException("Embeetle DLL 调试进程已断开。");
                offset += count;
            }
        }

        private static int ReadStatus(BinaryReader reply)
        {
            int status = reply.ReadInt32();
            if (status == -1)
                throw new InvalidOperationException(Encoding.UTF8.GetString(reply.ReadBytes((int)reply.BaseStream.Length - 4)));
            return status;
        }

        private static T Wait<T>(Task<T> task, int timeout)
        {
            Wait((Task)task, timeout);
            return task.GetAwaiter().GetResult();
        }

        private static void Wait(Task task, int timeout)
        {
            using var cancellation = new CancellationTokenSource();
            if (Task.WhenAny(task, Task.Delay(timeout, cancellation.Token)).GetAwaiter().GetResult() != task)
                throw new TimeoutException("Embeetle DLL 调试进程响应超时。");
            cancellation.Cancel();
            task.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            requestStream?.Dispose();
            if (responseStream != requestStream)
                responseStream?.Dispose();
            requestStream = responseStream = null;
            pages.Clear();
            if (process != null)
            {
                try
                {
                    if (!process.WaitForExit(300))
                    {
                        process.Kill();
                        process.WaitForExit(2000);
                    }
                }
                catch (InvalidOperationException)
                {
                    // 进程可能在检测和终止之间自行退出。
                }
                finally
                {
                    process.Dispose();
                    process = null;
                }
            }
            try
            {
                if (Directory.Exists(stagingDirectory))
                {
                    foreach (string dll in Directory.EnumerateFiles(stagingDirectory, LibraryPattern))
                        File.Delete(dll);
                    Directory.Delete(stagingDirectory);
                }
            }
            catch (IOException error)
            {
                UnityEngine.Debug.LogWarning($"无法清理 Embeetle DLL 副本 {stagingDirectory}。{error.Message}");
            }
        }
    }
}
#endif
