using System.Collections.Generic;

namespace DesktopWidgets.Limits.Menu
{
    public enum WidgetCommand
    {
        Separator, ShowHide, Refresh, AlwaysOnTop, LockPosition, Compact, ResetOrder, Theme,
        Subscriptions, Settings, OpenPage,
        Opacity, OpacityLess, OpacityMore, Scale, ScaleLess, ScaleMore,
        LaunchAtLogin, Updates, CheckUpdate, InstallUpdate, ArchiveUpdate, CheckAutomatically, InstallAutomatically, UpdateStatus,
        OpenConfig, OpenFolder, Quit, AppVersion
    }

    public sealed class WidgetMenuEntry
    {
        public readonly WidgetCommand Command;
        public readonly string Label;
        public readonly WidgetMenuEntry[] Children;
        // Stepper: «Название  [−] 95 %  [+]» в одной строке; Children — команды «меньше» и «больше».
        // Меню, которое умеет только текст (трей Windows, строка меню macOS), показывает их двумя строками.
        public readonly bool Stepper;
        public readonly string Argument;   // OpenPage: адрес страницы

        internal WidgetMenuEntry(WidgetCommand command, string label, bool stepper, string argument, params WidgetMenuEntry[] children)
        {
            Command = command;
            Label = label;
            Stepper = stepper;
            Argument = argument;
            Children = children;
        }
    }

    // Плоское меню «Лимитов» 1.1: всё частое — на первом уровне, прозрачность и размер — кнопками «− / +» в строке,
    // единственное подменю — «Обновления». Его рисуют и WPF-виджет, и Avalonia-виджет (карточка и трей).
    public static class WidgetMenu
    {
        // updateAvailable / hasCustomOrder / hasUpdateError управляют только компактным меню (connections == true);
        // классический режим (connections == false) их не читает и остаётся прежним.
        public static WidgetMenuEntry[] Build(bool fromTray, bool cardVisible, bool supportsLaunchAtLogin, bool supportsUpdates = false,
            bool connections = false, IEnumerable<KeyValuePair<string, string>> pages = null,
            bool updateAvailable = false, bool hasCustomOrder = true, bool hasUpdateError = false)
        {
            if (connections)
                return BuildCompact(fromTray, cardVisible, supportsLaunchAtLogin, supportsUpdates, updateAvailable, hasCustomOrder, hasUpdateError);
            var rows = new List<WidgetMenuEntry>();
            if (fromTray)
            {
                rows.Add(Item(WidgetCommand.ShowHide, cardVisible ? "Скрыть виджет" : "Показать виджет"));
                rows.Add(Separator());
            }
            rows.Add(Item(WidgetCommand.Refresh, "Обновить сейчас"));
            rows.Add(Separator());
            rows.Add(Item(WidgetCommand.AlwaysOnTop, "Всегда поверх окон"));
            rows.Add(Item(WidgetCommand.LockPosition, "Зафиксировать положение"));
            rows.Add(Item(WidgetCommand.Compact, "Компактный вид"));
            rows.Add(Item(WidgetCommand.ResetOrder, "Сбросить порядок карточек"));
            rows.Add(Item(WidgetCommand.Theme, "Тема"));
            if (connections)
                rows.Add(Item(WidgetCommand.Subscriptions, "Подключения и подписки…"));
            else
            {
                rows.Add(Item(WidgetCommand.Subscriptions, "Подписки…"));
                rows.Add(Item(WidgetCommand.Settings, "Настройки…"));
            }

            bool first = true;
            if (pages != null)
                foreach (var page in pages)
                {
                    if (string.IsNullOrEmpty(page.Value)) continue;
                    if (first) rows.Add(Separator());
                    first = false;
                    rows.Add(new WidgetMenuEntry(WidgetCommand.OpenPage, page.Key, false, page.Value));
                }

            rows.Add(Separator());
            rows.Add(Stepper(WidgetCommand.Opacity, "Непрозрачность фона", WidgetCommand.OpacityLess, WidgetCommand.OpacityMore));
            rows.Add(Stepper(WidgetCommand.Scale, "Размер", WidgetCommand.ScaleLess, WidgetCommand.ScaleMore));
            rows.Add(Separator());
            if (supportsLaunchAtLogin)
                rows.Add(Item(WidgetCommand.LaunchAtLogin, "Запускать при входе в систему"));
            if (supportsUpdates)
                rows.Add(Item(WidgetCommand.Updates, "Обновления",
                    Item(WidgetCommand.CheckUpdate, "Проверить обновления"),
                    Item(WidgetCommand.InstallUpdate, "Установить обновление"),
                    Item(WidgetCommand.ArchiveUpdate, "Обновить из архива…"),
                    Separator(), Item(WidgetCommand.CheckAutomatically, "Проверять обновления"),
                    Item(WidgetCommand.InstallAutomatically, "Устанавливать обновления автоматически"),
                    Separator(), Item(WidgetCommand.UpdateStatus, "Версия приложения")));
            rows.Add(Item(WidgetCommand.OpenConfig, "Открыть файл настроек"));
            rows.Add(Item(WidgetCommand.OpenFolder, "Открыть папку виджета"));
            rows.Add(Separator());
            rows.Add(Item(WidgetCommand.Quit, "Выход"));
            return rows.ToArray();
        }

        // Компактное меню Avalonia-виджета. Меню карточки не повторяет кнопки шапки (обновить, поверх окон, тема),
        // а трей оставляет их: у значка в трее шапки нет.
        static WidgetMenuEntry[] BuildCompact(bool fromTray, bool cardVisible, bool supportsLaunchAtLogin, bool supportsUpdates,
            bool updateAvailable, bool hasCustomOrder, bool hasUpdateError)
        {
            var rows = new List<WidgetMenuEntry>();
            if (fromTray)
            {
                rows.Add(Item(WidgetCommand.ShowHide, cardVisible ? "Скрыть виджет" : "Показать виджет"));
                rows.Add(Separator());
                rows.Add(Item(WidgetCommand.Refresh, "Обновить сейчас"));
                rows.Add(Item(WidgetCommand.Subscriptions, "Подключения и подписки…"));
                rows.Add(Separator());
                rows.Add(Item(WidgetCommand.AlwaysOnTop, "Всегда поверх окон"));
            }
            else
            {
                rows.Add(Item(WidgetCommand.Subscriptions, "Подключения и подписки…"));
                rows.Add(Separator());
            }
            rows.Add(Item(WidgetCommand.LockPosition, "Зафиксировать положение"));
            rows.Add(Item(WidgetCommand.Compact, "Компактный вид"));
            if (hasCustomOrder)
                rows.Add(Item(WidgetCommand.ResetOrder, "Сбросить порядок карточек"));
            if (fromTray)
                rows.Add(Item(WidgetCommand.Theme, "Тема"));

            rows.Add(Separator());
            rows.Add(Stepper(WidgetCommand.Opacity, "Прозрачность", WidgetCommand.OpacityLess, WidgetCommand.OpacityMore));
            rows.Add(Stepper(WidgetCommand.Scale, "Размер", WidgetCommand.ScaleLess, WidgetCommand.ScaleMore));
            rows.Add(Separator());
            if (supportsLaunchAtLogin)
                rows.Add(Item(WidgetCommand.LaunchAtLogin, "Запускать при входе"));
            rows.Add(Item(WidgetCommand.OpenConfig, "Файл настроек"));
            rows.Add(Item(WidgetCommand.OpenFolder, "Папка виджета"));
            rows.Add(Separator());
            if (supportsUpdates)
            {
                var updates = new List<WidgetMenuEntry>();
                if (updateAvailable)
                    updates.Add(Item(WidgetCommand.InstallUpdate, "Установить обновление"));
                updates.Add(Item(WidgetCommand.CheckUpdate, "Проверить сейчас"));
                updates.Add(Item(WidgetCommand.ArchiveUpdate, "Установить из архива…"));
                updates.Add(Separator());
                updates.Add(Item(WidgetCommand.CheckAutomatically, "Проверять автоматически"));
                updates.Add(Item(WidgetCommand.InstallAutomatically, "Устанавливать автоматически"));
                if (hasUpdateError)
                {
                    updates.Add(Separator());
                    updates.Add(Item(WidgetCommand.UpdateStatus, "Состояние обновления"));
                }
                rows.Add(Item(WidgetCommand.Updates, "Обновления", updates.ToArray()));
            }
            rows.Add(Item(WidgetCommand.AppVersion, "Версия приложения"));
            rows.Add(Separator());
            rows.Add(Item(WidgetCommand.Quit, "Выход"));
            return rows.ToArray();
        }

        // Текстовое меню (без кнопок в строке): шаг «− / +» превращается в две строки.
        public static string StepLabel(string stepperLabel, string value, bool increase)
        {
            return stepperLabel + " · " + value + (increase ? " — больше" : " — меньше");
        }

        public static string ThemeName(string mode)
        {
            return mode == "dark" ? "тёмная" : mode == "light" ? "светлая" : "системная";
        }

        static WidgetMenuEntry Stepper(WidgetCommand command, string label, WidgetCommand less, WidgetCommand more)
        {
            return new WidgetMenuEntry(command, label, true, null, Item(less, "Меньше"), Item(more, "Больше"));
        }

        static WidgetMenuEntry Item(WidgetCommand command, string label, params WidgetMenuEntry[] children)
        {
            return new WidgetMenuEntry(command, label, false, null, children);
        }

        static WidgetMenuEntry Separator() { return Item(WidgetCommand.Separator, null); }
    }
}
