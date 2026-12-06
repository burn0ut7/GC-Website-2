# Earlier installations used a single log in the managed data root.
function Get-ManagedPostgresLog([string]$DataRoot) {
    $folder = @((Join-Path $DataRoot 'postgres-logs'),(Join-Path $DataRoot 'postgres-data\log'))
    $latest = Get-ChildItem -LiteralPath $folder -Filter 'gc-startup-*.log' -File -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
    if ($latest) { return $latest.FullName }
    return Join-Path $DataRoot 'postgres.log'
}
