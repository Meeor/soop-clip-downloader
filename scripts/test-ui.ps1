param([Parameter(Mandatory)][string]$Executable, [string]$BatchFile, [int]$ExpectedJobs = 0)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$p = Start-Process -FilePath (Resolve-Path -LiteralPath $Executable).Path -WindowStyle Hidden -PassThru
try {
  for ($i=0; $i -lt 40; $i++) {
    Start-Sleep -Milliseconds 250
    $p.Refresh()
    if ($p.HasExited) { throw "GUI exited: $($p.ExitCode)" }
    if ($p.MainWindowHandle -ne 0) { break }
  }
  if ($p.MainWindowHandle -eq 0) { throw 'GUI window was not found.' }
  $window = [Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
  function Find-Control([string]$name, $type) {
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name)
    if ($type) {
      $typeCondition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $type)
      $condition = [Windows.Automation.AndCondition]::new($condition, $typeCondition)
    }
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
  }
  function Is-Visible([string]$name) {
    $control = Find-Control $name
    $null -ne $control -and !$control.Current.IsOffscreen
  }
  function Toggle-Control([string]$name, [bool]$value) {
    $control = Find-Control $name
    if ($null -eq $control) { throw "Missing toggle: $name" }
    $pattern = $control.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if (($pattern.Current.ToggleState -eq [Windows.Automation.ToggleState]::On) -ne $value) { $pattern.Toggle() }
    Start-Sleep -Milliseconds 160
  }
  function Check-Mode([string]$expected) {
    foreach ($name in @('클립 링크', '클립 링크 여러 개', '수집 링크')) {
      if ((Is-Visible $name) -ne ($expected -eq $name)) { throw "Unexpected input visibility for $name in $expected" }
    }
    if (!(Is-Visible '링크 다운로드')) { throw 'Missing submit button' }
    Write-Output "PASS GUI mode: $expected"
  }
  Toggle-Control '직접 입력' $false
  Toggle-Control '병렬 다운로드' $false
  Check-Mode '클립보드 단일'
  Toggle-Control '직접 입력' $true
  Check-Mode '클립 링크'
  Toggle-Control '병렬 다운로드' $true
  Check-Mode '클립 링크 여러 개'
  $value = (Find-Control '클립 링크 여러 개').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
  $value.SetValue("https://vod.sooplive.com/player/1" + [char]10 + "https://vod.sooplive.com/player/2")
  Toggle-Control '직접 입력' $false
  Check-Mode '수집 링크'
  Toggle-Control '직접 입력' $true
  $value = (Find-Control '클립 링크 여러 개').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
  if ($value.Current.Value -notmatch '/player/1[\r\n]+https://vod.sooplive.com/player/2') { throw 'Direct draft lost.' }
  Write-Output 'PASS direct draft survived mode changes'
  Toggle-Control '잘라내지 않기' $true
  Toggle-Control '잘라내지 않기' $false
  Write-Output 'PASS trim opt-out toggles'
  if ($BatchFile) {
    $value.SetValue((Get-Content -Raw -Encoding utf8 -LiteralPath $BatchFile))
    Start-Sleep -Milliseconds 200
    if (([regex]::Matches($value.Current.Value, '\]\(https://vod\.sooplive\.com/player/')).Count -ne $ExpectedJobs) {
      throw 'Text entry did not retain all supplied links.'
    }
    $button = Find-Control '링크 다운로드' ([Windows.Automation.ControlType]::Button)
    if (!$button) { throw 'The download button was not found.' }
    $submit = $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
    $submit.Invoke()
    Start-Sleep -Milliseconds 900
    $jobsGrid = Find-Control '다운로드 목록' ([Windows.Automation.ControlType]::DataGrid)
    if (!$jobsGrid) { throw 'The download grid was not found.' }
    $grid = $jobsGrid.GetCurrentPattern([Windows.Automation.GridPattern]::Pattern)
    if ($grid.Current.RowCount -ne $ExpectedJobs) { throw "Unexpected queue size: $($grid.Current.RowCount)" }
    Write-Output "PASS $($grid.Current.RowCount) supplied links entered the actual download queue"
  }
  Toggle-Control '병렬 다운로드' $false
  Toggle-Control '직접 입력' $false
} finally {
  if (!$p.HasExited) {
    if (!$p.CloseMainWindow()) { $p.Kill() }
    if (!$p.WaitForExit(5000)) { $p.Kill() }
  }
}

