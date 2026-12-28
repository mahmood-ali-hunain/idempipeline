<#
 Captures docs/screenshots/*.png from the running stack (docker compose up -d).
 Requires headless Edge or Chrome. Usage: pwsh scripts/capture-demo.ps1
#>
param([string]$Base = "http://localhost:5080", [string]$Key = "demo-shot-001", [string]$Tenant = "demo-tenant")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root "docs/screenshots"; New-Item -ItemType Directory -Force $out | Out-Null
$browser = @("C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe","C:\Program Files\Microsoft\Edge\Application\msedge.exe","C:\Program Files\Google\Chrome\Application\chrome.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $browser) { throw "No Edge/Chrome found" }
$tmp = Join-Path ([IO.Path]::GetTempPath()) "idem-shots"; New-Item -ItemType Directory -Force $tmp | Out-Null
function Shot($url, $png, $w = 1200, $h = 700) {
  & $browser --headless=new --disable-gpu --hide-scrollbars "--window-size=$w,$h" "--screenshot=$png" $url | Out-Null
}
function Esc($s) { [Net.WebUtility]::HtmlEncode($s) }
function Page($title, $body, $file) {
  $html = "<html><body style='margin:0;background:#0d1117;color:#e6edf3;font:14px Consolas,monospace;padding:24px'><h2 style='font:600 18px Segoe UI;color:#58a6ff'>$(Esc $title)</h2>$body</body></html>"
  Set-Content $file $html -Encoding utf8
}
# 1. health
$health = (Invoke-WebRequest "$Base/health/ready" -UseBasicParsing)
Page "GET /health/ready  ->  $($health.StatusCode)" "<pre>$(Esc $health.Content)</pre>" "$tmp/health.html"
Shot "file:///$($tmp -replace '\\','/')/health.html" "$out/health-ready.png" 1200 500
# 2. metrics (first 25 lines)
$m = (Invoke-WebRequest "$Base/metrics" -UseBasicParsing).Content -split "`n" | Select-Object -First 25
Page "GET /metrics  (first 25 lines)" "<pre>$(Esc ($m -join "`n"))</pre>" "$tmp/metrics.html"
Shot "file:///$($tmp -replace '\\','/')/metrics.html" "$out/metrics.png" 1200 650
# 3. duplicate demo
function Post {
  $r = Invoke-WebRequest "$Base/api/charges" -Method Post -UseBasicParsing -ContentType "application/json" -Headers @{"Idempotency-Key"=$Key;"X-Tenant-Id"=$Tenant} -Body '{"amount":12.34,"currency":"USD"}'
  "$([int]$r.StatusCode) $($r.StatusDescription)`n$($r.Content)"
}
$p1 = Post; $p2 = Post
$g = Invoke-WebRequest "$Base/api/charges" -UseBasicParsing -Headers @{"X-Tenant-Id"=$Tenant}
$req = "POST /api/charges`nIdempotency-Key: $Key`nX-Tenant-Id: $Tenant`n{`"amount`":12.34,`"currency`":`"USD`"}"
$body = "<h3 style='color:#8b949e'>1. First request</h3><pre>$(Esc $req)`n`n<b style='color:#3fb950'>$(Esc $p1)</b></pre>" +
 "<h3 style='color:#8b949e'>2. Identical retry (same key)</h3><pre><b style='color:#d29922'>$(Esc $p2)</b></pre>" +
 "<h3 style='color:#8b949e'>3. GET /api/charges (X-Tenant-Id: $Tenant)</h3><pre>$(Esc "$([int]$g.StatusCode)`n$($g.Content)")</pre>"
Page "Duplicate request demo: exactly one charge" $body "$tmp/dup.html"
Shot "file:///$($tmp -replace '\\','/')/dup.html" "$out/duplicate-demo.png" 1200 900
Get-ChildItem $out | Select-Object Name, Length
