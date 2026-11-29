using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Runtime.Versioning;

namespace DesktopWidgets.Limits.Platform
{
    // One publisher per profile in the current logon session. The auto-reset event retains
    // a show request even when a second launch precedes framework initialization.
    [SupportedOSPlatform("windows")]
    public sealed class WindowsInstance : IDisposable
    {
        readonly Mutex mutex;
        readonly EventWaitHandle show;
        RegisteredWaitHandle listener;
        public bool IsPrimary { get; }

        public WindowsInstance(string directory, bool requestShow = true)
        {
            string profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant();
            string name = @"Local\DesktopWidgets.LimitsXplat." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile)));
            show = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Show");
            mutex = new Mutex(false, name);
            try { IsPrimary = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { IsPrimary = true; }
            if (!IsPrimary && requestShow) show.Set();
        }

        public void Listen(Action onShow) => listener = ThreadPool.RegisterWaitForSingleObject(show,
            (_, _) => onShow(), null, Timeout.Infinite, false);

        public void Dispose()
        {
            listener?.Unregister(null);
            if (IsPrimary) mutex.ReleaseMutex();
            mutex.Dispose();
            show.Dispose();
        }
    }
}
