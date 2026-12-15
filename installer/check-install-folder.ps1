# Setup runs this (as administrator) for an install folder outside Program Files, before installing.
#
# AcerToolkit.Service.exe runs as SYSTEM, so a user who could move the install folder aside could put their own service in
# its place. Setup locks the install folder itself; this checks the folders above it. A user must not be able to rename or
# delete any of them (a drive's root excepted, which can't be), delete what is in them, or change their permissions or
# owner, and they must belong to the administrators. Being able to add files to them is fine: drive roots allow that to
# every user, and it moves nothing. A folder that doesn't exist yet is judged by what it would inherit when Setup makes it.
#
# Exit code: 100 when safe, and only then, so that nothing else (PowerShell failing or blocked, a policy, an error here) can
# pass for it. Otherwise kind * 1000 + how many levels above the install folder the problem is (1 = its parent):
#   1 a link (junction or symbolic link) to another folder, 2 owned by a user, 3 users can move or change it.
# Anything else means the check itself failed, and Setup refuses the folder.
#
# Folders and permissions are read through .NET, not Get-Acl, Test-Path or New-Object: those load modules, which fails
# when Windows PowerShell inherits a PSModulePath that lists PowerShell 7's modules first.
param(
    [Parameter(Mandatory = $true)] [string] $Path
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0

$Sid = [Security.Principal.SecurityIdentifier]
$Delete = 0x10000
# Delete child, change permissions, take ownership, generic all.
$Moving = 0x40 -bor 0x40000 -bor 0x80000 -bor 0x10000000
$ContainerInherit = [Security.AccessControl.InheritanceFlags]::ContainerInherit
$InheritOnly = [Security.AccessControl.PropagationFlags]::InheritOnly
$NoPropagate = [Security.AccessControl.PropagationFlags]::NoPropagateInherit

# SYSTEM, Administrators, services (TrustedInstaller among them), and OWNER RIGHTS (the owner, checked separately).
function Test-Trusted([string] $sid) {
    $sid -eq 'S-1-5-18' -or $sid -eq 'S-1-5-32-544' -or $sid.StartsWith('S-1-5-80-') -or $sid -eq 'S-1-3-4'
}

$above = @()
$folder = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Path).TrimEnd('\'))
while ($folder) {
    $above += $folder
    $folder = [IO.Path]::GetDirectoryName($folder)
}

$passedOn = @() # the rules a folder made here would inherit
for ($i = $above.Count - 1; $i -ge 0; $i--) {
    $dir = $above[$i]
    $levels = $i + 1
    if ([IO.Directory]::Exists($dir)) {
        if ([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::ReparsePoint) {
            exit 1000 + $levels
        }
        $acl = [IO.DirectoryInfo]::new($dir).GetAccessControl()
        if (-not (Test-Trusted $acl.GetOwner($Sid).Value)) {
            exit 2000 + $levels
        }
        $rules = @($acl.GetAccessRules($true, $true, $Sid))
        $applying = @($rules | Where-Object { -not ($_.PropagationFlags -band $InheritOnly) })
        $passedOn = @($rules | Where-Object { $_.InheritanceFlags -band $ContainerInherit })
    }
    else {
        # Setup makes it as administrator: Administrators own it (CREATOR OWNER's rules become theirs).
        $applying = @($passedOn | Where-Object { $_.IdentityReference.Value -ne 'S-1-3-0' })
        $passedOn = @($passedOn | Where-Object { -not ($_.PropagationFlags -band $NoPropagate) })
    }
    $risky = if ($i -eq $above.Count - 1) { $Moving } else { $Moving -bor $Delete }
    foreach ($rule in $applying) {
        if ($rule.AccessControlType -eq 'Allow' -and -not (Test-Trusted $rule.IdentityReference.Value) -and
            ([int]$rule.FileSystemRights -band $risky)) {
            exit 3000 + $levels
        }
    }
}
exit 100
