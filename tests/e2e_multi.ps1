param([int]$TcpPort = 25565, [int]$UdpPort = 24642)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path (Join-Path $PSScriptRoot '..\PlayLink.exe')).Path
$py = (Get-Command python).Source
$tmp = Join-Path $env:TEMP ('pl_e2e_multi_' + (Get-Random))
New-Item -ItemType Directory -Force $tmp | Out-Null
$code = 'M' + (Get-Random -Minimum 10000 -Maximum 99999)
$echo = $null; $hp = $null; $g1 = $null; $g2 = $null
try {
    $echo = Start-Process -FilePath $py -ArgumentList "`"$PSScriptRoot\echo_server.py`" 127.0.0.2 $TcpPort $UdpPort" -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 800
    $hp = Start-Process -FilePath $exe -ArgumentList "--cli host --code $code --ports tcp:$TcpPort,udp:$UdpPort --target 127.0.0.2 --duration 45 --logfile `"$tmp\host.log`"" -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 2
    $g1 = Start-Process -FilePath $exe -ArgumentList "--cli join --code $code --bind 127.0.0.1 --relay-only --duration 36 --logfile `"$tmp\g1.log`"" -PassThru -WindowStyle Hidden
    $g2 = Start-Process -FilePath $exe -ArgumentList "--cli join --code $code --bind 127.0.0.3 --duration 36 --logfile `"$tmp\g2.log`"" -PassThru -WindowStyle Hidden

    foreach ($pair in @(@('g1', "$tmp\g1.log"), @('g2', "$tmp\g2.log"))) {
        $ok = $false
        for ($i = 0; $i -lt 50; $i++) {
            Start-Sleep -Milliseconds 400
            if ((Test-Path $pair[1]) -and (Select-String -Path $pair[1] -Pattern '\[STATE\] 3 ' -Quiet)) { $ok = $true; break }
        }
        Write-Output "$($pair[0]) connected=$ok"
        if (-not $ok) { Get-Content $pair[1] -ErrorAction SilentlyContinue | Select-Object -Last 15; exit 2 }
    }

    function Test-Echo([string]$ip, [int]$port, [string]$tag) {
        $c = New-Object Net.Sockets.TcpClient
        $c.Connect($ip, $port); $c.ReceiveTimeout = 8000; $c.SendTimeout = 8000
        $s = $c.GetStream()
        $data = [Text.Encoding]::UTF8.GetBytes(($tag + '-' + ('x' * 3000)))
        $s.Write($data, 0, $data.Length); $s.Flush()
        $buf = New-Object byte[] $data.Length; $got = 0
        while ($got -lt $data.Length) { $n = $s.Read($buf, $got, $data.Length - $got); if ($n -le 0) { break }; $got += $n }
        $c.Close()
        return ($got -eq $data.Length) -and ([Text.Encoding]::UTF8.GetString($buf) -eq [Text.Encoding]::UTF8.GetString($data))
    }

    # 两个朋友同时各开 2 条 TCP 连接 + 各发一个 UDP 包
    $jobs = @()
    foreach ($ip in @('127.0.0.1', '127.0.0.3')) {
        $jobs += Start-Job -ScriptBlock {
            param($ip, $tp, $up)
            $res = @()
            foreach ($k in 1..2) {
                try {
                    $c = New-Object Net.Sockets.TcpClient
                    $c.Connect($ip, $tp); $c.ReceiveTimeout = 8000; $c.SendTimeout = 8000
                    $s = $c.GetStream()
                    $data = [Text.Encoding]::UTF8.GetBytes("job-$ip-$k-" + ('y' * 2500))
                    $s.Write($data, 0, $data.Length); $s.Flush()
                    $buf = New-Object byte[] $data.Length; $got = 0
                    while ($got -lt $data.Length) { $n = $s.Read($buf, $got, $data.Length - $got); if ($n -le 0) { break }; $got += $n }
                    $c.Close()
                    $res += ("tcp$k=" + (($got -eq $data.Length) -and ([Text.Encoding]::UTF8.GetString($buf) -eq [Text.Encoding]::UTF8.GetString($data))))
                } catch { $res += "tcp$k=ERR:$($_.Exception.Message)" }
            }
            try {
                $u = New-Object Net.Sockets.UdpClient
                $u.Client.ReceiveTimeout = 8000
                $ep = New-Object Net.IPEndPoint([Net.IPAddress]::Any, 0)
                $m = [Text.Encoding]::UTF8.GetBytes("udp-$ip-" + ('z' * 500))
                [void]$u.Send($m, $m.Length, $ip, $up)
                $r = $u.Receive([ref]$ep)
                $res += ("udp=" + ([Text.Encoding]::UTF8.GetString($r) -eq [Text.Encoding]::UTF8.GetString($m)))
                $u.Close()
            } catch { $res += "udp=ERR:$($_.Exception.Message)" }
            return ($res -join ' ')
        } -ArgumentList $ip, $TcpPort, $UdpPort
    }
    $allOk = $true
    foreach ($j in $jobs) {
        $r = Receive-Job -Job $j -Wait
        Write-Output $r
        if ($r -match 'False|ERR') { $allOk = $false }
    }
    $hsum = Select-String -Path "$tmp\host.log" -Pattern '\[STATUS\]' | Select-Object -Last 1
    Write-Output ("host: " + $hsum.Line)
    if (-not $allOk) { exit 4 }
    Write-Output 'PASS (multi-guest)'
    exit 0
}
finally {
    foreach ($p in @($g2, $g1, $hp, $echo)) { if ($p -and -not $p.HasExited) { try { $p.Kill() } catch { } } }
    Get-Job -ErrorAction SilentlyContinue | Remove-Job -Force -ErrorAction SilentlyContinue
}