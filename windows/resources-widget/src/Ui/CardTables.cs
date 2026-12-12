using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace ResourcesWidget
{
    // Общее форматирование плашек сетевого подключения для главной карточки и окна «Сеть по дням».
    static class NetUi
    {
        public static string FormatConnectionChip(NetInfo n, State state, DayPeaks today)
        {
            if (n == null) return "Нет сети";
            string kind = !string.IsNullOrEmpty(n.TransportLabel) ? n.TransportLabel : (!string.IsNullOrEmpty(n.Name) ? n.Name : "Сеть");
            string isp = !string.IsNullOrEmpty(n.IspName) ? n.IspName : null;
            if (string.IsNullOrEmpty(isp) && today != null && !string.IsNullOrEmpty(today.Isp))
            {
                bool sameAdapter = (!string.IsNullOrEmpty(n.AdapterGuid) && !string.IsNullOrEmpty(today.AdapterGuid))
                    ? string.Equals(n.AdapterGuid, today.AdapterGuid, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(n.Name, today.Adapter, StringComparison.Ordinal);
                bool sameRoute = !string.IsNullOrEmpty(n.RouteSignature)
                    ? (!string.IsNullOrEmpty(today.IspRouteSignature) && string.Equals(today.IspRouteSignature, n.RouteSignature, StringComparison.Ordinal))
                    : string.IsNullOrEmpty(today.IspRouteSignature);
                if (sameAdapter && sameRoute) isp = today.Isp;
            }
            if (string.IsNullOrEmpty(isp) && state != null && !string.IsNullOrEmpty(state.IspName))
            {
                bool sigMatches = !string.IsNullOrEmpty(n.RouteSignature)
                    ? (!string.IsNullOrEmpty(state.IspSignature) && string.Equals(state.IspSignature, n.RouteSignature, StringComparison.Ordinal))
                    : string.IsNullOrEmpty(state.IspSignature);
                if (sigMatches) isp = state.IspName;
            }
            string speed = n.LinkBps > 0 ? Fmt.LinkSpeed(n.LinkBps) : null;
            string text = kind;
            if (!string.IsNullOrEmpty(isp)) text += " · " + isp;
            if (!string.IsNullOrEmpty(speed)) text += " · " + speed;
            if (n.IsVpn) text += " · +VPN";
            return text;
        }

        public static string FormatDayConnectionChip(DayPeaks d, State state)
        {
            if (d == null) return "Сеть";
            NetTransportKind tk = NetTransportClassifier.FromCode(d.TransportKind);
            string kind = tk != NetTransportKind.Unknown ? NetTransportClassifier.ToLabel(tk) : (!string.IsNullOrEmpty(d.Adapter) ? d.Adapter : "Сеть");
            string isp = !string.IsNullOrEmpty(d.Isp) ? d.Isp : null;
            string speed = d.LinkMax > 0
                ? (d.LinkMin > 0 && d.LinkMin < d.LinkMax ? Fmt.LinkSpeed(d.LinkMin) + "…" + Fmt.LinkSpeed(d.LinkMax) : Fmt.LinkSpeed(d.LinkMax))
                : null;
            string text = kind;
            if (!string.IsNullOrEmpty(isp)) text += " · " + isp;
            if (!string.IsNullOrEmpty(speed)) text += " · " + speed;
            return text;
        }

        // Определяет, нужно ли показать мини-бейдж деградации проводного кабеля (isWarning = true)
        // или компактный мини-бейдж смены вида/скорости подключения (isWarning = false).
        public static bool ResolveChangeBadge(NetInfo n, NetHealth h, State state, List<DayPeaks> history,
            out string badgeText, out string badgeTip, out bool isWarning)
        {
            badgeText = null;
            badgeTip = null;
            isWarning = false;
            if (n == null || n.LinkBps <= 0) return false;

            // 1. Деградация скорости на том же физическом проводном Ethernet-адаптере (по GUID)
            long wiredMax = h != null ? h.WiredLinkMaxSeen : 0;
            if (wiredMax <= 0 && history != null && n.TransportKind == NetTransportKind.WiredEthernet)
            {
                for (int i = 0; i < history.Count; i++)
                {
                    long w = history[i].GetWiredLinkMaxFor(n);
                    if (w > wiredMax)
                        wiredMax = w;
                }
            }
            if (n.TransportKind == NetTransportKind.WiredEthernet && wiredMax > n.LinkBps)
            {
                isWarning = true;
                badgeText = "⚠ ↓ с " + Fmt.LinkSpeed(wiredMax);
                badgeTip = "Падение скорости по кабелю (" + n.Name + ")\n"
                    + "Сейчас: " + Fmt.LinkSpeed(n.LinkBps) + " · ранее на этом адаптере: " + Fmt.LinkSpeed(wiredMax) + "\n"
                    + "Адаптер договорился о меньшей скорости: проверьте разъём RJ-45, кабель и порт роутера.";
                return true;
            }

            // 2. Переключение между разными видами связи / адаптерами (например, Кабель 1 Гбит/с ↔ USB-модем 426 Мбит/с)
            long prevLink = 0;
            string prevLabel = null;
            string changedAt = null;
            string curCode = NetTransportClassifier.ToCode(n.TransportKind);
            string curSig = (n.AdapterGuid ?? n.Name ?? "") + "|" + curCode;

            if (state != null && state.PrevConnLinkBps > 0 && !string.IsNullOrEmpty(state.PrevConnLabel))
            {
                if (state.PrevConnLinkBps != n.LinkBps || (!string.IsNullOrEmpty(state.PrevConnSignature) && state.PrevConnSignature != curSig))
                {
                    prevLink = state.PrevConnLinkBps;
                    prevLabel = state.PrevConnLabel;
                    if (!string.IsNullOrEmpty(state.ConnChangedAtUtc))
                    {
                        DateTime parsed;
                        if (DateTime.TryParse(state.ConnChangedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed))
                            changedAt = parsed.ToLocalTime().ToString("dd.MM в HH:mm");
                    }
                }
            }
            if (prevLink <= 0 && history != null)
            {
                for (int i = 0; i < history.Count; i++)
                {
                    var d = history[i];
                    if (d.LinkMax > 0 && (!string.Equals(d.Adapter, n.Name, StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrEmpty(d.TransportKind) && d.TransportKind != curCode)))
                    {
                        if (d.LinkMax != n.LinkBps)
                        {
                            prevLink = d.LinkMax;
                            NetTransportKind ptk = NetTransportClassifier.FromCode(d.TransportKind);
                            prevLabel = (ptk != NetTransportKind.Unknown ? NetTransportClassifier.ToLabel(ptk) : (d.Adapter ?? "Сеть"))
                                + (!string.IsNullOrEmpty(d.Isp) ? " · " + d.Isp : "")
                                + (!string.IsNullOrEmpty(d.Adapter) ? " (" + d.Adapter + ")" : "");
                            changedAt = d.Day.ToString("dd.MM.yyyy");
                            break;
                        }
                    }
                }
            }

            if (prevLink > 0 && prevLink != n.LinkBps)
            {
                string dir = n.LinkBps < prevLink ? "↓" : "↑";
                badgeText = "⇄ " + dir + " с " + Fmt.LinkSpeed(prevLink);
                string curSummary = (!string.IsNullOrEmpty(n.TransportLabel) ? n.TransportLabel : n.Name)
                    + (!string.IsNullOrEmpty(n.IspName) ? " · " + n.IspName : "")
                    + " (" + n.Name + ", " + Fmt.LinkSpeed(n.LinkBps) + ")";
                badgeTip = "Смена подключения" + (changedAt != null ? " (" + changedAt + ")" : "") + "\n"
                    + "Сейчас: " + curSummary + "\n"
                    + "Ранее: " + prevLabel + ", " + Fmt.LinkSpeed(prevLink) + "\n"
                    + "Используется другой интерфейс связи, это не повреждение кабеля.";
                return true;
            }

            return false;
        }
    }

    // Диски, сеть, процессы.
    sealed partial class Card
    {
        const double LetterW = 28, FreeW = 50, SizeW = 52, RateW = 60, ProcCpuW = 50, ProcMemW = 64;

        TextBlock Caption(string text)
        {
            var tb = Ui.Text(text, 9.5, t.Muted);
            tb.HorizontalAlignment = HorizontalAlignment.Right;
            tb.VerticalAlignment = VerticalAlignment.Bottom;
            return tb;
        }

        TextBlock SectionTitle(string text)
        {
            var tb = Ui.Text(text, 13, t.Text);
            tb.FontWeight = FontWeights.SemiBold;
            tb.Margin = new Thickness(9, 0, 0, 0);
            return tb;
        }

        FrameworkElement Disks(Sample s)
        {
            var panel = new StackPanel();
            bool full = !state.Compact;
            var head = DiskColumns(full, Ui.Auto);
            head.Children.Add(Ui.Badge(Glyph.Disk, t.Disk));
            head.Children.Add(Ui.At(SectionTitle("Диски"), 1));
            head.Children.Add(Ui.At(Caption("свободно"), 2));
            head.Children.Add(Ui.At(Caption("объём"), 3));
            if (full)
            {
                head.Children.Add(Ui.At(Caption("чтение"), 4));
                head.Children.Add(Ui.At(Caption("запись"), 5));
            }
            panel.Children.Add(head);

            foreach (var d in s.Disks)
            {
                string letter = d.Letter;
                var row = DiskColumns(full, Ui.Px(LetterW));
                row.Margin = new Thickness(0, 8, 0, 0);
                row.Background = Brushes.Transparent;   // подсказка по всей строке
                var chip = Ui.Chip(letter, t);
                chip.MinWidth = 24;
                row.Children.Add(chip);
                var meter = new Meter(t) { Margin = new Thickness(2, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(Ui.At(meter, 1));
                var free = Ui.Number(11.5, t.Text, false);
                free.HorizontalAlignment = HorizontalAlignment.Right;
                row.Children.Add(Ui.At(free, 2));
                var size = Ui.Number(11.5, t.Text2, false);
                size.HorizontalAlignment = HorizontalAlignment.Right;
                row.Children.Add(Ui.At(size, 3));
                TextBlock read = null, write = null;
                if (full)
                {
                    read = Ui.Number(11, t.Muted, false);
                    read.HorizontalAlignment = HorizontalAlignment.Right;
                    write = Ui.Number(11, t.Muted, false);
                    write.HorizontalAlignment = HorizontalAlignment.Right;
                    row.Children.Add(Ui.At(read, 4));
                    row.Children.Add(Ui.At(write, 5));
                }
                var tip = Ui.Tip(row, null, tipStyle);
                panel.Children.Add(row);

                updaters.Add(x =>
                {
                    DiskInfo di = null;
                    foreach (var k in x.Disks) if (k.Letter == letter) { di = k; break; }
                    if (di == null) return;
                    meter.Set(di.Percent, t.Level(di.Percent, 85, 95, t.Disk));
                    free.Text = Fmt.Size(di.Free);
                    free.Foreground = Level(di.Percent, 85, 95);
                    size.Text = Fmt.Size(di.Total);
                    if (read != null)
                    {
                        read.Text = Fmt.Rate(di.ReadBps);
                        read.Foreground = di.ReadBps >= 1024 ? t.Text : t.Muted;
                        write.Text = Fmt.Rate(di.WriteBps);
                        write.Foreground = di.WriteBps >= 1024 ? t.Text : t.Muted;
                    }
                    tip.Content = (di.Letter + " " + (di.Label ?? "")).Trim()
                        + "\nзанято " + Fmt.SizePair(di.Used, di.Total) + " (" + Fmt.Percent(di.Percent) + ")"
                        + "\nчтение " + Fmt.Rate(di.ReadBps) + " · запись " + Fmt.Rate(di.WriteBps)
                        + "\nактивность " + Fmt.Percent(di.Active);
                });
            }

            // итог по всем показанным дискам: общая полоса занятого места и итоговая строка
            var totalRow = Ui.Columns(Ui.Px(LetterW), Ui.Star, Ui.Auto);
            totalRow.Margin = new Thickness(0, 10, 0, 0);
            var allChip = Ui.Chip("все", t);
            allChip.MinWidth = 24;
            totalRow.Children.Add(allChip);
            var totalMeter = new Meter(t) { Margin = new Thickness(2, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            totalRow.Children.Add(Ui.At(totalMeter, 1));
            var totalPct = Ui.Number(11.5, t.Text, false);
            totalRow.Children.Add(Ui.At(totalPct, 2));
            panel.Children.Add(totalRow);
            var sum = Ui.Small(t.Muted, new Thickness(0, 6, 0, 0));
            panel.Children.Add(sum);
            updaters.Add(x =>
            {
                long total = 0, freeSum = 0;
                foreach (var k in x.Disks)
                {
                    total += k.Total;
                    freeSum += k.Free;
                }
                if (total <= 0) return;
                double used = 100.0 * (total - freeSum) / total;
                totalMeter.Set(used, t.Level(used, 85, 95, t.Disk));
                totalPct.Text = "занято " + Fmt.Percent(used);
                totalPct.Foreground = Level(used, 85, 95);
                sum.Text = "всего " + Fmt.Size(total) + " · занято " + Fmt.Size(total - freeSum)
                    + " · свободно " + Fmt.Size(freeSum) + " (" + Fmt.Percent(100.0 * freeSum / total) + ")";
            });
            return panel;
        }

        // Колонки таблицы дисков: буква (или значок в заголовке), полоса, свободно, объём, чтение, запись.
        static Grid DiskColumns(bool full, GridLength first)
        {
            return full
                ? Ui.Columns(first, Ui.Star, Ui.Px(FreeW), Ui.Px(SizeW), Ui.Px(RateW), Ui.Px(RateW))
                : Ui.Columns(first, Ui.Star, Ui.Px(FreeW), Ui.Px(SizeW));
        }

        FrameworkElement networkPanel;   // раздел «Сеть»: к нему привязано окно журнала

        FrameworkElement Network(Sample s)
        {
            var panel = new StackPanel();
            networkPanel = panel;

            // Шапка раздела «Сеть»: значок, заголовок, плашка «Вид связи · Провайдер · Скорость»,
            // компактный мини-бейдж смены/деградации подключения и текущий пинг справа.
            var head = Ui.Columns(Ui.Auto, Ui.Auto, Ui.Star, Ui.Auto);
            head.Children.Add(Ui.Badge(Glyph.Network, t.NetDown));
            var titleTb = new TextBlock { Text = "Сеть", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = t.Text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            head.Children.Add(Ui.At(titleTb, 1));

            var chipsWrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) };
            var connText = new TextBlock { FontSize = 9.2, FontWeight = FontWeights.SemiBold, Foreground = t.ChipText, TextTrimming = TextTrimming.CharacterEllipsis };
            var connChip = new Border { Background = t.ChipBg, CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1, 5, 1), Margin = new Thickness(0, 1, 4, 1), VerticalAlignment = VerticalAlignment.Center, Child = connText };
            var connTip = Ui.Tip(connChip, null, tipStyle);
            chipsWrap.Children.Add(connChip);

            var changeText = new TextBlock { FontSize = 9.2, FontWeight = FontWeights.SemiBold, Foreground = t.ChipText, TextTrimming = TextTrimming.CharacterEllipsis };
            var changeChip = new Border { Background = t.ChipBg, BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent, CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 0, 4, 1), Margin = new Thickness(0, 1, 0, 1), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, Child = changeText };
            var changeTip = Ui.Tip(changeChip, null, tipStyle);
            chipsWrap.Children.Add(changeChip);

            head.Children.Add(Ui.At(chipsWrap, 2));

            var ping = Ui.Number(13, t.Text, true);
            ping.FontFamily = Ui.DisplayFont;
            ping.Background = Brushes.Transparent;
            var pingTip = Ui.Tip(ping, null, tipStyle);
            head.Children.Add(Ui.At(ping, 3));
            panel.Children.Add(head);

            // Один ряд: слева скорости сейчас, справа пики за сегодня — получение и отдача в одном стиле.
            // Пики — в плашке-кнопке с надписью «Подробно ›»: она открывает журнал сети по дням.
            var speeds = Ui.Columns(Ui.Px(148), Ui.Star);
            speeds.Margin = new Thickness(0, 6, 0, 0);
            string window = cfg.HistorySeconds + Fmt.Nbsp + "с";
            var now = SpeedPair();
            var nowCell = new StackPanel { Margin = new Thickness(0, 5, 6, 5), VerticalAlignment = VerticalAlignment.Top };
            nowCell.Children.Add(SpeedCaption("сейчас"));
            nowCell.Children.Add(now.Root);
            now.Tip = Ui.Tip(now.Root, null, tipStyle);
            speeds.Children.Add(nowCell);

            var peaks = SpeedPair();
            var peakHead = Ui.Columns(Ui.Star, Ui.Auto);
            peakHead.Children.Add(SpeedCaption("пик сегодня"));
            var more = new TextBlock { Text = "Подробно ›", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Theme.B(t.Info), Margin = new Thickness(6, 0, 0, 2), VerticalAlignment = VerticalAlignment.Bottom };
            peakHead.Children.Add(Ui.At(more, 1));
            var peakCell = new StackPanel();
            peakCell.Children.Add(peakHead);
            peakCell.Children.Add(peaks.Root);
            var peakButton = Ui.PanelButton(peakCell, t);
            peakButton.Click += (o, e) => OpenJournal();
            System.Windows.Automation.AutomationProperties.SetName(peakButton, "Журнал сети");
            peaks.Tip = Ui.Tip(peakButton, null, tipStyle);
            speeds.Children.Add(Ui.At(peakButton, 1));
            panel.Children.Add(speeds);

            // Компактная строка встроенного замера скорости (Speedtest): видна и в полном, и в компактном режиме.
            var testRow = Ui.Columns(Ui.Star, Ui.Auto);
            testRow.Margin = new Thickness(0, 5, 0, 0);
            var testStatus = Ui.Small(t.Muted, new Thickness(0, 0, 6, 0));
            testStatus.VerticalAlignment = VerticalAlignment.Center;
            testStatus.Background = Brushes.Transparent;
            var testStatusTip = Ui.Tip(testStatus, null, tipStyle);
            testRow.Children.Add(testStatus);

            var testBtn = Ui.ChipButton("⚡ Замер");
            var testBtnText = (TextBlock)testBtn.Content;
            testBtnText.FontSize = 9.5;
            testBtn.Background = t.ChipBg;
            var testBtnTip = Ui.Tip(testBtn, null, tipStyle);
            NetInfo latestNet = s.Net;
            testBtn.Click += (o, e) =>
            {
                if (SpeedtestRunner.IsActive)
                {
                    SpeedtestRunner.Default.Cancel();
                }
                else
                {
                    var j = act.Journal != null ? act.Journal() : null;
                    SpeedtestRunner.Default.Start(latestNet, state, j);
                }
            };
            testRow.Children.Add(Ui.At(testBtn, 1));
            panel.Children.Add(testRow);

            Sparkline spark = null;
            TextBlock totals = null, scale = null, day = null;
            ToolTip sparkTip = null;
            if (!state.Compact)
            {
                spark = new Sparkline(t, t.NetDown, t.NetUp, cfg.HistoryPoints) { Height = 36, Margin = new Thickness(0, 7, 0, 0), MarkPeaks = true };
                panel.Children.Add(spark);
                sparkTip = Ui.Tip(spark, null, tipStyle);
                var foot = Ui.Columns(Ui.Star, Ui.Auto);
                foot.Margin = new Thickness(0, 6, 0, 0);
                totals = Ui.Small(t.Muted, new Thickness(0));
                scale = Ui.Small(t.Muted, new Thickness(8, 0, 0, 0));
                foot.Children.Add(totals);
                foot.Children.Add(Ui.At(scale, 1));
                panel.Children.Add(foot);
                day = Ui.Small(t.Muted, new Thickness(0, 2, 0, 0));
                panel.Children.Add(day);
                Ui.Tip(totals, "Сколько принято и отправлено по текущему активному адаптеру", tipStyle);
                Ui.Tip(scale, "Верх шкалы графика", tipStyle);
                Ui.Tip(day, "Трафик, реальные обрывы и просадки пинга за сегодня. Подробно — журнал: щелчок по «пик сегодня»", tipStyle);
            }

            string shownPingTip = null, shownSparkTip = null, shownConnTip = null, shownChangeTip = null, shownTestTip = null;
            List<DayPeaks> cachedDays = null;
            DateTime cachedDaysAt = DateTime.MinValue;

            updaters.Add(x =>
            {
                var n = x.Net;
                latestNet = n;
                if (n == null) return;
                var td = n.Today;
                var h = n.Health;

                // 1. Плашка подключения (вид связи · провайдер · скорость)
                connText.Text = NetUi.FormatConnectionChip(n, state, td);
                string ct = !string.IsNullOrEmpty(n.TransportTip) ? n.TransportTip : (n.Name ?? "Сеть");
                if (ct != shownConnTip) { shownConnTip = ct; connTip.Content = ct; }

                // 2. Мини-бейдж смены вида/скорости подключения или деградации кабеля
                if ((DateTime.UtcNow - cachedDaysAt).TotalSeconds >= 15 && act.Journal != null)
                {
                    var j = act.Journal();
                    if (j != null) cachedDays = j.Snapshot();
                    cachedDaysAt = DateTime.UtcNow;
                }
                string bText, bTip;
                bool bWarn;
                if (NetUi.ResolveChangeBadge(n, h, state, cachedDays, out bText, out bTip, out bWarn))
                {
                    changeChip.Visibility = Visibility.Visible;
                    changeText.Text = bText;
                    changeText.Foreground = bWarn ? warnBrush : t.Text2;
                    changeChip.Background = bWarn ? Theme.B(Theme.Alpha(t.Warn, 0.16)) : t.ChipBg;
                    changeChip.BorderBrush = bWarn ? Theme.B(Theme.Alpha(t.Warn, 0.45)) : Brushes.Transparent;
                    if (bTip != shownChangeTip) { shownChangeTip = bTip; changeTip.Content = bTip; }
                }
                else
                {
                    changeChip.Visibility = Visibility.Collapsed;
                }

                // 3. Скорости сейчас и пик за сегодня
                now.Set(n.DownBps, n.UpBps, cfg.NetworkBits, "Сейчас");
                if (td != null)
                    peaks.Set(td.Down, td.Up, cfg.NetworkBits, "Наибольшая скорость приложений сегодня (с 00:00)", td.DownAt, td.UpAt, "\nЩелчок — журнал сети по дням");

                // 4. Пинг
                string pt;
                if (h == null || !h.PingOn)
                {
                    ping.Text = "";
                    pt = null;
                }
                else
                {
                    if (h.Ongoing != null && h.Ongoing.Kind == "internet") { ping.Text = "нет связи"; ping.Foreground = dangerBrush; }
                    else if (h.PingMs.HasValue) { ping.Text = Fmt.Num(h.PingMs.Value, 0) + Fmt.Nbsp + "мс"; ping.Foreground = h.PingMs.Value > cfg.PingWarnMs ? warnBrush : t.Text; }
                    else { ping.Text = "—" + Fmt.Nbsp + "мс"; ping.Foreground = t.Muted; }
                    pt = "Пинг до интернета (" + h.PingHost + "): " + (h.PingMs.HasValue ? Fmt.Num(h.PingMs.Value, 0) + " мс" : "нет ответа")
                        + (h.Gateway != null ? "\nдо роутера (" + h.Gateway + "): " + (h.GatewayMs.HasValue ? Fmt.Num(h.GatewayMs.Value, 0) + " мс" : "нет ответа") : "")
                        + (h.Ongoing != null ? "\n" + h.Ongoing.Text : "")
                        + "\nОбрывы и высокий пинг записываются в журнал сети";
                }
                if (pt != shownPingTip) { shownPingTip = pt; pingTip.Content = pt; }

                // 5. Строка и кнопка замера скорости (Speedtest)
                UpdateSpeedtestRow(n, td, testStatus, testStatusTip, testBtnText, testBtnTip, ref shownTestTip);

                if (spark == null) return;
                double top = NiceScale(Math.Max(n.PeakDown, n.PeakUp), cfg.NetworkBits);
                spark.Set(x.NetDownHistory, x.NetUpHistory, top);
                string st = "Скорость за последние " + window + "; точки — пики:\nполучение " + Fmt.NetRate(n.PeakDown, cfg.NetworkBits)
                    + "\nотдача " + Fmt.NetRate(n.PeakUp, cfg.NetworkBits);
                if (st != shownSparkTip) { shownSparkTip = st; sparkTip.Content = st; }
                scale.Text = "шкала " + (cfg.NetworkBits ? Fmt.LinkSpeed((long)Math.Round(top * 8)) : Fmt.Rate(top));
                totals.Text = "всего ↓" + Fmt.Nbsp + Fmt.Size(n.TotalDown) + " · ↑" + Fmt.Nbsp + Fmt.Size(n.TotalUp);
                if (td != null)
                {
                    day.Inlines.Clear();
                    day.Inlines.Add(new Run("сегодня ↓" + Fmt.Nbsp + Fmt.Size(td.BytesDown) + " · ↑" + Fmt.Nbsp + Fmt.Size(td.BytesUp) + " · "));
                    int outages = td.RealOutages;
                    int lags = td.Lags;
                    if (h != null && h.Ongoing != null)
                    {
                        day.Inlines.Add(new Run("сейчас: " + h.Ongoing.Text.ToLowerInvariant()) { Foreground = h.Ongoing.Kind == "lag" ? warnBrush : dangerBrush });
                    }
                    else if (outages > 0)
                    {
                        day.Inlines.Add(new Run(outages + Fmt.Nbsp + Fmt.Plural(outages, "обрыв", "обрыва", "обрывов")) { Foreground = dangerBrush });
                        if (lags > 0)
                            day.Inlines.Add(new Run(" · " + lags + Fmt.Nbsp + Fmt.Plural(lags, "просадка", "просадки", "просадок") + " пинга") { Foreground = warnBrush });
                    }
                    else if (lags > 0)
                    {
                        day.Inlines.Add(new Run("без обрывов · " + lags + Fmt.Nbsp + Fmt.Plural(lags, "просадка", "просадки", "просадок") + " пинга") { Foreground = warnBrush });
                    }
                    else
                    {
                        day.Inlines.Add(new Run(h != null && h.PingOn ? "без обрывов" : "пинг выключен"));
                    }
                }
            });
            return panel;
        }

        void UpdateSpeedtestRow(NetInfo n, DayPeaks td, TextBlock status, ToolTip statusTip, TextBlock btnText, ToolTip btnTip, ref string shownTip)
        {
            var snap = SpeedtestRunner.Default.Snapshot();
            status.Inlines.Clear();

            if (snap.IsRunning)
            {
                btnText.Text = "✕ Стоп";
                btnText.Foreground = dangerBrush;
                btnTip.Content = "Остановить замер скорости немедленно";
                if (snap.Phase == SpeedtestPhase.Ping)
                {
                    status.Inlines.Add(new Run("⚡ Замер пинга и джиттера…") { Foreground = Theme.B(t.Info) });
                }
                else if (snap.Phase == SpeedtestPhase.Download)
                {
                    string spd = snap.DownBps > 0 ? Fmt.NetRate(snap.DownBps, cfg.NetworkBits) : "…";
                    status.Inlines.Add(new Run("⚡ Получение: " + spd) { Foreground = Theme.B(t.NetDown), FontWeight = FontWeights.SemiBold });
                }
                else
                {
                    string spd = snap.UpBps > 0 ? Fmt.NetRate(snap.UpBps, cfg.NetworkBits) : "…";
                    status.Inlines.Add(new Run("⚡ Отдача: " + spd) { Foreground = Theme.B(t.NetUp), FontWeight = FontWeights.SemiBold });
                }
                string runTip = "Идёт многопоточный потоковый замер скорости через Cloudflare.\nЩелкните «✕ Стоп» для мгновенной отмены.";
                if (runTip != shownTip) { shownTip = runTip; statusTip.Content = runTip; }
                return;
            }

            if (snap.Phase == SpeedtestPhase.Cancelled)
            {
                btnText.Text = "⚡ Замер";
                btnText.Foreground = Theme.B(t.Info);
                btnTip.Content = "Запустить встроенный замер скорости";
                string stopText = snap.DownBps > 0
                    ? "⚡ Замер остановлен (↓" + Fmt.Nbsp + Fmt.NetRate(snap.DownBps, cfg.NetworkBits) + ")"
                    : "⚡ Замер остановлен";
                status.Inlines.Add(new Run(stopText) { Foreground = t.Muted });
                string cancelTip = "Замер скорости был остановлен пользователем"
                    + (snap.DownBps > 0 ? "\nЧастичный результат получения: " + Fmt.NetRate(snap.DownBps, cfg.NetworkBits) : "")
                    + (snap.UsedMb > 0 ? "\nТрафик теста: " + Fmt.Num(snap.UsedMb, 1) + " МБ" : "");
                if (cancelTip != shownTip) { shownTip = cancelTip; statusTip.Content = cancelTip; }
                return;
            }
            if (snap.Phase == SpeedtestPhase.Error)
            {
                btnText.Text = "⚡ Повтор";
                btnText.Foreground = Theme.B(t.Info);
                btnTip.Content = "Повторить замер скорости";
                string errText = string.IsNullOrEmpty(snap.Error)
                    ? "Ошибка замера"
                    : (snap.Error.IndexOf("ошибк", StringComparison.OrdinalIgnoreCase) >= 0 ? snap.Error : "Ошибка замера: " + snap.Error);
                status.Inlines.Add(new Run("⚡ " + errText) { Foreground = warnBrush });
                string errTip = (snap.Error ?? "Ошибка замера скорости")
                    + "\nЩелкните «⚡ Повтор», чтобы попробовать снова.";
                if (errTip != shownTip) { shownTip = errTip; statusTip.Content = errTip; }
                return;
            }

            double dl = snap.DownBps > 0 ? snap.DownBps : (td != null ? td.TestDown : 0);
            double ul = snap.UpBps > 0 ? snap.UpBps : (td != null ? td.TestUp : 0);
            double pm = snap.PingMs > 0 ? snap.PingMs : (td != null ? td.TestPingMs : 0);
            DateTime at = snap.CompletedAt != default(DateTime) ? snap.CompletedAt : (td != null ? td.TestAt : DateTime.MinValue);

            if (dl > 0 || ul > 0)
            {
                btnText.Text = "⚡ Замер ↻";
                btnText.Foreground = Theme.B(t.Info);
                btnTip.Content = "Запустить новый замер скорости (Cloudflare)";
                var p = Fmt.NetPair(dl, ul, cfg.NetworkBits);
                status.Inlines.Add(new Run("⚡ Замер: ") { Foreground = t.Muted });
                status.Inlines.Add(new Run("↓" + Fmt.Nbsp + p[0]) { Foreground = t.Text, FontWeight = FontWeights.SemiBold });
                status.Inlines.Add(new Run("  ↑" + Fmt.Nbsp + p[1] + Fmt.Nbsp + p[2]) { Foreground = t.Text, FontWeight = FontWeights.SemiBold });
                if (pm > 0)
                    status.Inlines.Add(new Run(" · " + Fmt.Num(pm, 0) + Fmt.Nbsp + "мс") { Foreground = t.Muted });

                string doneTip = "Результат замера скорости"
                    + (at != default(DateTime) && at.Year > 2000 ? " (" + at.ToString("dd.MM в HH:mm") + ")" : "")
                    + (!string.IsNullOrEmpty(snap.Label) ? "\nПодключение: " + snap.Label : "")
                    + "\nПолучение: " + Fmt.NetRate(dl, cfg.NetworkBits) + " (" + Fmt.Rate(dl) + ")"
                    + "\nОтдача: " + Fmt.NetRate(ul, cfg.NetworkBits) + " (" + Fmt.Rate(ul) + ")"
                    + (pm > 0 ? "\nПинг: " + Fmt.Num(pm, 0) + " мс" + (snap.JitterMs > 0 ? " · джиттер " + Fmt.Num(snap.JitterMs, 1) + " мс" : "") : "")
                    + (snap.UsedMb > 0 ? "\nТрафик теста: " + Fmt.Num(snap.UsedMb, 1) + " МБ" : "");
                if (doneTip != shownTip) { shownTip = doneTip; statusTip.Content = doneTip; }
                return;
            }

            btnText.Text = "⚡ Замер";
            btnText.Foreground = Theme.B(t.Info);
            string idleTip = "Проверить реальную пропускную способность канала (Cloudflare):\n"
                + "• получение, отдача, пинг и джиттер\n"
                + "• многопоточный потоковый замер с мгновенной остановкой";
            btnTip.Content = idleTip;
            status.Inlines.Add(new Run("Проверка скорости · Cloudflare") { Foreground = t.Muted });
            if (idleTip != shownTip) { shownTip = idleTip; statusTip.Content = idleTip; }
        }

        // Журнал сети — отдельное плавающее окно (JournalWindow); первый раз — рядом с карточкой у раздела «Сеть».
        void OpenJournal()
        {
            if (act.Journal == null) return;
            var journal = act.Journal();
            if (journal == null) return;
            JournalWindow.Open(t, cfg, state, journal, NetworkAnchor, Window.GetWindow(Root));
        }

        // Экранные координаты карточки и раздела «Сеть»: PointToScreen даёт пиксели, окну нужны независимые единицы — делим на DPI.
        JournalAnchor NetworkAnchor()
        {
            var section = networkPanel;
            if (section == null || Root == null || PresentationSource.FromVisual(section) == null) return null;
            var dpi = VisualTreeHelper.GetDpi(section);
            double sx = dpi.DpiScaleX, sy = dpi.DpiScaleY;
            double gapAbove = Gap * state.Scale;   // разделитель над разделом
            Point secTop = section.PointToScreen(new Point(0, 0));
            Point secBottom = section.PointToScreen(new Point(0, section.ActualHeight));
            Point cardLeft = Root.PointToScreen(new Point(0, 0));
            Point cardRight = Root.PointToScreen(new Point(Root.ActualWidth, 0));
            var wa = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)cardLeft.X, (int)secTop.Y)).WorkingArea;
            return new JournalAnchor
            {
                CardLeft = cardLeft.X / sx,
                CardRight = cardRight.X / sx,
                SectionTop = secTop.Y / sy - gapAbove,
                SectionBottom = secBottom.Y / sy + gapAbove,
                Area = new Rect(wa.Left / sx, wa.Top / sy, wa.Width / sx, wa.Height / sy),
            };
        }

        // Подпись над значениями («сейчас», «пик сегодня»), как подписи колонок у дисков.
        TextBlock SpeedCaption(string text)
        {
            var tb = Ui.Text(text, 9.5, t.Muted);
            tb.Margin = new Thickness(1, 0, 0, 2);
            return tb;
        }

        // «↓ 32,1  ↑ 14,8 Кбит/с»: цветные стрелки, числа и общая единица.
        sealed class SpeedPairView
        {
            public FrameworkElement Root;
            public TextBlock Down, Up, Unit;
            public ToolTip Tip;
            string shownTip;

            public void Set(double down, double up, bool bits, string what)
            {
                Set(down, up, bits, what, null, null, null);
            }

            public void Set(double down, double up, bool bits, string what, DateTime? downAt, DateTime? upAt, string tail)
            {
                var p = Fmt.NetPair(down, up, bits);
                Down.Text = p[0];
                Up.Text = p[1];
                Unit.Text = p[2];
                string tip = what + "\nполучение " + Fmt.NetRate(down, bits) + At(down, downAt) + "\nотдача " + Fmt.NetRate(up, bits) + At(up, upAt) + (tail ?? "");
                if (tip != shownTip)
                {
                    shownTip = tip;
                    Tip.Content = tip;
                }
            }

            static string At(double v, DateTime? at)
            {
                return v > 0 && at.HasValue ? " в" + Fmt.Nbsp + at.Value.ToString("HH:mm:ss") : "";
            }
        }

        SpeedPairView SpeedPair()
        {
            var v = new SpeedPairView();
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent };
            sp.Children.Add(Arrow(Glyph.Down, t.NetDown, 0));
            v.Down = Ui.Number(13, t.Text, true);
            sp.Children.Add(v.Down);
            sp.Children.Add(Arrow(Glyph.Up, t.NetUp, 10));
            v.Up = Ui.Number(13, t.Text, true);
            sp.Children.Add(v.Up);
            v.Unit = Ui.Text("", 11, t.Text2);
            v.Unit.VerticalAlignment = VerticalAlignment.Bottom;
            v.Unit.Margin = new Thickness(4, 0, 0, 1);
            sp.Children.Add(v.Unit);
            v.Root = sp;
            return v;
        }

        static TextBlock Arrow(string glyph, Color color, double left)
        {
            return new TextBlock { Text = glyph, FontFamily = Ui.IconFont, FontSize = 11, Foreground = Theme.B(color), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(left + 1, 1, 5, 0) };
        }

        // Верх шкалы: ближайшее сверху значение ряда 1-2-5 (в битах или байтах), не меньше 1 Мбит/с (128 КБ/с).
        public static double NiceScale(double bytesPerSecond, bool bits)
        {
            double unit = bits ? 1.0 / 8 : 1;              // сколько байт в единице шкалы
            double v = Math.Max(bytesPerSecond / unit, bits ? 1e6 : 128 * 1024);
            double p = Math.Pow(bits ? 10 : 2, Math.Floor(Math.Log(v, bits ? 10 : 2)));
            double[] steps = bits ? new[] { 1.0, 2, 5, 10 } : new[] { 1.0, 2 };
            foreach (var k in steps)
                if (k * p >= v) return k * p * unit;
            return 10 * p * unit;
        }

        sealed class ProcRow
        {
            public TextBlock Name, Cpu, Mem;
            public string Shown;   // имя и число копий, которые сейчас в строке
        }

        FrameworkElement Processes(Sample s)
        {
            var panel = new StackPanel();
            var head = Ui.Columns(Ui.Auto, Ui.Star, Ui.Px(ProcCpuW), Ui.Px(ProcMemW));
            head.Children.Add(Ui.Badge(Glyph.Processes, t.Process));
            var title = SectionTitle("Процессы");
            head.Children.Add(Ui.At(title, 1));
            Ui.Tip(title, "Процессы с одинаковым именем сложены.\nЦП — доля всей мощности процессора, память — частный рабочий набор.", tipStyle);
            var byCpu = Ui.ChipButton("ЦП");
            var byMem = Ui.ChipButton("Память");
            byCpu.Click += (o, e) => { if (act.Sort != null) act.Sort("cpu"); };
            byMem.Click += (o, e) => { if (act.Sort != null) act.Sort("memory"); };
            Ui.Tip(byCpu, "Сортировать по загрузке процессора", tipStyle);
            Ui.Tip(byMem, "Сортировать по памяти", tipStyle);
            head.Children.Add(Ui.At(byCpu, 2));
            head.Children.Add(Ui.At(byMem, 3));
            panel.Children.Add(head);

            var rows = new List<ProcRow>();
            for (int i = 0; i < cfg.TopProcesses; i++)
            {
                var g = Ui.Columns(Ui.Star, Ui.Px(ProcCpuW), Ui.Px(ProcMemW));
                g.Margin = new Thickness(0, i == 0 ? 8 : 5, 0, 0);
                var r = new ProcRow();
                r.Name = Ui.Text("", 11.5, t.Text);
                r.Name.TextTrimming = TextTrimming.CharacterEllipsis;
                r.Cpu = Ui.Number(11.5, t.Text, false);
                r.Cpu.HorizontalAlignment = HorizontalAlignment.Right;
                r.Mem = Ui.Number(11.5, t.Text2, false);
                r.Mem.HorizontalAlignment = HorizontalAlignment.Right;
                g.Children.Add(r.Name);
                g.Children.Add(Ui.At(r.Cpu, 1));
                g.Children.Add(Ui.At(r.Mem, 2));
                panel.Children.Add(g);
                rows.Add(r);
            }

            updaters.Add(x =>
            {
                bool cpu = state.ProcessSort != "memory";
                byCpu.Background = cpu ? t.ChipBg : Brushes.Transparent;
                byCpu.Foreground = cpu ? t.Text : t.Muted;
                byMem.Background = cpu ? Brushes.Transparent : t.ChipBg;
                byMem.Foreground = cpu ? t.Muted : t.Text;
                var list = x.Procs;
                for (int i = 0; i < rows.Count; i++)
                {
                    var r = rows[i];
                    var p = list != null && i < list.Count ? list[i] : null;
                    string shown = p == null ? "" : p.Name + "\n" + p.Count;
                    if (shown != r.Shown)
                    {
                        r.Shown = shown;
                        r.Name.Inlines.Clear();
                        if (p != null)
                        {
                            r.Name.Inlines.Add(new Run(p.Name));
                            if (p.Count > 1) r.Name.Inlines.Add(new Run(Fmt.Nbsp + "×" + p.Count) { Foreground = t.Muted, FontSize = 10.5 });
                        }
                    }
                    if (p == null)
                    {
                        r.Cpu.Text = "";
                        r.Mem.Text = "";
                        continue;
                    }
                    r.Cpu.Text = Fmt.SharePercent(p.Cpu);
                    r.Cpu.Foreground = p.Cpu < 0.05 ? t.Muted : t.Text;
                    r.Mem.Text = Fmt.Size(p.Memory);
                }
            });
            return panel;
        }
    }
}
