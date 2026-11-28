using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LimitsWidget
{
    // Перезаписываются только изменённые пользователем поля. Остальные ключи берутся из файла на момент сохранения.
    sealed class SubscriptionsDialog : Window
    {
        sealed class Row
        {
            public string Id;
            public bool WasEnabled;
            public string OriginalPlan, OriginalUrl, OriginalProfile;
            public CheckBox Enabled;
            public TextBox Plan, Url, Profile;
            public TextBlock Error;
        }

        readonly string configPath;
        readonly List<Row> rows = new List<Row>();

        public SubscriptionsDialog(Config cfg, IList<ServiceSnapshot> snaps, Theme t, Action<string> openQuotaPage)
        {
            configPath = cfg.FilePath;
            Title = "Подписки — Лимиты нейросетей";
            WindowStyle = WindowStyle.SingleBorderWindow;
            Width = 545;
            Height = Math.Min(650, SystemParameters.WorkArea.Height);
            MinWidth = 360;
            MinHeight = 250;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = false;
            FontFamily = CardView.UiFont;
            FontSize = 12.5;
            Background = new SolidColorBrush(t.MenuBg.Color);
            Foreground = t.Text;
            UseLayoutRounding = true;

            var root = new StackPanel { Margin = new Thickness(16, 10, 16, 0) };
            root.Children.Add(new TextBlock
            {
                Text = "Название тарифа: введённое вручную главнее определённого автоматически. Пустое поле — использовать автоматическое значение (если провайдер его сообщает).",
                TextWrapping = TextWrapping.Wrap, Foreground = t.Text2, Margin = new Thickness(0, 0, 0, 10)
            });

            int tab = 0;
            foreach (var id in cfg.KnownIds)
            {
                var svc = cfg.Svc(id);
                var snap = snaps != null ? snaps.FirstOrDefault(s => s.Id == id) : null;
                var row = new Row { Id = id, WasEnabled = svc.Enabled && cfg.Order.Contains(id, StringComparer.OrdinalIgnoreCase) };
                var box = new Border { BorderBrush = t.CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 0, 0, 8) };
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (int i = 0; i < 7; i++) g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                string head = svc.Title ?? id;
                var title = new TextBlock { Text = head, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4), TextTrimming = TextTrimming.CharacterEllipsis };
                title.ToolTip = head;
                g.Children.Add(title);

                row.Enabled = new CheckBox { Content = "Собирать лимиты", IsChecked = row.WasEnabled, TabIndex = tab++, Foreground = t.Text };
                AutomationProperties.SetName(row.Enabled, head + " — собирать лимиты");
                Grid.SetColumn(row.Enabled, 1);
                row.Enabled.HorizontalAlignment = HorizontalAlignment.Right;
                g.Children.Add(row.Enabled);

                string auto = snap != null && !string.IsNullOrEmpty(snap.AutoPlan)
                    ? snap.AutoPlan + " — " + (snap.AutoPlanSource ?? "поле провайдера")
                    : AutoHint(id);
                AddPair(g, 1, "Автоматически:", new TextBlock { Text = auto, TextWrapping = TextWrapping.Wrap, Foreground = t.Text2 }, t, null);

                row.Plan = new TextBox { Text = svc.Plan ?? "", MaxLength = 40, TabIndex = tab++, Margin = new Thickness(0, 2, 0, 2) };
                AutomationProperties.SetName(row.Plan, "Название тарифа " + (svc.Title ?? id) + " вручную");
                AddPair(g, 2, "Тариф _вручную:", row.Plan, t, row.Plan);

                string def = DefaultProfile(id);
                bool custom = !string.IsNullOrEmpty(svc.ProfileUrl) && svc.ProfileUrl != def;
                row.Profile = new TextBox { Text = custom ? svc.ProfileUrl : "", TabIndex = tab++, Margin = new Thickness(0, 2, 0, 2) };
                AutomationProperties.SetName(row.Profile, "Ссылка на профиль и подписку " + (svc.Title ?? id));
                AddPair(g, 3, "_Ссылка профиля:", row.Profile, t, row.Profile);

                var defaultUrl = PlanResolver.SafeUrl(new Config().Svc(id).Url);
                row.Url = new TextBox { Text = svc.Url == defaultUrl ? "" : svc.Url ?? "", TabIndex = tab++ };
                AutomationProperties.SetName(row.Url, head + " — страница лимитов");
                AddPair(g, 4, "Страница _лимитов:", row.Url, t, row.Url);
                var open = new Button { Content = "Открыть страницу лимитов", HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 3, 0, 3), Padding = new Thickness(6, 2, 6, 2), TabIndex = tab++ };
                AutomationProperties.SetName(open, "Страница лимитов · " + head);
                string initialUrl = row.Url.Text;
                Func<string> quotaUrl = () => PlanResolver.SafeUrl(row.Url.Text == initialUrl ? svc.Url
                    : string.IsNullOrWhiteSpace(row.Url.Text) ? defaultUrl : row.Url.Text);
                open.IsEnabled = openQuotaPage != null && quotaUrl() != null;
                row.Url.TextChanged += (s, e) => open.IsEnabled = openQuotaPage != null && quotaUrl() != null;
                open.Click += (s, e) => { string url = quotaUrl(); if (url != null && openQuotaPage != null) openQuotaPage(url); };
                Grid.SetRow(open, 5);
                Grid.SetColumn(open, 1);
                g.Children.Add(open);
                row.OriginalPlan = row.Plan.Text;
                row.OriginalUrl = row.Url.Text;
                row.OriginalProfile = row.Profile.Text;

                row.Error = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = t.Muted,
                    Text = "Пустое поле использует стандартный адрес, если он задан." };
                Grid.SetRow(row.Error, 6);
                Grid.SetColumn(row.Error, 1);
                g.Children.Add(row.Error);

                box.Child = g;
                root.Children.Add(box);
                rows.Add(row);
            }

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 8, 16, 12) };
            var save = new Button { Content = "Сохранить", IsDefault = true, MinWidth = 96, Padding = new Thickness(10, 3, 10, 3), TabIndex = tab++ };
            var cancel = new Button { Content = "Отмена", IsCancel = true, MinWidth = 96, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(8, 0, 0, 0), TabIndex = tab++ };
            save.Click += (s, e) => { if (TrySave(t)) DialogResult = true; };
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            var layout = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Bottom);
            layout.Children.Add(buttons);
            layout.Children.Add(new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            Content = layout;
            Loaded += (s, e) => { if (rows.Count > 0) Keyboard.Focus(rows[0].Plan); };
        }

        static void AddPair(Grid g, int row, string label, FrameworkElement value, Theme t, UIElement target)
        {
            var l = new Label { Content = label, Padding = new Thickness(0, 3, 8, 3), Foreground = t.Text2, VerticalAlignment = VerticalAlignment.Center, Target = target };
            Grid.SetRow(l, row);
            g.Children.Add(l);
            Grid.SetRow(value, row);
            Grid.SetColumn(value, 1);
            value.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(value);
        }

        // Что умеет определять сам виджет (только подтверждённые поля).
        internal static string AutoHint(string id)
        {
            switch (id)
            {
                case "codex": return "из поля planType ответа Codex (появится после опроса)";
                case "claude": return "из claude auth status --json → subscriptionType (появится после опроса; «Max» без множителя 5×/20×)";
                case "kimi": return "уровень аккаунта из /oauth/userinfo (появится после опроса); это не подтверждение оплаченного тарифа";
                default: return "не определяется: провайдер не сообщает тариф подтверждённым полем";
            }
        }

        internal static string DefaultProfile(string id)
        {
            var c = new Config();
            return PlanResolver.SafeUrl(c.Svc(id).ProfileUrl);
        }

        internal bool TrySave(Theme t)
        {
            foreach (var r in rows)
            {
                foreach (var field in new[] { r.Profile, r.Url })
                {
                    if (field.Text == (field == r.Url ? r.OriginalUrl : r.OriginalProfile)) continue;
                    string url = field.Text.Trim();
                    if (url.Length == 0 || PlanResolver.SafeUrl(url) != null) continue;
                    r.Error.Text = "Нужен адрес https://…";
                    r.Error.Foreground = new SolidColorBrush(t.Danger);
                    Keyboard.Focus(field);
                    return false;
                }
            }
            var changed = rows.Where(r => (r.Enabled.IsChecked == true) != r.WasEnabled || r.Plan.Text != r.OriginalPlan
                || r.Profile.Text != r.OriginalProfile || r.Url.Text != r.OriginalUrl).ToList();
            if (changed.Count == 0) return true;
            bool written;
            try
            {
                written = ConfigFile.Update(configPath, root =>
                {
                    foreach (var r in changed)
                    {
                        bool enabled = r.Enabled.IsChecked == true;
                        var o = ConfigFile.Service(root, r.Id);
                        if (enabled != r.WasEnabled)
                        {
                            o["enabled"] = enabled;
                            // У пользователя может быть сокращённый order. Добавляем в него только явно включённый источник.
                            var order = Json.Arr(Json.Get(root, "order"));
                            if (enabled && order != null && order.Count > 0 && !order.Any(id => string.Equals(Json.Str(id), r.Id, StringComparison.OrdinalIgnoreCase)))
                                root["order"] = order.Concat(new object[] { r.Id }).ToArray();
                        }
                        if (r.Plan.Text != r.OriginalPlan) ConfigFile.Set(o, "plan", r.Plan.Text);
                        if (r.Profile.Text != r.OriginalProfile) ConfigFile.Set(o, "profileUrl", PlanResolver.SafeUrl(r.Profile.Text));
                        if (r.Url.Text != r.OriginalUrl) ConfigFile.Set(o, "url", PlanResolver.SafeUrl(r.Url.Text));
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Write("subscriptions: " + ex.GetType().Name);
                written = false;
            }
            if (!written)
            {
                MessageBox.Show(this, "Не удалось сохранить config.json (файл не разобран или недоступен). Исправьте его вручную.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            return true;
        }
    }
}
