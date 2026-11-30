# Read-only snapshot of buttons under the visible taskbar. The caller compares
# physical UI Automation bounds with this process's Shell_NotifyIconGetRect.
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
Add-Type -Name Dpi -Namespace TaskbarProbe -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern System.IntPtr SetThreadDpiAwarenessContext(System.IntPtr context);
'@
[void][TaskbarProbe.Dpi]::SetThreadDpiAwarenessContext([IntPtr](-4)) # PER_MONITOR_AWARE_V2
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
$element = [Windows.Automation.AutomationElement]
$scope = [Windows.Automation.TreeScope]
$taskbarClass = [Windows.Automation.PropertyCondition]::new($element::ClassNameProperty, 'Shell_TrayWnd')
$buttonType = [Windows.Automation.PropertyCondition]::new($element::ControlTypeProperty, [Windows.Automation.ControlType]::Button)

$tray = $element::RootElement.FindFirst($scope::Children, $taskbarClass)
$visible = $null -ne $tray -and -not $tray.Current.IsOffscreen
$buttons = @(if ($visible) {
    foreach ($button in $tray.FindAll($scope::Descendants, $buttonType)) {
        try {
            $item = $button.Current
            $rect = $item.BoundingRectangle
            [ordered]@{
                name = $item.Name
                class = $item.ClassName
                automation_id = $item.AutomationId
                offscreen = $item.IsOffscreen
                rect = if ($rect.IsEmpty) { $null } else { @($rect.X, $rect.Y, $rect.Width, $rect.Height) }
            }
        } catch [Windows.Automation.ElementNotAvailableException] {
            # Explorer removed this button during enumeration. The caller retries.
        }
    }
})
[ordered]@{ taskbar_visible = $visible; buttons = $buttons } | ConvertTo-Json -Depth 4 -Compress
