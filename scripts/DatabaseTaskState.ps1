# The unattended tasks use local S4U logons. Their account's interactive DPAPI
# keys may be unavailable, so protect task-specific database settings on this
# machine and restrict who can read each encrypted file.
function Write-DatabaseTaskState($directory, $settings, [switch]$Worker) {
    Add-Type -AssemblyName System.Security
    $null = New-Item -ItemType Directory -Path $directory -Force
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in 'S-1-5-18','S-1-5-32-544') {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($sid),'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    if ($Worker) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.WindowsIdentity]::GetCurrent().User,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $directory -AclObject $acl
    $data = @{ Port = $settings.Port }
    $roles = if ($Worker) { 'gc_worker' } else { 'postgres','gc_web','gc_worker' }
    foreach ($role in $roles) {
        $data[$role] = [Net.NetworkCredential]::new('', $settings[$role]).Password
        if (!$data[$role]) { throw "Missing managed database setting for $role." }
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($data | ConvertTo-Json -Compress))
    $path = Join-Path $directory 'database.bin'
    $temp = Join-Path $directory ([guid]::NewGuid().ToString('N'))
    try {
        $cipher = [Security.Cryptography.ProtectedData]::Protect($bytes,$null,'LocalMachine')
        [IO.File]::WriteAllBytes($temp,$cipher)
        if ([IO.File]::Exists($path)) { [IO.File]::Replace($temp,$path,[System.Management.Automation.Language.NullString]::Value) }
        else { [IO.File]::Move($temp,$path) }
    } finally {
        [Array]::Clear($bytes,0,$bytes.Length)
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}

function Read-DatabaseTaskState($directory) {
    Add-Type -AssemblyName System.Security
    $cipher = [IO.File]::ReadAllBytes((Join-Path $directory 'database.bin'))
    $bytes = [Security.Cryptography.ProtectedData]::Unprotect($cipher,$null,'LocalMachine')
    try {
        $data = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
        $settings = @{ Port = [int]$data.Port }
        foreach ($property in $data.PSObject.Properties) {
            if ($property.Name -ne 'Port') {
                $settings[$property.Name] = ConvertTo-SecureString $property.Value -AsPlainText -Force
            }
        }
        return $settings
    } finally { [Array]::Clear($bytes,0,$bytes.Length) }
}
