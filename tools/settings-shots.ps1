# Opens each tab of the settings window through UI Automation (no focus needed) and renders it with PrintWindow.
# The settings window is the top-level window of the process that contains tab items.
param(
    [Parameter(Mandatory = $true)][int]$ProcessId,
    [Parameter(Mandatory = $true)][string]$OutDir
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [System.Windows.Automation.AutomationElement]
$root = $A::RootElement
$byPid = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $ProcessId)
$tabCond = New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::TabItem)
$window = $null
for ($i = 0; $i -lt 20 -and -not $window; $i++) {
    foreach ($w in $root.FindAll([System.Windows.Automation.TreeScope]::Children, $byPid)) {
        if ($w.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $tabCond)) { $window = $w; break }
    }
    if (-not $window) { Start-Sleep -Milliseconds 250 }
}
if (-not $window) { "settings window not found"; exit 1 }
$title = $window.Current.Name

foreach ($tab in $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $tabCond)) {
    $tab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 400
    $shots = & (Join-Path $PSScriptRoot "window-shot.ps1") -ProcessId $ProcessId -OutDir $OutDir -TitleLike $title
    foreach ($s in $shots) { "{0}`t{1}" -f $tab.Current.Name, $s }
}
