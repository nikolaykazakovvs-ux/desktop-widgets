using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DesktopWidgets.Limits.Platform
{
    // SMAppService belongs to the calling app bundle. Read its actual registration on every menu opening.
    public sealed class MacLoginItem
    {
        public enum Registration : long { NotRegistered, Enabled, RequiresApproval, NotFound }

        readonly nint serviceClass;
        MacLoginItem(nint serviceClass) => this.serviceClass = serviceClass;

        public static MacLoginItem ForCurrentApp()
        {
            if (!OperatingSystem.IsMacOSVersionAtLeast(13) || Environment.ProcessPath is not { } executable) return null;
            var binaries = new FileInfo(executable).Directory;
            if (binaries?.Name != "MacOS" || binaries.Parent?.Name != "Contents" ||
                binaries.Parent.Parent?.Extension != ".app") return null;
            const string framework = "/System/Library/Frameworks/ServiceManagement.framework/ServiceManagement";
            if (!NativeLibrary.TryLoad(framework, out _)) return null;
            nint serviceClass = objc_getClass("SMAppService");
            return serviceClass == 0 ? null : new MacLoginItem(serviceClass);
        }

        nint Service => Send(serviceClass, sel_registerName("mainAppService"));
        public Registration Status
        {
            get
            {
                nint service = Service;
                return service == 0 ? Registration.NotFound : (Registration)(long)Send(service, sel_registerName("status"));
            }
        }

        public string Toggle()
        {
            Registration before = Status;
            // A newly installed ad-hoc signed app can report NotFound until its first registration.
            if (before == Registration.RequiresApproval)
            {
                OpenLoginItems();
                return null;
            }
            string action = before == Registration.Enabled ? "unregisterAndReturnError:" : "registerAndReturnError:";
            bool success = SendWithError(Service, sel_registerName(action), out nint error);
            if (Status == Registration.RequiresApproval)
            {
                OpenLoginItems();
                return null;
            }
            if (success) return null;
            nint description = Send(error, sel_registerName("localizedDescription"));
            nint utf8 = Send(description, sel_registerName("UTF8String"));
            return Marshal.PtrToStringUTF8(utf8) ?? "macOS не удалось изменить автозапуск.";
        }

        void OpenLoginItems() => SendVoid(serviceClass, sel_registerName("openSystemSettingsLoginItems"));

        const string Objc = "/usr/lib/libobjc.A.dylib";
        [DllImport(Objc)] static extern nint objc_getClass(string name);
        [DllImport(Objc)] static extern nint sel_registerName(string name);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] static extern nint Send(nint target, nint selector);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] static extern void SendVoid(nint target, nint selector);
        [DllImport(Objc, EntryPoint = "objc_msgSend")]
        [return: MarshalAs(UnmanagedType.I1)]
        static extern bool SendWithError(nint target, nint selector, out nint error);
    }
}
