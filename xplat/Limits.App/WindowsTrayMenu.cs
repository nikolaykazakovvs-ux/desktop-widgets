using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using DesktopWidgets.Limits.Menu;

namespace DesktopWidgets.Limits.App
{
    public sealed partial class App
    {
        void OpenWindowsTrayMenu(nint owner)
        {
            if (trayMenuOpen) return;
            bool shownAtOpen = CardShown;
            ReadUpdateStatus();
            uint position = GetMessagePos();
            trayMenuOpen = true;
            DismissPreview(true);
            var registration = LoginRegistration();
            var commands = new List<WidgetMenuEntry>();   // идентификатор пункта = номер в списке + 1
            nint Build(WidgetMenuEntry[] entries)
            {
                nint menu = CreatePopupMenu();
                if (menu == 0) throw new Win32Exception();
                try
                {
                    foreach (var parent in entries)
                        foreach (var (entry, _, label) in NativeRows(parent, registration))
                        {
                            var (_, check, enabled) = MenuState(entry, registration);
                            bool submenu = entry.Children.Length > 0;
                            nint value = 0;
                            if (submenu) value = Build(entry.Children);
                            else if (entry.Command != WidgetCommand.Separator) { commands.Add(entry); value = commands.Count; }
                            uint flags = entry.Command == WidgetCommand.Separator ? 0x800u : 0u;
                            if (!enabled) flags |= 1; // MF_GRAYED
                            if (check == true) flags |= 8;
                            if (submenu) flags |= 0x10;
                            if (!AppendMenu(menu, flags, value, label))
                            {
                                if (submenu) DestroyMenu(value);
                                throw new Win32Exception();
                            }
                        }
                    return menu;
                }
                catch { DestroyMenu(menu); throw; }
            }

            nint root = 0;
            int command = 0;
            try
            {
                root = Build(MenuEntries(true, shownAtOpen));
                if (shortcutError != null) AppendMenu(root, 1, 0, shortcutError);
                SetForegroundWindow(owner);
                using var theme = WindowsMenuTheme.Apply(ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark);
                command = TrackPopupMenuEx(root, 0x102, (short)position, (short)(position >> 16), owner, 0); // return command, accept either button
                PostMessage(owner, 0, 0, 0);
            }
            catch (Win32Exception ex) { Controller.Log.Write("Tray menu: " + ex.Message); }
            finally
            {
                if (root != 0) DestroyMenu(root);
                trayMenuOpen = false;
                lastInteraction = Environment.TickCount64;
                DismissPreview(true);
            }
            if (command > 0 && command <= commands.Count)
                ExecuteTrayCommand(commands[command - 1].Command, shownAtOpen, commands[command - 1].Argument);
        }

        [DllImport("user32.dll", SetLastError = true)] static extern nint CreatePopupMenu();
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool AppendMenu(nint menu, uint flags, nint value, string label);
        [DllImport("user32.dll")] static extern bool DestroyMenu(nint menu);
        [DllImport("user32.dll")] static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint exclusion);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint hwnd);
        [DllImport("user32.dll")] static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
        [DllImport("user32.dll")] static extern uint GetMessagePos();
    }
}
