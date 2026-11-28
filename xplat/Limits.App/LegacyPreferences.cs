using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DesktopWidgets.Limits.Core;

namespace DesktopWidgets.Limits.App
{
    public static class LegacyPreferences
    {
        // The caller explicitly chooses the old portable folder. Never bring cached
        // observations or account records across the boundary between applications.
        public static void Import(string sourceDirectory, string targetDirectory)
        {
            string source = Path.GetFullPath(sourceDirectory);
            string target = Path.Combine(Path.GetFullPath(targetDirectory), "state.json");
            var config = Read(Path.Combine(source, "config.json"));
            var state = Read(Path.Combine(source, "state.json"));
            if (config == null && state == null) throw new IOException("В папке нет настроек WPF.");
            if (File.Exists(target)) throw new IOException("Настройки Avalonia уже существуют.");
            var draft = new Dictionary<string, object> { ["providerDefaults"] = "opt-in" };
            Copy(config, draft, "hotkey", "refreshSeconds");
            Copy(state, draft, "left", "top", "topmost", "locked", "hidden", "compact", "theme", "layout",
                "selectedProvider", "bgOpacity", "scale", "cardOrder");
            if (Json.Arr(Json.Get(draft, "cardOrder"))?.Count is null or 0 && Json.Arr(Json.Get(config, "order")) is { } order)
                draft["cardOrder"] = order;
            var services = new Dictionary<string, object>();
            foreach (string id in new[] { "claude", "codex", "kimi", "antigravity" })
            {
                var old = Json.Obj(Json.Get(config, "services." + id));
                if (old == null) continue;
                var service = new Dictionary<string, object>();
                Copy(old, service, "enabled", "visible", "title", "plan", "url", "profileUrl", "command",
                    "timeoutSeconds", "maxProcesses", "startServer");
                services[id] = service;
            }
            draft["services"] = services;
            Directory.CreateDirectory(targetDirectory);
            string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, Json.Serialize(draft, true), new UTF8Encoding(false));
                File.Move(temporary, target);
            }
            finally { File.Delete(temporary); }
        }

        static IDictionary<string, object> Read(string path) => !File.Exists(path) ? null :
            Json.Obj(Json.TryParse(File.ReadAllText(path))) ?? throw new InvalidDataException("Не удалось прочитать " + Path.GetFileName(path));

        static void Copy(IDictionary<string, object> from, Dictionary<string, object> to, params string[] keys)
        {
            if (from == null) return;
            foreach (string key in keys)
                if (from.TryGetValue(key, out var value)) to[key] = value;
        }
    }
}
