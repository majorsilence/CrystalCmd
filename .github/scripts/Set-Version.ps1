#!/usr/bin/env pwsh
# Writes a release version into Directory.Build.props, so every project, package, zip name and
# SBOM built afterwards carries it. Used by .github/workflows/release.yml.
#
# Version is the package version and may carry a prerelease suffix (2.1.0-beta1). AssemblyVersion
# and FileVersion must be purely numeric, so they get the part before the suffix.

param(
	[Parameter(Mandatory = $true)][string]$Path,
	[Parameter(Mandatory = $true)][string]$Version
)

$ErrorActionPreference = "Stop"

if ($Version -notmatch '^(\d+\.\d+\.\d+(\.\d+)?)(-[0-9A-Za-z.-]+)?$') {
	throw "'$Version' is not a version (expected e.g. 2.1.0 or 2.1.0-beta1)"
}
$numeric = $Matches[1]

$xml = [xml](Get-Content $Path -Raw)
$group = $xml.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1
if (-not $group) { throw "No <Version> in $Path" }

$group.Version = $Version
$group.AssemblyVersion = $numeric
$group.FileVersion = $numeric
$xml.Save((Resolve-Path $Path))

Write-Output "Version $Version (assembly/file $numeric) written to $Path"
