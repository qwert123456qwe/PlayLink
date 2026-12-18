param([string]$Mode = 'relay', [int]$TcpPort = 25565, [int]$UdpPort = 24642)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path (Join-Path $PSScriptRoot '..\PlayLink.exe')).Path
$py = (Get-Command python -All -ErrorAction SilentlyContinue | Where-Object { $_.CommandType -eq 'Application' -and $_.Source -and (Test-Path -LiteralPath $_.Source) } | Select-Object -First 1).Source
if (-not $py -and (Test-Path 'D:\python\python.exe')) { $py = 'D:\python\python.exe' }
$tmp = Join-Path $env:TEMP ('pl_e2e_' + $Mode + '_' + (Get-Random))
New-Item -ItemType Directory -Force $tmp | Out-Null
$hostLog = Join-Path $tmp 'host.log'
$guestLog = Join-Path $tmp 'guest.log'
$code = 'T' + (Get-Random -Minimum 10000 -Maximum 99999)
# eos 模式：使用本机已保存的 EOS 配置（%APPDATA%\PlayLink\eos_config.txt）优先走 Epic 网络；其他模式强制 --no-eos 保证路径确定
$relayArg = if ($Mode -eq 'relay') { '--relay-only --no-eos' } elseif ($Mode -eq 'eos') { '' } else { '--no-eos' }
$echo = $null; $hp = $null; $gp = $null
try {
    $echo = Start-Process -FilePath $py -ArgumentList "`"$PSScriptRoot\echo_server.py`" 127.0.0.2 $TcpPort $UdpPort" -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 800
    $hp = Start-Process -FilePath $exe -ArgumentList "--cli host --code $code --ports tcp:$TcpPort,udp:$UdpPort --target 127.0.0.2 $relayArg --duration 45 --logfile `"$hostLog`"" -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 2
    $gp = Start-Process -FilePath $exe -ArgumentList "--cli join --code $code --bind 127.0.0.1 $relayArg --duration 38 --logfile `"$guestLog`"" -PassThru -WindowStyle Hidden

    $connected = $false
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 500
        if ((Test-Path $guestLog) -and (Select-String -Path $guestLog -Pattern '\[STATE\] 3 ' -Quiet)) { $connected = $true; break }
        if ((Test-Path $guestLog) -and (Select-String -Path $guestLog -Pattern '\[STATE\] 4 ' -Quiet)) { break }
    }
    Write-Output "mode=$Mode code=$code connected=$connected"
    if (-not $connected) {
        Write-Output '--- guest log ---'; if (Test-Path $guestLog) { Get-Content $guestLog | Select-Object -Last 25 }
        Write-Output '--- host log ---'; if (Test-Path $hostLog) { Get-Content $hostLog | Select-Object -Last 25 }
        exit 2
    }

    # TCP 回显测试（含 8KB 数据，覆盖分片）
    $tcpOk = $false
    try {
        $c = New-Object Net.Sockets.TcpClient
        $c.Connect('127.0.0.1', $TcpPort)
        $c.ReceiveTimeout = 8000; $c.SendTimeout = 8000
        $s = $c.GetStream()
        $msg = [Text.Encoding]::UTF8.GetBytes('hello-playlink-tcp|' + ('A' * 8000) + '|END')
        $s.Write($msg, 0, $msg.Length); $s.Flush()
        $buf = New-Object byte[] $msg.Length
        $got = 0
        while ($got -lt $msg.Length) {
            $n = $s.Read($buf, $got, $msg.Length - $got)
            if ($n -le 0) { break }
            $got += $n
        }
        $tcpOk = ($got -eq $msg.Length) -and ([Text.Encoding]::UTF8.GetString($buf) -eq [Text.Encoding]::UTF8.GetString($msg))
        Write-Output "tcp bytes=$got/$($msg.Length) ok=$tcpOk"
        $c.Close()
    } catch { Write-Output "tcp error: $($_.Exception.Message)" }

    # UDP 回显测试（2 个数据报，其中一个 1400 字节）
    $udpOk = $false
    try {
        $u = New-Object Net.Sockets.UdpClient
        $u.Client.ReceiveTimeout = 8000
        $ep = New-Object Net.IPEndPoint([Net.IPAddress]::Any, 0)
        $m1 = [Text.Encoding]::UTF8.GetBytes('hello-playlink-udp')
        [void]$u.Send($m1, $m1.Length, '127.0.0.1', $UdpPort)
        $r1 = $u.Receive([ref]$ep)
        $m2 = New-Object byte[] 1400
        for ($k = 0; $k -lt $m2.Length; $k++) { $m2[$k] = [byte]($k % 251) }
        [void]$u.Send($m2, $m2.Length, '127.0.0.1', $UdpPort)
        $r2 = $u.Receive([ref]$ep)
        $eq2 = ($r2.Length -eq $m2.Length)
        if ($eq2) { for ($k = 0; $k -lt $m2.Length; $k++) { if ($r2[$k] -ne $m2[$k]) { $eq2 = $false; break } } }
        $udpOk = ([Text.Encoding]::UTF8.GetString($r1) -eq 'hello-playlink-udp') -and $eq2
        Write-Output "udp first=$($r1.Length)B second=$($r2.Length)B ok=$udpOk"
        $u.Close()
    } catch { Write-Output "udp error: $($_.Exception.Message)" }

    $transport = ''
    if (Test-Path $guestLog) {
        $m = Select-String -Path $guestLog -Pattern '\[STATE\] 3 .*transport=(\w+)' | Select-Object -First 1
        if ($m) { $transport = $m.Matches[0].Groups[1].Value }
    }
    Write-Output "transport=$transport"
    if ($Mode -eq 'relay' -and $transport -ne 'relay') { Write-Output 'FAIL: expected relay transport'; exit 3 }
    if ($Mode -eq 'direct' -and $transport -ne 'direct') { Write-Output 'FAIL: expected direct transport'; exit 3 }
    if ($Mode -eq 'eos' -and $transport -ne 'eos') { Write-Output 'FAIL: expected eos transport'; exit 3 }
    if (-not ($tcpOk -and $udpOk)) { Write-Output 'FAIL: traffic'; exit 4 }
    Write-Output "PASS ($Mode)"
    exit 0
}
finally {
    foreach ($p in @($gp, $hp, $echo)) { if ($p -and -not $p.HasExited) { try { $p.Kill() } catch { } } }
}