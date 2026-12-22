#requires -Version 7.0
[CmdletBinding()]
param([int] $Port = 5391, [switch] $KeepRunning, [string] $Artifacts = '.artifacts/release/admin')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not [IO.Path]::IsPathRooted($Artifacts)) { $Artifacts = Join-Path $repo $Artifacts }
$Artifacts = [IO.Path]::GetFullPath($Artifacts)
New-Item -ItemType Directory -Force $Artifacts | Out-Null
$name = 'co-smoke-' + [Guid]::NewGuid().ToString('N').Substring(0, 10)
$origin = "$name-origin"
$apiKey = [Guid]::NewGuid().ToString("N")
$admin = "$name-admin"
$proxy = "$name-proxy"
$containers = [Collections.Generic.List[string]]::new()
$succeeded = $false
function Invoke-SmokeDocker([string[]] $Arguments) {
    $output = & docker @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Docker failed: $output" }
    return $output
}
function Request([string] $Path, [switch] $Authenticated) {
    $headers = @{}
    if ($Authenticated) { $headers.Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('operator:smoke-only')) }
    Invoke-WebRequest "http://127.0.0.1:$Port$Path" -Headers $headers -SkipHttpErrorCheck -TimeoutSec 10
}
try {
    Invoke-SmokeDocker @('network', 'create', $name) | Out-Null
    $sample = Join-Path $repo 'samples/CacheOrchestrator.Minimal/bin/Release/net10.0'
    $containers.Add($origin)
    Invoke-SmokeDocker @('run', '-d', '--name', $origin, '--network', $name, '--mount', "type=bind,source=$sample,target=/app,readonly", '-w', '/app',
        '-e', 'Cache__Admin__Enabled=true', '-e', "Cache__Admin__ApiKey=$apiKey",
        'mcr.microsoft.com/dotnet/aspnet:10.0', 'dotnet', 'CacheOrchestrator.Minimal.dll', '--urls', 'http://+:8080') | Out-Null
    @{
        AdminConsole = @{
            RequestTimeoutMs = 1000; DownReprobeSeconds = 5
            Instances = @(@{ id = 'healthy'; url = "http://${origin}:8080" }, @{ id = 'offline'; url = 'http://127.0.0.1:1' })
            Metrics = @{ Enabled = $false }
        }
    } | ConvertTo-Json -Depth 6 | Set-Content "$Artifacts/appsettings.smoke.json"
    $containers.Add($admin)
    Invoke-SmokeDocker @('run', '-d', '--name', $admin, '--network', $name, '--mount', "type=bind,source=$Artifacts/appsettings.smoke.json,target=/app/appsettings.Production.json,readonly",
        '-e', "AdminConsole__ApiKey=$apiKey", '-e', 'AdminConsole__AllowUnauthenticated=true', '-e', "AllowedHosts=$admin",
        'cacheorchestrator-admin-console:verify') | Out-Null
    # Without the explicit flag the image must refuse to listen on all interfaces.
    $refused = "$name-refused"
    $containers.Add($refused)
    Invoke-SmokeDocker @('run', '-d', '--name', $refused, 'cacheorchestrator-admin-console:verify') | Out-Null
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        $state = Invoke-SmokeDocker @('inspect', '--format', '{{.State.Status}} {{.State.ExitCode}}', $refused)
        if ("$state".StartsWith('exited')) { break }
        Start-Sleep -Milliseconds 500
    }
    if ("$state" -notmatch '^exited [1-9]' -or -not ((& docker logs $refused 2>&1) -match 'AllowUnauthenticated')) {
        throw "Console started without protection: $state"
    }
    # Disposable credentials for a real Basic-auth reverse proxy. No product API key
    # reaches the browser; all paths, including static assets/OpenAPI, are protected.
    $hash = [Convert]::ToBase64String([Security.Cryptography.SHA1]::HashData([Text.Encoding]::UTF8.GetBytes('smoke-only')))
    "operator:{SHA}$hash" | Set-Content "$Artifacts/htpasswd"
    @"
events {}
http {
  server {
    listen 8080;
    auth_basic "Admin smoke";
    auth_basic_user_file /etc/nginx/htpasswd;
    location / { proxy_pass http://${admin}:8080; }
  }
}
"@ | Set-Content "$Artifacts/nginx.conf"
    $containers.Add($proxy)
    Invoke-SmokeDocker @('run', '-d', '--name', $proxy, '--network', $name, '-p', "127.0.0.1:${Port}:8080",
        '--mount', "type=bind,source=$Artifacts/nginx.conf,target=/etc/nginx/nginx.conf,readonly",
        '--mount', "type=bind,source=$Artifacts/htpasswd,target=/etc/nginx/htpasswd,readonly", 'nginx:1.28-alpine') | Out-Null
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        try { if ((Request '/health' -Authenticated).StatusCode -eq 200) { $ready = $true; break } } catch { }
        Start-Sleep -Milliseconds 500
    }
    if (-not $ready) { throw 'Admin image did not become ready.' }
    foreach ($path in '/', '/api/instances', '/openapi/v1.json') {
        if ((Request $path).StatusCode -ne 401) { throw "Proxy failed to protect $path" }
        if ((Request $path -Authenticated).StatusCode -ne 200) { throw "Authenticated request failed: $path" }
    }
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        $response = Request '/api/instances' -Authenticated
        if ($response.StatusCode -ne 200) { throw "Instances returned HTTP $($response.StatusCode)" }
        $rows = $response.Content | ConvertFrom-Json -NoEnumerate
        $ready = $rows -is [array] -and $rows.Count -eq 2 -and
            @($rows | Where-Object { $_.id -ceq 'healthy' -and $_.status -ceq 'Healthy' -and $_.reportedInstanceId -ceq 'local-minimal' -and $_.emitDiagnosticsHeaders -eq $true }).Count -eq 1 -and
            @($rows | Where-Object { $_.id -ceq 'offline' -and $_.status -ceq 'Down' }).Count -eq 1
        if ($ready) { break }
        Start-Sleep -Milliseconds 500
    }
    $response.Content | Set-Content "$Artifacts/instances.json"
    if (-not $ready) { throw "Unexpected origin status: $($response.Content)" }
    $catalog = Request '/api/domain-settings/catalog' -Authenticated
    if ($catalog.StatusCode -ne 200 -or $catalog.Content.Contains($apiKey) -or $catalog.Content -match 'MaxItemBytes') {
        throw 'Catalog unavailable or exposes removed/sensitive data.'
    }
    $settings = ($catalog.Content | ConvertFrom-Json).settings
    if ($settings -isnot [array] -or $settings.id -cnotcontains 'dataCache.ttlSeconds') { throw 'Missing dataCache.ttlSeconds.' }
    if ((Request '/' -Authenticated).Content.Contains($apiKey)) { throw 'Upstream API key exposed in page.' }
    if ($KeepRunning) {
        @{ containers = $containers.ToArray(); network = $name; port = $Port } | ConvertTo-Json | Set-Content "$Artifacts/running.json"
        Write-Output "Admin browser fixture ready at http://127.0.0.1:$Port (operator / smoke-only). Cleanup ownership: $Artifacts/running.json"
    }
    else {
        Invoke-SmokeDocker @('stop', $origin) | Out-Null
        $down = Request '/api/instances' -Authenticated
        if ($down.StatusCode -ne 200) { throw "Instances returned HTTP $($down.StatusCode)" }
        $rows = $down.Content | ConvertFrom-Json -NoEnumerate
        if ($rows -isnot [array] -or $rows.Count -ne 2 -or @($rows | Where-Object status -ceq 'Down').Count -ne 2) {
            throw "Expected both origins down: $($down.Content)"
        }
        $offline = Request '/api/domain-settings/catalog' -Authenticated
        if ($offline.StatusCode -ne 200) { throw "All-down catalog returned HTTP $($offline.StatusCode)" }
        $settings = ($offline.Content | ConvertFrom-Json).settings
        if ($settings -isnot [array] -or $settings.Count -ne 0) { throw 'All-down catalog must be empty.' }
        Write-Output 'Admin image smoke passed: proxy authentication, real origin, partial outage, all-down catalog and no API-key exposure.'
    }
    $succeeded = $true
}
finally {
    foreach ($container in $containers) { & docker logs $container *> "$Artifacts/$container.log" }
    if (-not $KeepRunning -or -not $succeeded) {
        foreach ($container in $containers) { & docker rm -f $container | Out-Null }
        & docker network rm $name | Out-Null
    }
}
