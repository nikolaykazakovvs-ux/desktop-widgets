using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Menu;

namespace DesktopWidgets.Limits.App
{
    public sealed record ProviderPreferences(bool Enabled, bool Visible, string Plan, string Url, string ProfileUrl,
        string Command = null, bool? AllowDesktopSession = null);

    public sealed class StateStore
    {
        public string ConfigPath { get; }
        IDictionary<string, object> previousDraft;
        bool legacyDefaults, needsInitialRead;
        IDictionary<string, object> values;
        public bool CheckUpdates = true, AutoInstallUpdates;
        public DateTimeOffset? LastUpdateCheck;
        public int? Left, Top;
        public bool Topmost = true, Locked, Hidden, Compact;
        public const double MinBackgroundOpacity = 0.1, MinScale = 0.6, MaxScale = 2;
        public string Theme = "light";
        public string Hotkey => Json.Get(values, "hotkey") as string ?? "Ctrl+Alt+L";
        public string Layout { get; private set; }
        public string SelectedProvider { get; private set; }
        public double BackgroundOpacity = .95, Scale = 1;
        public int? RefreshSeconds;
        public List<string> CardOrder = new List<string>();

        public StateStore(string directory)
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ConfigPath = Path.GetFullPath(Path.Combine(directory, "state.json"));
            foreach (var name in new[] { "state.json", "last-good-codex.json", "last-good-kimi.json",
                DesktopWidgets.Limits.Platform.ClaudeDuetCache.FileName })
                DesktopWidgets.Limits.Platform.PrivateFile.CleanTemps(directory, name, TimeSpan.FromDays(1));
            bool existing = File.Exists(ConfigPath);
            values = ReadDocument(ConfigPath, quarantineInvalid: true);
            needsInitialRead = values == null;
            Load(values, existing && File.Exists(ConfigPath));
        }

        void Load(IDictionary<string, object> document, bool existing)
        {
            values = document;
            values ??= new Dictionary<string, object>();
            legacyDefaults = existing && document != null && Json.Get(values, "providerDefaults") as string != "opt-in";
            CheckUpdates = Json.Bool(Json.Get(values, "checkUpdates")) ?? true;
            AutoInstallUpdates = Json.Bool(Json.Get(values, "autoInstallUpdates")) ?? false;
            LastUpdateCheck = DateTimeOffset.TryParse(Json.Get(values, "lastUpdateCheck") as string, out var lastCheck) ? lastCheck : null;
            Left = (int?)Json.Num(Json.Get(values, "left"));
            Top = (int?)Json.Num(Json.Get(values, "top"));
            Topmost = Json.Bool(Json.Get(values, "topmost")) ?? true;
            Locked = Json.Bool(Json.Get(values, "locked")) ?? false;
            Hidden = Json.Bool(Json.Get(values, "hidden")) ?? false;
            Compact = Json.Bool(Json.Get(values, "compact")) ?? false;
            Theme = ThemeValue(Json.Get(values, "theme") as string);
            Layout = WidgetLayout.Normalize(Json.Get(values, "layout") as string);
            SelectedProvider = Json.Get(values, "selectedProvider") as string;
            BackgroundOpacity = Range(Json.Num(Json.Get(values, "bgOpacity")), .95, MinBackgroundOpacity, 1);
            Scale = Range(Json.Num(Json.Get(values, "scale")), 1, MinScale, MaxScale);
            var poll = Json.Num(Json.Get(values, "refreshSeconds"));
            if (poll.HasValue && double.IsFinite(poll.Value)) RefreshSeconds = (int)Math.Clamp(poll.Value, 60, 86400);
            CardOrder = ValidOrder(Json.Arr(Json.Get(values, "cardOrder"))?.OfType<string>() ?? Enumerable.Empty<string>());
            previousDraft = CurrentDocument();
        }

        // A transient view inherits display settings but never writes state.json or owns a collector.
        internal StateStore(StateStore desktop)
        {
            values = Copy(desktop.values);
            legacyDefaults = desktop.legacyDefaults;
            Layout = desktop.Layout;
            SelectedProvider = desktop.SelectedProvider;
            Topmost = true;
            Locked = true;
            CopyPreviewAppearance(desktop);
        }

        internal void CopyPreviewAppearance(StateStore desktop)
        {
            Theme = desktop.Theme;
            Compact = desktop.Compact;
            Scale = desktop.Scale;
            BackgroundOpacity = desktop.BackgroundOpacity;
            CardOrder = desktop.CardOrder.ToList();
        }

        public void SavePosition(int x, int y) { Left = x; Top = y; Save(); }

        public void SetLayout(string mode)
        {
            Layout = WidgetLayout.Normalize(mode);
            Save();
        }

        public void SelectProvider(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id == SelectedProvider) return;
            SelectedProvider = id;
            Save();
        }

        public void SaveCardOrder(IReadOnlyList<string> order)
        {
            CardOrder = ValidOrder(order);
            Save();
        }

        public ProviderPreferences Preferences(string id, bool fixture = false)
        {
            bool defaultEnabled = fixture || (legacyDefaults && (OperatingSystem.IsMacOS() || id == "codex" || id == "claude"));
            var services = Json.Obj(Json.Get(values, "services"));
            if (services == null || !services.TryGetValue(id, out var provider)) return new ProviderPreferences(defaultEnabled, true, null, null, null);
            return new ProviderPreferences(
                Json.Bool(Json.Get(provider, "enabled")) ?? defaultEnabled, Json.Bool(Json.Get(provider, "visible")) ?? true,
                Json.Get(provider, "plan") as string, UserLink(Json.Get(provider, "url") as string),
                UserLink(Json.Get(provider, "profileUrl") as string), Json.Get(provider, "command") as string,
                id == "claude" ? Json.Bool(Json.Get(provider, "allowDesktopSession")) : null);
        }

        public bool IsProviderVisible(string id) => Preferences(id).Visible;

        // Пользователь (или автоподключение) уже решил, собирать ли лимиты этого сервиса.
        public bool HasProviderChoice(string id) => Json.Bool(Json.Get(values, "services." + id + ".enabled")).HasValue;

        public string ProviderCommand(string id) => Json.Get(values, "services." + id + ".command") as string;

        // Точечная запись: подключить/отключить сервисы и при необходимости путь к CLI ("" — убрать путь).
        public bool TrySetProviders(IReadOnlyDictionary<string, bool?> enabled, bool automatic = false,
            IReadOnlyDictionary<string, string> commands = null)
        {
            var draft = CurrentDocument();
            var services = Copy(Json.Obj(Json.Get(values, "services")));
            foreach (var id in enabled.Keys.Concat(commands?.Keys ?? Enumerable.Empty<string>()).Distinct(StringComparer.Ordinal))
            {
                services.TryGetValue(id, out var current);
                var provider = Copy(Json.Obj(current));
                if (enabled.TryGetValue(id, out var on) && on.HasValue)
                {
                    provider["enabled"] = on.Value;
                    if (automatic && on.Value) provider["connectedBy"] = "auto";
                    else provider.Remove("connectedBy");
                }
                if (commands != null && commands.TryGetValue(id, out var command)) SetText(provider, "command", command);
                services[id] = provider;
            }
            draft["services"] = services;
            return Write(draft) || Write(draft);   // первая запись после внешней правки перечитывает файл
        }

        public void ApplyServiceSettings(ServiceConfig service, bool fixture = false)
        {
            var setting = Preferences(service.Id, fixture);
            var raw = Json.Get(values, "services." + service.Id);
            service.Command ??= setting.Command;
            if (Json.Get(raw, "title") is string title && !string.IsNullOrWhiteSpace(title)) service.Title = title;
            if (Json.Num(Json.Get(raw, "timeoutSeconds")) is double timeout) service.TimeoutSeconds = (int)Math.Clamp(timeout, 5, 3600);
            if (Json.Num(Json.Get(raw, "maxProcesses")) is double maximum) service.MaxProcesses = (int)Math.Clamp(maximum, 0, 65535);
            service.StartServer = Json.Bool(Json.Get(raw, "startServer")) ?? service.StartServer;
            if (service.Id == "claude")
                service.AllowDesktopSession = setting.AllowDesktopSession == true;
            service.Enabled = setting.Enabled;
            service.Plan = setting.Plan;
            service.Url = setting.Url ?? service.Url;
            service.ProfileUrl = setting.ProfileUrl ?? service.ProfileUrl;
        }

        public bool TryApplySettings(string theme, double opacity, double scale, bool compact, int? refreshSeconds,
            IReadOnlyDictionary<string, ProviderPreferences> preferences)
        {
            theme = ThemeValue(theme);
            opacity = Range(opacity, .95, MinBackgroundOpacity, 1);
            scale = Range(scale, 1, MinScale, MaxScale);
            if (refreshSeconds.HasValue) refreshSeconds = Math.Clamp(refreshSeconds.Value, 60, 86400);
            var draft = CurrentDocument();
            draft["theme"] = theme;
            draft["bgOpacity"] = opacity;
            draft["scale"] = scale;
            draft["compact"] = compact;
            if (refreshSeconds.HasValue) draft["refreshSeconds"] = refreshSeconds.Value;
            else draft.Remove("refreshSeconds");
            var services = Copy(Json.Obj(Json.Get(values, "services")));
            foreach (var (id, setting) in preferences)
            {
                services.TryGetValue(id, out var current);
                var provider = Copy(Json.Obj(current));
                provider["enabled"] = setting.Enabled;
                provider["visible"] = setting.Visible;
                SetText(provider, "plan", setting.Plan);
                SetText(provider, "url", UserLink(setting.Url));
                SetText(provider, "profileUrl", UserLink(setting.ProfileUrl));
                if (setting.Command != null) SetText(provider, "command", setting.Command);
                if (id == "claude" && setting.AllowDesktopSession.HasValue)
                    provider["allowDesktopSession"] = setting.AllowDesktopSession.Value;
                if (!setting.Enabled) provider.Remove("connectedBy");
                services[id] = provider;
            }
            draft["services"] = services;
            if (!Write(draft)) return false;
            Theme = theme;
            BackgroundOpacity = opacity;
            Scale = scale;
            Compact = compact;
            RefreshSeconds = refreshSeconds;
            return true;
        }

        public void Save() => Write(CurrentDocument());

        Dictionary<string, object> CurrentDocument()
        {
            var draft = Copy(values);
            draft["checkUpdates"] = CheckUpdates;
            draft["autoInstallUpdates"] = AutoInstallUpdates;
            if (LastUpdateCheck.HasValue) draft["lastUpdateCheck"] = LastUpdateCheck.Value.ToString("O");
            if (!legacyDefaults) draft["providerDefaults"] = "opt-in";
            draft["left"] = Left;
            draft["top"] = Top;
            draft["topmost"] = Topmost;
            draft["locked"] = Locked;
            draft["hidden"] = Hidden;
            draft["compact"] = Compact;
            draft["theme"] = Theme;
            draft["layout"] = Layout;
            SetText(draft, "selectedProvider", SelectedProvider);
            draft["bgOpacity"] = BackgroundOpacity;
            draft["scale"] = Scale;
            draft["cardOrder"] = CardOrder.ToArray();
            if (RefreshSeconds.HasValue) draft["refreshSeconds"] = RefreshSeconds.Value;
            return draft;
        }

        bool Write(IDictionary<string, object> document)
        {
            if (ConfigPath == null) return false;
            string tmp = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                // An editor can change state.json while the widget runs. Write only fields changed by this session.
                var latest = ReadDocument(ConfigPath);
                if (latest == null) return false;
                if (needsInitialRead)
                {
                    // The UI draft (including automatic placement) was built from fallback values.
                    // Recover the original baseline before accepting any subsequent edit.
                    Load(latest, File.Exists(ConfigPath));
                    needsInitialRead = false;
                    return false;
                }
                var output = File.Exists(ConfigPath) ? MergeChanges(previousDraft, document, latest) : document;
                if ((Json.Num(Json.Get(latest, "schemaVersion")) ?? 0) < 1)
                {
                    if (File.Exists(ConfigPath)) File.Copy(ConfigPath, Path.Combine(Path.GetDirectoryName(ConfigPath), "state.prev.json"), true);
                    output["schemaVersion"] = 1;
                }
                using (var stream = DesktopWidgets.Limits.Platform.PrivateFile.CreateNew(tmp))
                {
                    using var writer = new StreamWriter(stream, leaveOpen: true);
                    writer.Write(Json.Serialize(output, true));
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }
                File.Move(tmp, ConfigPath, true);
                previousDraft = document;
                values = document;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            finally
            {
                try { File.Delete(tmp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        static IDictionary<string, object> MergeChanges(IDictionary<string, object> before, IDictionary<string, object> after,
            IDictionary<string, object> latest)
        {
            var result = Copy(latest);
            foreach (string key in before.Keys.Except(after.Keys)) result.Remove(key);
            foreach (var (key, value) in after)
            {
                bool known = before.TryGetValue(key, out var original);
                if (known && Json.Serialize(original, false) == Json.Serialize(value, false)) continue;
                if (value is IDictionary<string, object> nested && result.TryGetValue(key, out var current) &&
                    current is IDictionary<string, object> edited)
                    result[key] = MergeChanges(Copy(Json.Obj(original)), nested, edited);
                else result[key] = value;
            }
            return result;
        }

        static Dictionary<string, object> Copy(IDictionary<string, object> source) => source == null
            ? new Dictionary<string, object>(StringComparer.Ordinal) : new Dictionary<string, object>(source, StringComparer.Ordinal);

        static IDictionary<string, object> ReadDocument(string path, bool quarantineInvalid = false)
        {
            try
            {
                var document = Json.Obj(Json.TryParse(File.ReadAllText(path)));
                // A running editor may still be writing the document. Retry on the next save.
                if (document != null || !quarantineInvalid) return document;
                File.Move(path, path + ".corrupt-" + Guid.NewGuid().ToString("N"));
                return new Dictionary<string, object>(StringComparer.Ordinal);
            }
            catch (FileNotFoundException) { return new Dictionary<string, object>(StringComparer.Ordinal); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        static void SetText(IDictionary<string, object> o, string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) o.Remove(key);
            else o[key] = value.Trim();
        }

        static List<string> ValidOrder(IEnumerable<string> order) => order.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();

        static string ThemeValue(string theme) => theme is "auto" or "dark" ? theme : "light";

        static double Range(double? value, double fallback, double min, double max) =>
            value.HasValue && double.IsFinite(value.Value) ? Math.Clamp(value.Value, min, max) : fallback;

        public static string UserLink(string value)
        {
            string https = PlanResolver.SafeUrl(value);
            return https != null && string.IsNullOrEmpty(new Uri(https).UserInfo) ? https : null;
        }
    }
}
