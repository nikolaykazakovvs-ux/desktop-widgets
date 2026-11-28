using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DesktopWidgets.Limits.Platform;

namespace DesktopWidgets.Limits.App
{
    public sealed partial class App
    {
        readonly HashSet<string> activeLogins = new();

        async Task LoginAsync(string id)
        {
            if (id is not ("claude" or "kimi" or "codex") || !activeLogins.Add(id)) return;
            try
            {
                var service = Controller.Services.FirstOrDefault(s => s.Id == id);
                if (service == null) return;
                string executable = Controller.Runner.Resolve(service.Command, id);
                if (executable == null) { ShowMenuError("Сначала установите CLI провайдера."); return; }
                int? result = OperatingSystem.IsMacOS() ? await MacCliLogin.RunAsync(executable, id)
                    : OperatingSystem.IsWindows() ? await WindowsCliLogin.RunAsync(executable, id) : null;
                await Controller.RefreshAsync();
                if (result != 0) ShowMenuError("Вход не завершён. Подробности доступны в окне терминала.");
            }
            catch (Exception ex)
            {
                Controller.Log.Write("Вход " + id + ": " + ex.GetType().Name);
                ShowMenuError("Не удалось завершить вход. Проверьте окно терминала и обновите виджет.");
            }
            finally { activeLogins.Remove(id); }
        }
    }
}
