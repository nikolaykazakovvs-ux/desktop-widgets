# Read-only UI Automation probe for the dedicated Windows runner. Explorer may
# return its overflow button from Shell_NotifyIconGetRect for a hidden icon.
param([int]$X, [int]$Y)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, WindowsBase
$point = [Windows.Point]::new($X, $Y)
$node = [Windows.Automation.AutomationElement]::FromPoint($point)
$walker = [Windows.Automation.TreeWalker]::ControlViewWalker
while ($null -ne $node) {
    $item = $node.Current
    if ((Get-Process -Id $item.ProcessId -ErrorAction SilentlyContinue).ProcessName -ne 'explorer') { break }
    if ($item.ClassName -eq 'SystemTray.ChevronIconView' -or
        $item.AutomationId -eq 'SystemTrayIconChevron' -or
        $item.Name -in 'Show hidden icons', 'Notification Chevron') {
        Write-Output "Explorer identified the overflow button ($($item.ClassName), $($item.AutomationId), $($item.Name))."
        exit 10
    }
    $node = $walker.GetParent($node)
}
exit 0
