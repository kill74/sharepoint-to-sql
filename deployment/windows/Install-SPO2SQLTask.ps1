<#
.SYNOPSIS
    Registers the SPO2SQL scheduled task (Windows counterpart of
    deployment/spo2sql.timer on Linux).

.DESCRIPTION
    Creates a daily scheduled task that runs SPO2SQL.Console.exe from the
    publish folder. A failed run must page a human (exit codes 1-5; see
    docs/OPERATIONS.md) — the task is deliberately configured NOT to restart
    repeatedly on failure: multiple instances are ignored and the task stops
    after the execution time limit.

.PARAMETER PublishDir
    Folder containing SPO2SQL.Console.exe (the `dotnet publish` output).
    Must be writable only by the service account.

.PARAMETER At
    Daily trigger time (HH:mm, 24h). Default 02:00.

.PARAMETER TaskName
    Scheduled task name. Default 'SPO2SQL Sync'.

.PARAMETER UserName
    Account the task runs as (DOMAIN\user or machine\user). Defaults to the
    current user. When -Credential is supplied its user name wins and this
    parameter is ignored. Wrong/mismatched accounts are the classic reason
    scheduled syncs silently never fire.

.PARAMETER Credential
    PSCredential for -UserName. When supplied, the task runs whether the
    user is logged on or not (password logon type, stored by Task Scheduler).
    Without it, the task uses Interactive logon and only runs while that
    user is logged on (a warning is printed).

.PARAMETER TimeLimitHours
    Maximum runtime before Task Scheduler stops the task. Default 1.
    Raise this for very large lists (per-list transactions roll back safely
    when stopped, but a nightly run that never finishes syncs nothing).

.EXAMPLE
    .\Install-SPO2SQLTask.ps1 -PublishDir C:\spo2sql -At 02:00 -UserName 'CONTOSO\spo2sql-svc' -Credential (Get-Credential)
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir,

    [ValidatePattern('^\d{2}:\d{2}$')]
    [string]$At = '02:00',

    [string]$TaskName = 'SPO2SQL Sync',

    [string]$UserName = "$env:COMPUTERNAME\$env:USERNAME",

    [PSCredential]$Credential,

    [ValidateRange(1, 24)]
    [int]$TimeLimitHours = 1
)

$ErrorActionPreference = 'Stop'

$exe = Join-Path $PublishDir 'SPO2SQL.Console.exe'
if (-not (Test-Path $exe)) {
    throw "SPO2SQL.Console.exe not found under '$PublishDir'. Publish first: dotnet publish src/SPO2SQL.Console -c Release -r win-x64"
}

# Secrets: set SPO2SQL_* machine/user environment variables (see
# deployment/environment.example) as the *task* account before registering,
# or run `--setup-secrets` once as that account to populate its DPAPI store.
# Never put secrets in this script.

$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $PublishDir
$trigger = New-ScheduledTaskTrigger -Daily -At $At
if ($Credential) {
    $principal = New-ScheduledTaskPrincipal -UserId $Credential.UserName `
        -LogonType Password -RunLevel Limited
    $registerArgs = @{
        User     = $Credential.UserName
        Password = $Credential.GetNetworkCredential().Password
    }
}
else {
    $principal = New-ScheduledTaskPrincipal -UserId $UserName `
        -LogonType Interactive -RunLevel Limited
    $registerArgs = @{}
    Write-Warning "No -Credential supplied: task '$TaskName' runs only while '$UserName' is logged on. Re-run with -Credential for unattended (logged-off) execution."
}

$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries:$false `
    -DontStopIfGoingOnBatteries:$false `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit (New-TimeSpan -Hours $TimeLimitHours) `
    -RestartCount 0

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings @registerArgs -Force | Out-Null

$effectiveUser = if ($Credential) { $Credential.UserName } else { $UserName }
Write-Host "Registered scheduled task '$TaskName' (daily at $At as $effectiveUser, IgnoreNew, ${TimeLimitHours}h limit, no restart-on-failure)."
Write-Host "Pre-flight first (as the task account):  & '$exe' --validate-only"
