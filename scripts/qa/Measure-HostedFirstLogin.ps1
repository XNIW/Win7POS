#Requires -RunAsAdministrator
#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'The offline startup rehearsal requires an isolated hosted Windows runner.'
}
$exe = (Resolve-Path -LiteralPath $Executable).Path
$root = Join-Path $env:RUNNER_TEMP ('pos-first-login-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$trace = Join-Path $root 'logs/startup-trace.log'
$env:WIN7POS_DATA_DIR = $root
$env:WIN7POS_ADMIN_WEB_BASE_URL = 'http://127.0.0.1:9'
foreach ($profile in Get-NetFirewallProfile -PolicyStore ActiveStore) {
    if ($profile.Enabled -ne 'True') { Set-NetFirewallProfile -Profile $profile.Name -Enabled True }
}
if ((Get-Service MpsSvc).Status -ne 'Running' -or @(Get-NetFirewallProfile -PolicyStore ActiveStore | Where-Object Enabled -ne 'True').Count) {
    throw 'The disposable runner cannot enforce the offline test.'
}
$rule = New-NetFirewallRule -DisplayName ('QA Win7POS offline ' + [Guid]::NewGuid()) -Program $exe -Direction Outbound -Action Block
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class OwnedLoginWindow {
    private delegate bool Visitor(IntPtr window, IntPtr context);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Visitor visitor, IntPtr context);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint relation);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint msg, IntPtr w, IntPtr l);
    public static IntPtr Find(int pid) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((window, ignored) => {
            uint actual, ownerPid;
            GetWindowThreadProcessId(window, out actual);
            IntPtr owner = GetWindow(window, 4); // GW_OWNER
            if (actual != pid || owner == IntPtr.Zero || !IsWindowVisible(window) || !IsWindowEnabled(window)) return true;
            GetWindowThreadProcessId(owner, out ownerPid);
            if (ownerPid != pid || IsWindowEnabled(owner)) return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }
    public static bool Close(int pid, IntPtr window) {
        return window != IntPtr.Zero && window == Find(pid) && PostMessage(window, 0x10, IntPtr.Zero, IntPtr.Zero);
    }
}
'@
try {
    $effective = Get-NetFirewallRule -Name $rule.Name -PolicyStore ActiveStore
    if ($effective.Enabled -ne 'True' -or $effective.Action -ne 'Block' -or $effective.Direction -ne 'Outbound' -or
        ($effective | Get-NetFirewallApplicationFilter).Program -ine $exe) {
        throw 'The outbound block must apply to the installed executable.'
    }
    foreach ($launch in 'freshData','repeatLaunch') {
        $previousLines = if (Test-Path -LiteralPath $trace) { @(Get-Content -LiteralPath $trace).Count } else { 0 }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $process = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru
        try {
            do {
                if ($process.HasExited) { throw "Installed process exited before first login on $launch." }
                if ($clock.Elapsed.TotalSeconds -gt 60) { throw "First login was not visible within the rehearsal timeout on $launch." }
                Start-Sleep -Milliseconds 50
                $dialog = [OwnedLoginWindow]::Find($process.Id)
                $lines = if ($dialog -ne [IntPtr]::Zero -and (Test-Path -LiteralPath $trace)) {
                    @(Get-Content -LiteralPath $trace | Select-Object -Skip $previousLines)
                }
            } until ($dialog -ne [IntPtr]::Zero -and ($lines -match 'DB init end') -and ($lines -match 'POS access dialog about to open'))
            $clock.Stop()
            if (-not [OwnedLoginWindow]::Close($process.Id,$dialog)) { throw 'The first-login dialog could not be closed.' }
            if (-not $process.WaitForExit(30000) -or $process.ExitCode -ne 0) { throw 'Normal exit after closing first login failed.' }
            if (-not (Test-Path -LiteralPath (Join-Path $root 'pos.db') -PathType Leaf)) { throw 'The synthetic POS database is missing.' }
            [pscustomobject]@{launch=$launch;elapsedMs=[Math]::Round($clock.Elapsed.TotalMilliseconds,1);visibleModal=$true;databaseReady=$true;outboundBlockVerified=$true;exit=$process.ExitCode}
        } finally {
            if (-not $process.HasExited) { $process.Kill(); $null=$process.WaitForExit(10000) }
            $process.Dispose()
        }
    }
} finally {
    $rule | Remove-NetFirewallRule
}
