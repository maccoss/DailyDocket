<#
.SYNOPSIS
  Has Chrome's built-in model (Gemini Nano) draft the same synthetic threads as run-local-model.ps1.

.DESCRIPTION
  For the question of whether Chrome's model could stand in for llama-server (docs/design.md, AI
  help). It starts the installed Chrome headless with a profile of its own, talks to it over the
  DevTools protocol, and asks for one draft per thread through the page's LanguageModel API.

  The first run makes Chrome download the model from Google (about 4 GB) into that profile. Your
  own Chrome profile is not touched: Chrome refuses DevTools connections to the default profile.

  The prompt is New-DraftPrompt, read out of run-local-model.ps1, so both scripts ask the same thing.
  The API gives web pages no temperature, seed or length limit, so drafts vary from run to run; use
  -Repeats to see how much.

  Output goes to spike/out/chrome-nano/<time> (git-ignored): results.csv, drafts.md, environment.json.

.EXAMPLE
  ./run-chrome-nano.ps1 -DownloadOnly
  ./run-chrome-nano.ps1 -Repeats 3
#>
param(
    [string]$Chrome = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe').'(default)',
    [string]$ProfileDir = (Join-Path $PSScriptRoot '..\out\chrome-nano-profile'),
    [string]$Threads = (Join-Path $PSScriptRoot 'threads.json'),
    [int]$Repeats = 1,
    [int]$DownloadTimeoutMinutes = 60,
    [int]$DraftTimeoutSeconds = 300,
    [switch]$DownloadOnly
)

$ErrorActionPreference = 'Stop'
$data = Get-Content $Threads -Raw | ConvertFrom-Json

$ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'run-local-model.ps1'), [ref]$null, [ref]$null)
$function = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'New-DraftPrompt' }, $true)
if (-not $function) { throw 'New-DraftPrompt was not found in run-local-model.ps1.' }
. ([scriptblock]::Create($function.Extent.Text))

New-Item -ItemType Directory -Force $ProfileDir | Out-Null
$ProfileDir = (Resolve-Path $ProfileDir).Path
$page = Join-Path $ProfileDir 'nano.html'
Set-Content $page '<!doctype html><title>nano</title>' -Encoding utf8
$portFile = Join-Path $ProfileDir 'DevToolsActivePort'
Remove-Item $portFile -ErrorAction SilentlyContinue

$script:id = 0
function Invoke-Page([string]$expression, [int]$timeoutSeconds = 30) {
    $script:id++
    # userGesture: Chrome starts the model's download only after a click, which DevTools can stand in for.
    $message = @{ id = $script:id; method = 'Runtime.evaluate'; params = @{ expression = $expression; awaitPromise = $true; returnByValue = $true; userGesture = $true } } | ConvertTo-Json -Depth 5
    $cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($timeoutSeconds))
    $bytes = [Text.Encoding]::UTF8.GetBytes($message)
    $socket.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, $cancel.Token).GetAwaiter().GetResult() | Out-Null
    $buffer = [byte[]]::new(65536)
    while ($true) {
        $stream = [IO.MemoryStream]::new()
        do {
            $r = $socket.ReceiveAsync([ArraySegment[byte]]::new($buffer), $cancel.Token).GetAwaiter().GetResult()
            $stream.Write($buffer, 0, $r.Count)
        } until ($r.EndOfMessage)
        $reply = [Text.Encoding]::UTF8.GetString($stream.ToArray()) | ConvertFrom-Json
        if ($reply.id -ne $script:id) { continue }
        if ($reply.error) { throw $reply.error.message }
        if ($reply.result.exceptionDetails) { throw [string]$reply.result.exceptionDetails.exception.description }
        return $reply.result.result.value
    }
}

$options = "{expectedInputs:[{type:'text',languages:['en']}],expectedOutputs:[{type:'text',languages:['en']}]}"
$process = Start-Process $Chrome -PassThru -ArgumentList @('--headless=new', '--remote-debugging-port=0', '--no-first-run', '--no-default-browser-check', "`"--user-data-dir=$ProfileDir`"", "`"$(([Uri]$page).AbsoluteUri)`"")
$socket = [Net.WebSockets.ClientWebSocket]::new()
try {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path $portFile) -and $watch.Elapsed.TotalSeconds -lt 30) { Start-Sleep -Milliseconds 250 }
    if (-not (Test-Path $portFile)) { throw 'Chrome did not open its DevTools port.' }
    $port = (Get-Content $portFile)[0]
    $target = $null
    while (-not $target -and $watch.Elapsed.TotalSeconds -lt 30) {
        $target = (Invoke-RestMethod "http://127.0.0.1:$port/json") | Where-Object { $_.type -eq 'page' -and $_.url -like '*nano.html' } | Select-Object -First 1
        if (-not $target) { Start-Sleep -Milliseconds 250 }
    }
    $socket.ConnectAsync([Uri]$target.webSocketDebuggerUrl, [Threading.CancellationToken]::None).GetAwaiter().GetResult() | Out-Null

    $state = Invoke-Page "(async()=>typeof LanguageModel==='undefined'?'no API':await LanguageModel.availability($options))()"
    Write-Host "Chrome $((Get-Item $Chrome).VersionInfo.ProductVersion), $([Runtime.InteropServices.RuntimeInformation]::OSArchitecture): $state"
    if ($state -in 'no API', 'unavailable') { throw "Chrome's model cannot be used on this computer ($state)." }

    # create() both downloads the model, when it is missing, and loads it. It runs in the page while
    # this polls, since one DevTools call held open for a whole download would time out.
    $load = [Diagnostics.Stopwatch]::StartNew()
    Invoke-Page "window.n={p:0};LanguageModel.create({...$options,monitor(m){m.addEventListener('downloadprogress',e=>{window.n.p=e.loaded})}}).then(s=>{window.n.w=s.contextWindow??s.inputQuota;s.destroy();window.n.done=true},e=>{window.n.error=String(e)});0" | Out-Null
    $shown = -1
    while ($true) {
        $n = Invoke-Page 'JSON.stringify(window.n)' | ConvertFrom-Json
        if ($n.error) { throw "Chrome could not load the model: $($n.error)" }
        if ($n.done) { break }
        $percent = [int][math]::Floor(100 * $n.p)
        if ($percent -ge $shown + 5) { Write-Host ("  downloaded {0}% at {1:N0} s" -f $percent, $load.Elapsed.TotalSeconds); $shown = $percent }
        if ($load.Elapsed.TotalMinutes -gt $DownloadTimeoutMinutes) { throw 'The model did not finish downloading in time. Run this again to resume.' }
        Start-Sleep -Milliseconds 500
    }
    $loadSeconds = [math]::Round($load.Elapsed.TotalSeconds, 1)
    Write-Host "Ready in $loadSeconds s; context window $($n.w) tokens"
    if ($DownloadOnly) { return }

    $out = Join-Path $PSScriptRoot "..\out\chrome-nano\$(Get-Date -Format yyyyMMdd-HHmmss)"
    New-Item -ItemType Directory -Force $out | Out-Null
    $out = (Resolve-Path $out).Path

    $rows = foreach ($run in 1..$Repeats) {
        foreach ($thread in $data.threads) {
            # The prompt is embedded as a JSON string, which is also a JavaScript string.
            $prompt = New-DraftPrompt $thread | ConvertTo-Json
            $js = @"
(async()=>{const t0=performance.now();const s=await LanguageModel.create($options);const t1=performance.now();
let text='',first=0,chunks=0;
try{for await(const c of s.promptStreaming($prompt,{signal:AbortSignal.timeout($(1000 * $DraftTimeoutSeconds))})){if(!first)first=performance.now();text+=c;chunks++;}
const t2=performance.now();return JSON.stringify({text,chunks,create:(t1-t0)/1000,first:(first-t1)/1000,write:(t2-first)/1000,total:(t2-t0)/1000,used:s.contextUsage??s.inputUsage});}
catch(e){return JSON.stringify({text,problem:String(e)})}finally{s.destroy()}})()
"@
            $r = Invoke-Page $js ($DraftTimeoutSeconds + 60) | ConvertFrom-Json
            [pscustomobject]@{
                run          = $run
                thread       = $thread.name
                load_s       = $loadSeconds
                tokens_used  = $r.used
                first_word_s = [math]::Round([double]$r.first, 1)
                write_s      = [math]::Round([double]$r.write, 1)
                total_s      = [math]::Round([double]$r.total, 1)
                chars        = $r.text.Length
                em_dashes    = ([regex]::Matches($r.text, [char]0x2014)).Count
                unknown_link = $r.text -match 'example\.net'
                problem      = $r.problem
                draft        = $r.text.Trim()
            }
            Write-Host ("  run {0} {1}: first word {2:N1} s, whole draft {3:N1} s {4}" -f $run, $thread.name, $r.first, $r.total, $r.problem)
        }
    }

    $rows | Select-Object * -ExcludeProperty draft | Export-Csv (Join-Path $out 'results.csv')
    $md = [Text.StringBuilder]::new()
    foreach ($thread in $data.threads) {
        [void]$md.AppendLine("# $($thread.name) ($($thread.kind))").AppendLine()
        if ($thread.guidance) { [void]$md.AppendLine("Guidance: $($thread.guidance)").AppendLine() }
        [void]$md.AppendLine('```').AppendLine($thread.conversation).AppendLine('```').AppendLine()
        foreach ($row in $rows | Where-Object thread -eq $thread.name) {
            [void]$md.AppendLine("## Run $($row.run) ($($row.total_s) s) $($row.problem)").AppendLine().AppendLine($row.draft).AppendLine()
        }
    }
    Set-Content (Join-Path $out 'drafts.md') $md.ToString() -Encoding utf8

    $local = Get-Content (Join-Path $ProfileDir 'Local State') -Raw | ConvertFrom-Json
    [ordered]@{
        computer      = $env:COMPUTERNAME
        architecture  = [string][Runtime.InteropServices.RuntimeInformation]::OSArchitecture
        chrome        = (Get-Item $Chrome).VersionInfo.ProductVersion
        contextWindow = $n.w
        onDevice      = $local.optimization_guide.on_device
        modelFiles    = @(Get-ChildItem $ProfileDir -Recurse -File -Filter weights.bin | ForEach-Object { "$($_.FullName.Substring($ProfileDir.Length + 1)) $($_.Length)" })
    } | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $out 'environment.json')

    Write-Host ("Average: first word {0:N1} s, whole draft {1:N1} s" -f ($rows | Measure-Object first_word_s -Average).Average, ($rows | Measure-Object total_s -Average).Average)
    Write-Host "Drafts and timings: $out"
} finally {
    # Browser.close lets Chrome save its state, which a kill would lose; the kill is the fallback.
    if ($socket.State -eq 'Open') {
        $close = [Text.Encoding]::UTF8.GetBytes('{"id":999999,"method":"Browser.close"}')
        try { $socket.SendAsync([ArraySegment[byte]]::new($close), 'Text', $true, [Threading.CancellationToken]::None).Wait(3000) | Out-Null } catch { }
    }
    if (-not $process.WaitForExit(10000)) { Stop-Process -Id $process.Id -Force }
    $socket.Dispose()
}
