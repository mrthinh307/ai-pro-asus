# Run with Windows PowerShell -STA after building the app. No live API calls.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework
$appPath = Join-Path $PSScriptRoot '../src/GeminiBenefitTool/bin/Release/net48/GeminiBenefitTool.exe'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $appPath).Path)
$window = [Activator]::CreateInstance($assembly.GetType('GeminiBenefitTool.MainWindow'))
$flags = [Reflection.BindingFlags]'Instance,NonPublic'
$type = $window.GetType()
function Field($name) { $type.GetField($name, $flags).GetValue($window) }
function Check($condition, $message) { if (-not $condition) { throw $message } }
$context = New-Object System.Windows.Threading.DispatcherSynchronizationContext
[Threading.SynchronizationContext]::SetSynchronizationContext($context)
(Field 'SnTextBox').Text = 'TEST00000000000'
(Field 'CnTextBox').Text = 'TEST'
$session = [Activator]::CreateInstance($assembly.GetType('GeminiBenefitTool.SavedSsoSession'))
$session.Ticket = 'OFFLINE_TEST_ONLY'
$type.GetField('_currentSession', $flags).SetValue($window, $session)
$policy = Field '_rateLimit'
$deadline = [DateTimeOffset]::UtcNow.AddHours(1)
$null = $policy.GetType().GetMethod('RegisterLimit').Invoke($policy, @([DateTimeOffset]::UtcNow, $deadline, 0))
$toggle = $type.GetMethod('AutoSnipeBtn_Click', $flags)
function Toggle { $null = $toggle.Invoke($window, @($window, [System.Windows.RoutedEventArgs]::new())) }
function DrainCancellation {
    $frame = New-Object System.Windows.Threading.DispatcherFrame
    $timer = New-Object System.Windows.Threading.DispatcherTimer
    $timer.Interval = [TimeSpan]::FromMilliseconds(50)
    $stopAt = [DateTime]::UtcNow.AddSeconds(5)
    $timer.Add_Tick({ if ($null -eq (Field '_snipeCts') -or [DateTime]::UtcNow -gt $stopAt) { $frame.Continue = $false } }.GetNewClosure())
    $timer.Start()
    [System.Windows.Threading.Dispatcher]::PushFrame($frame)
    $timer.Stop()
    Check ($null -eq (Field '_snipeCts')) 'Cancellation did not finish'
}
try {
    Toggle
    $original = Field '_snipeCts'
    Check ($null -ne $original) 'Loop did not start'
    Check (-not (Field 'RedeemBtn').IsEnabled) 'Manual redeem was not disabled'
    $core = $type.GetMethod('ExecuteRedeemCoreAsync', $flags)
    $manual = $core.Invoke($window, @($false, [Threading.CancellationToken]::None))
    Check $manual.IsCompleted 'Manual redemption entered an active loop'
    Toggle
    # Cancellation may complete synchronously on the dispatcher. If still pending,
    # a rapid click must retain ownership of the original loop.
    if ($null -ne (Field '_snipeCts')) {
        Check ([object]::ReferenceEquals($original, (Field '_snipeCts'))) 'Stop changed loop ownership'
        Toggle
        Check ($null -eq (Field '_snipeCts') -or [object]::ReferenceEquals($original, (Field '_snipeCts'))) 'Rapid restart created a second loop'
    }
    DrainCancellation
    Check ((Field 'RedeemBtn').IsEnabled) 'UI did not recover after cancellation'
    Check ((Field 'AutoSnipeBtn').IsEnabled) 'Auto retry button stayed disabled after cancellation'
    Toggle
    Check ($policy.RetryAtUtc -ge $deadline) 'Restart cleared the cooldown'
    Toggle
    DrainCancellation
    Write-Output 'PASS: no overlapping manual redemption, rapid stop/start ownership, cancellation, retained cooldown.'
} finally {
    if ($null -ne (Field '_snipeCts')) { (Field '_snipeCts').Cancel() }
    $window.Close()
}

