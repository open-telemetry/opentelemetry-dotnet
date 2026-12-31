param(
  [Parameter()][string]$coyoteVersion,
  [Parameter(Mandatory=$true)][string]$testProjectName,
  [Parameter(Mandatory=$true)][string]$targetFramework,
  [Parameter()][string]$categoryName="CoyoteConcurrencyTests",
  [Parameter()][string]$configuration="Release"
)

$ErrorActionPreference = "Stop"
$InformationPreference = "Continue"

$env:OTEL_RUN_COYOTE_TESTS = 'true'

$rootDirectory = Get-Location

if (-not $coyoteVersion) {
    # The rewriter and the test runtime must use the same Coyote version.
    $packageVersions = [xml](Get-Content -LiteralPath "$rootDirectory/Directory.Packages.props" -Raw)
    $coyoteVersion = $packageVersions.SelectSingleNode("/Project/ItemGroup/PackageVersion[@Include='Microsoft.Coyote']/@Version").Value
    if (-not $coyoteVersion) {
        throw "Microsoft.Coyote version is missing from Directory.Packages.props"
    }
}

$coyoteToolPath = Join-Path $rootDirectory "artifacts/tools/coyote/$targetFramework/$coyoteVersion"

Write-Information "Install Coyote CLI for $targetFramework..."
dotnet tool install Microsoft.Coyote.CLI --tool-path $coyoteToolPath --version $coyoteVersion --framework $targetFramework

if ($LASTEXITCODE -ne 0) {
    throw "Microsoft.Coyote.CLI installation failed with exit code $LASTEXITCODE"
}

Write-Information "Build $testProjectName project..."
dotnet build "$rootDirectory/test/$testProjectName/$testProjectName.csproj" --configuration $configuration

if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}

$artifactsPath = Join-Path $rootDirectory "artifacts/bin/$testProjectName/$($configuration.ToLowerInvariant())_$targetFramework"

Write-Information "Generating Coyote rewriting options JSON file..."
$assemblies = Get-ChildItem $artifactsPath -Filter OpenTelemetry*.dll | ForEach-Object {$_.Name}

$RewriteOptionsJson = @{}
[void]$RewriteOptionsJson.Add("AssembliesPath", $artifactsPath)
[void]$RewriteOptionsJson.Add("Assemblies", $assemblies)
$RewriteOptionsJson | ConvertTo-Json -Compress | Set-Content -Path "$rootDirectory/test/$testProjectName/rewrite.coyote.json"

Write-Information "Running Coyote rewrite..."
& "$coyoteToolPath/coyote" rewrite "$rootDirectory/test/$testProjectName/rewrite.coyote.json"

if ($LASTEXITCODE -ne 0) {
    throw "coyote rewrite failed with exit code $LASTEXITCODE"
}

Write-Information "Executing re-written binary..."
dotnet "$artifactsPath/$testProjectName.dll" --filter "CategoryName=$categoryName"

if ($LASTEXITCODE -ne 0) {
    throw "Test run failed with exit code $LASTEXITCODE"
}
