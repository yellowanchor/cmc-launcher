# CMC 文件夹助手：由普通权限（Medium）进程运行，替低权限的启动器打开资源管理器。
# 启动器把目标目录写进 CMC/tmp/open-folder.txt，助手轮询并消费它。
$ErrorActionPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$tmp = Join-Path $root 'CMC\tmp'
$queue = Join-Path $tmp 'open-folder.txt'
$alive = Join-Path $tmp 'helper-alive.txt'
$log = Join-Path $tmp 'helper.log'
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

function Write-Log([string]$text) {
  $line = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '  ' + $text
  try { [IO.File]::AppendAllText($log, $line + [Environment]::NewLine) } catch {}
  Write-Host $line
}

Write-Log ('helper started, pid=' + $PID + ', root=' + $root)
while ($true) {
  try { [IO.File]::WriteAllText($alive, (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) } catch {}
  if (Test-Path -LiteralPath $queue) {
    $target = ''
    try { $target = ([IO.File]::ReadAllText($queue)).Trim() } catch {}
    Remove-Item -LiteralPath $queue -Force -ErrorAction SilentlyContinue
    if ($target) {
      if (Test-Path -LiteralPath $target) {
        try {
          Start-Process -FilePath 'explorer.exe' -ArgumentList ('/e,"' + $target + '"')
          Write-Log ('opened ' + $target)
        } catch {
          Write-Log ('open failed ' + $target + ' :: ' + $_.Exception.Message)
        }
      } else {
        Write-Log ('missing ' + $target)
      }
    }
  }
  Start-Sleep -Milliseconds 300
}
