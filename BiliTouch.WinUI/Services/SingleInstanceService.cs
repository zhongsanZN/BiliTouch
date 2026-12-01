using System;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 1:1 复刻原版 WPF SingleInstance：基于 Local\ 命名互斥体 + 命名管道唤醒已有实例，
/// 杜绝双击多次产生双托盘图标、抢写 session.json/settings.json 的冲突，且与 v0.3.x 使用相同互斥名无缝衔接。
/// </summary>
public static class SingleInstanceService
{
    private const string MutexName = @"Local\BiliTouch.SingleInstance.Mutex";
    private const string PipeName = "BiliTouch.SingleInstance.Pipe";

    private static Mutex? _mutex;
    private static CancellationTokenSource? _pipeCts;

    public static bool IsFirstInstance { get; private set; }
    public static event Action? ShowRequested;

    public static bool Acquire()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
            IsFirstInstance = createdNew;
            if (createdNew)
            {
                StartPipeServer();
                return true;
            }

            TrySignalExisting();
            try { _mutex.Dispose(); } catch { }
            _mutex = null;
            return false;
        }
        catch (AbandonedMutexException)
        {
            IsFirstInstance = true;
            StartPipeServer();
            return true;
        }
        catch
        {
            IsFirstInstance = true;
            return true;
        }
    }

    public static void Release()
    {
        try { _pipeCts?.Cancel(); } catch { }
        if (_mutex != null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
            try { _mutex.Dispose(); } catch { }
            _mutex = null;
        }
    }

    private static void StartPipeServer()
    {
        _pipeCts?.Cancel();
        var cts = new CancellationTokenSource();
        _pipeCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    ShowRequested?.Invoke();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                    catch { break; }
                }
            }
        }, ct);
    }

    private static void TrySignalExisting()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1000);
            client.WriteByte(1);
            client.Flush();
        }
        catch { }
    }
}
