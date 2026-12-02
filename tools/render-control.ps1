param(
    [Parameter(Mandatory=$true)][ValidateRange(1,65535)][int]$Port,
    [Parameter(Mandatory=$true)][ValidateSet('start','status','cancel')][string]$Command,
    [string]$RequestId = [Guid]::NewGuid().ToString('N'),
    [string]$JobId
)
# Copy the session token from the in-game control panel into this process's SR_RENDER_TOKEN environment variable.
# Retain RequestId when retrying an uncertain response; cancel always requires the logical JobId.
$ErrorActionPreference = 'Stop'
$token = $env:SR_RENDER_TOKEN
if ([string]::IsNullOrEmpty($token)) { throw 'Set SR_RENDER_TOKEN to the token shown in the render control panel.' }
if ($Command -eq 'cancel' -and [string]::IsNullOrEmpty($JobId)) { throw 'cancel requires -JobId.' }
$request = @{ version = 1; token = $token; command = $Command; requestId = $RequestId }
if ($JobId) { $request.jobId = $JobId }
$client = New-Object Net.Sockets.TcpClient
try {
    if (-not $client.ConnectAsync('127.0.0.1', $Port).Wait(5000)) { throw 'Connection deadline exceeded.' }
    $stream = $client.GetStream()
    $stream.ReadTimeout = 11000
    $stream.WriteTimeout = 5000
    $data = [Text.Encoding]::UTF8.GetBytes(($request | ConvertTo-Json -Compress) + "`n")
    $stream.Write($data, 0, $data.Length)
    $reply = New-Object IO.MemoryStream
    try {
        while ($true) {
            $value = $stream.ReadByte()
            if ($value -lt 0) { throw 'Connection closed before the response.' }
            if ($value -eq 10) { break }
            if ($reply.Length -ge 16384) { throw 'Response exceeds the protocol limit.' }
            $reply.WriteByte([byte]$value)
        }
        $json = [Text.Encoding]::UTF8.GetString($reply.ToArray())
        $result = $json | ConvertFrom-Json
        $json
        if (-not $result.ok) { exit 1 }
    } finally { $reply.Dispose() }
} finally { $client.Dispose() }
