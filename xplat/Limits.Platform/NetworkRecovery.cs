using System;
using System.Net.NetworkInformation;
using System.Threading;

namespace DesktopWidgets.Limits.Platform;

// Debounce OS notifications after a failed network poll, with a slower retry if no event arrives.
public sealed class NetworkRecovery : IDisposable
{
    readonly object gate = new();
    readonly Timer timer;
    readonly Action retry;
    readonly Func<bool> isOffline;
    readonly TimeSpan reconnectDelay, retryInterval;
    bool waiting, disposed, subscribed;
    long dueAt;

    public NetworkRecovery(Action retry, Action<string> log)
        : this(retry, TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1), IsOffline)
    {
        try
        {
            NetworkChange.NetworkAddressChanged += AddressChanged;
            NetworkChange.NetworkAvailabilityChanged += AvailabilityChanged;
            subscribed = true;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            NetworkChange.NetworkAddressChanged -= AddressChanged;
            log?.Invoke("события сети: " + ex.GetType().Name);
        }
    }

    internal NetworkRecovery(Action retry, TimeSpan reconnectDelay, TimeSpan retryInterval, Func<bool> isOffline = null)
    {
        this.retry = retry;
        this.reconnectDelay = reconnectDelay;
        this.retryInterval = retryInterval;
        this.isOffline = isOffline ?? (() => false);
        timer = new Timer(_ => Fire());
    }

    public static bool IsOffline()
    {
        try { return !NetworkInterface.GetIsNetworkAvailable(); }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { return false; }
    }

    void AddressChanged(object sender, EventArgs args) => NetworkMayBeBack();
    void AvailabilityChanged(object sender, NetworkAvailabilityEventArgs args) { if (args.IsAvailable) NetworkMayBeBack(); }

    public void SetFailures(bool any)
    {
        lock (gate)
        {
            if (disposed || waiting == any) return;
            waiting = any;
            if (any) Arm(retryInterval);
            else timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    internal void NetworkMayBeBack()
    {
        lock (gate)
            if (!disposed && waiting) Arm(reconnectDelay);
    }

    void Arm(TimeSpan delay)
    {
        dueAt = Environment.TickCount64 + (long)Math.Ceiling(delay.TotalMilliseconds);
        timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    void Fire()
    {
        lock (gate)
        {
            if (disposed || !waiting) return;
            long remaining = dueAt - Environment.TickCount64;
            if (remaining > 0) { timer.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan); return; }
            Arm(retryInterval);
        }
        if (!isOffline()) retry();
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; timer.Dispose(); }
        if (!subscribed) return;
        NetworkChange.NetworkAddressChanged -= AddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= AvailabilityChanged;
    }
}
