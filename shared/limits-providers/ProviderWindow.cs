using System;

namespace DesktopWidgets.Limits.Providers
{
    // Provider fields before presentation or projection into the telemetry contract.
    // A missing pool or window identity keeps the window visible only in the UI.
    sealed class ProviderWindow
    {
        public string PoolId, WindowId, Name, Model;
        public long? DurationSeconds;
        public double? DurationMinutes, UsedPercent;
        public DateTime? ResetsAt;
        public string TextLine;

        public static bool IsIdle(double? used, DateTime? reset, double? minutes, DateTime now)
        {
            if (used != 0 || !reset.HasValue || !minutes.HasValue) return false;
            double remaining = (reset.Value.ToUniversalTime() - now.ToUniversalTime()).TotalMinutes;
            return Math.Abs(remaining - minutes.Value) <= 10;
        }
    }
}
