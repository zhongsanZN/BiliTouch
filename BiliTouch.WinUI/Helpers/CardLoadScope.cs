using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace BiliTouch.WinUI.Helpers;

// CsWinRT can briefly contend on EventSourceCache while the GC retires old cards.
// An STA wait inside XAML Connect would pump the next protected dispatcher tick.
internal readonly struct CardLoadScope : IDisposable
{
    private readonly SynchronizationContext? _previous;
    [ThreadStatic] private static CardContext? _context;

    public CardLoadScope()
    {
        _previous = SynchronizationContext.Current;
        if (_previous == null || _previous is CardContext) return;
        if (_context?.Dispatcher != _previous) _context = new CardContext(_previous);
        SynchronizationContext.SetSynchronizationContext(_context);
    }

    public void Dispose() => SynchronizationContext.SetSynchronizationContext(_previous);

    private sealed class CardContext : SynchronizationContext
    {
        internal readonly SynchronizationContext Dispatcher;
        internal CardContext(SynchronizationContext dispatcher)
        {
            Dispatcher = dispatcher;
            SetWaitNotificationRequired();
        }

        public override void Post(SendOrPostCallback d, object? state) => Dispatcher.Post(d,state);
        public override void Send(SendOrPostCallback d, object? state) => Dispatcher.Send(d,state);
        public override SynchronizationContext CreateCopy() => Dispatcher.CreateCopy();

        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern unsafe uint WaitForMultipleObjects(uint count, IntPtr* handles, bool all, uint timeout);

        public override unsafe int Wait(IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout)
        {
            fixed (IntPtr* handles = waitHandles)
            {
                var result = WaitForMultipleObjects((uint)waitHandles.Length, handles, waitAll, unchecked((uint)millisecondsTimeout));
                if (result == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
                return (int)result;
            }
        }
    }
}
