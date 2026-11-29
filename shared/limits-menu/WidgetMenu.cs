namespace DesktopWidgets.Limits.Menu
{
    public enum WidgetCommand
    {
        Separator, ShowHide, Refresh, AlwaysOnTop, LockPosition, Compact, Appearance,
        Theme, ThemeSystem, ThemeLight, ThemeDark, Opacity, OpacityLess, OpacityMore,
        Scale, ScaleLess, ScaleMore, ResetOrder, Subscriptions, Settings, Tools,
        OpenConfig, OpenFolder, LaunchAtLogin, Quit, Updates, CheckUpdate, InstallUpdate, ArchiveUpdate, CheckAutomatically, InstallAutomatically, UpdateStatus
    }

    public sealed class WidgetMenuEntry
    {
        public readonly WidgetCommand Command;
        public readonly string Label;
        public readonly WidgetMenuEntry[] Children;

        internal WidgetMenuEntry(WidgetCommand command, string label, params WidgetMenuEntry[] children)
        {
            Command = command;
            Label = label;
            Children = children;
        }
    }

    // Both desktop shells render this tree. Only the adapters read live state or execute OS commands.
    public static class WidgetMenu
    {
        public static WidgetMenuEntry[] Build(bool fromTray, bool cardVisible, bool supportsLaunchAtLogin, bool supportsUpdates = false)
        {
            var rows = new System.Collections.Generic.List<WidgetMenuEntry>();
            if (fromTray)
                rows.Add(Item(WidgetCommand.ShowHide, cardVisible ? "Скрыть виджет" : "Показать виджет"));
            rows.Add(Item(WidgetCommand.Refresh, "Обновить сейчас"));
            rows.Add(Separator());
            rows.Add(Item(WidgetCommand.AlwaysOnTop, "Поверх остальных окон"));
            rows.Add(Item(WidgetCommand.LockPosition, "Зафиксировать положение"));
            rows.Add(Item(WidgetCommand.Compact, "Компактный вид"));
            rows.Add(Separator());
            rows.Add(Item(WidgetCommand.Appearance, "Внешний вид",
                Item(WidgetCommand.Theme, "Тема",
                    Item(WidgetCommand.ThemeSystem, "Системная"),
                    Item(WidgetCommand.ThemeLight, "Светлая"),
                    Item(WidgetCommand.ThemeDark, "Тёмная")),
                Item(WidgetCommand.Opacity, "Непрозрачность фона",
                    Item(WidgetCommand.OpacityLess, "Уменьшить"),
                    Item(WidgetCommand.OpacityMore, "Увеличить")),
                Item(WidgetCommand.Scale, "Размер виджета",
                    Item(WidgetCommand.ScaleLess, "Уменьшить"),
                    Item(WidgetCommand.ScaleMore, "Увеличить")),
                Separator(), Item(WidgetCommand.ResetOrder, "Сбросить порядок карточек")));
            rows.Add(Item(WidgetCommand.Subscriptions, "Подписки…"));
            rows.Add(Item(WidgetCommand.Settings, "Настройки…"));
            rows.Add(Separator());
            rows.Add(Item(WidgetCommand.Tools, "Файлы виджета",
                Item(WidgetCommand.OpenConfig, "Открыть файл настроек"),
                Item(WidgetCommand.OpenFolder, "Открыть папку виджета")));
            if (supportsUpdates)
                rows.Add(Item(WidgetCommand.Updates, "Обновления",
                    Item(WidgetCommand.CheckUpdate, "Проверить обновления"),
                    Item(WidgetCommand.InstallUpdate, "Установить обновление"),
                    Item(WidgetCommand.ArchiveUpdate, "Обновить из архива…"),
                    Separator(), Item(WidgetCommand.CheckAutomatically, "Проверять обновления"),
                    Item(WidgetCommand.InstallAutomatically, "Устанавливать обновления автоматически"),
                    Separator(), Item(WidgetCommand.UpdateStatus, "Версия приложения")));
            if (supportsLaunchAtLogin)
                rows.Add(Item(WidgetCommand.LaunchAtLogin, "Запускать при входе в систему"));
            rows.Add(Separator());
            rows.Add(Item(WidgetCommand.Quit, "Завершить работу"));
            return rows.ToArray();
        }

        static WidgetMenuEntry Item(WidgetCommand command, string label, params WidgetMenuEntry[] children)
        {
            return new WidgetMenuEntry(command, label, children);
        }

        static WidgetMenuEntry Separator() { return Item(WidgetCommand.Separator, null); }
    }
}
