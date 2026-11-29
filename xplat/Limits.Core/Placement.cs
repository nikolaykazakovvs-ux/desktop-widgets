using System;
using System.Collections.Generic;

namespace DesktopWidgets.Limits.Core
{
    public readonly struct Rect
    {
        public readonly int X, Y, W, H;
        public Rect(int x, int y, int w, int h) { X = x; Y = y; W = w; H = h; }
        public int Right => X + W;
        public int Bottom => Y + H;
        public long Overlap(Rect o)
        {
            long w = Math.Min(Right, o.Right) - Math.Max(X, o.X), h = Math.Min(Bottom, o.Bottom) - Math.Max(Y, o.Y);
            return w > 0 && h > 0 ? w * h : 0;
        }
        public override string ToString() => $"{X},{Y} {W}x{H}";
    }

    // Размещение карточки на нескольких мониторах (физические пиксели, рабочие области без панели задач/строки меню/Dock).
    // Правила: окно остаётся на мониторе, с которым больше всего пересекается; если монитор отключён и пересечения нет —
    // переносится на основной; всегда целиком внутри рабочей области (если помещается).
    public static class Placement
    {
        // AppKit's desktop units are points on Retina too. Explorer sends physical pixels.
        public static double TrayScale(bool windows, double screenScaling) => windows ? screenScaling : 1;

        public static double CardHeightLimit(int workHeight, double scale) => Math.Max(1, workHeight / scale - 24);

        public static (int Index, double MaxHeight) CardMonitor(Rect? position, IReadOnlyList<Rect> areas,
            int primary, IReadOnlyList<double> scales)
        {
            int index = position.HasValue ? AreaIndex(position.Value, areas, primary) : primary;
            return (index, CardHeightLimit(areas[index].H, scales[index]));
        }

        public static Rect Preview(Rect work, Rect icon, double dipWidth, double dipHeight, double scale)
        {
            int cx = icon.X + icon.W / 2, cy = icon.Y + icon.H / 2;
            int width = (int)Math.Ceiling(dipWidth * scale), height = (int)Math.Ceiling(dipHeight * scale);
            int gap = (int)Math.Ceiling(3 * scale);
            int left = Math.Abs(cx - work.X), right = Math.Abs(cx - work.Right);
            int top = Math.Abs(cy - work.Y), bottom = Math.Abs(cy - work.Bottom);
            int x = cx - width / 2, y = cy - height / 2;
            if (Math.Min(left, right) < Math.Min(top, bottom))
                x = left < right ? icon.Right + gap : icon.X - width - gap;
            else
                y = top < bottom ? icon.Bottom + gap : icon.Y - height - gap;
            return new Rect(Math.Clamp(x, work.X, Math.Max(work.X, work.Right - width)),
                Math.Clamp(y, work.Y, Math.Max(work.Y, work.Bottom - height)), width, height);
        }

        public static int AreaIndex(Rect window, IReadOnlyList<Rect> areas, int primary)
        {
            int best = Math.Clamp(primary, 0, areas.Count - 1);
            long largest = 0;
            for (int i = 0; i < areas.Count; i++)
            {
                long overlap = areas[i].Overlap(window);
                if (overlap > largest) { best = i; largest = overlap; }
            }
            return best;
        }

        public static Rect Fit(Rect window, IReadOnlyList<Rect> workAreas, int primaryIndex, int margin = 8)
        {
            if (workAreas == null || workAreas.Count == 0) return window;
            Rect area = workAreas[AreaIndex(window, workAreas, primaryIndex)];
            int w = Math.Min(window.W, Math.Max(1, area.W - 2 * margin)), h = Math.Min(window.H, Math.Max(1, area.H - 2 * margin));
            int x = Math.Clamp(window.X, area.X + margin, Math.Max(area.X + margin, area.Right - margin - w));
            int y = Math.Clamp(window.Y, area.Y + margin, Math.Max(area.Y + margin, area.Bottom - margin - h));
            return new Rect(x, y, w, h);
        }

        // Позиция по умолчанию: правый верхний угол основного монитора.
        public static Rect Default(int width, int height, IReadOnlyList<Rect> workAreas, int primaryIndex, int margin = 16)
        {
            if (workAreas == null || workAreas.Count == 0) return new Rect(100, 100, width, height);
            var a = workAreas[Math.Clamp(primaryIndex, 0, workAreas.Count - 1)];
            return Fit(new Rect(a.Right - width - margin, a.Y + margin, width, height), workAreas, primaryIndex);
        }
    }
}
