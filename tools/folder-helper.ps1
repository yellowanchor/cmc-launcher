# CMC 文件夹助手：由普通权限（Medium）进程运行，替低权限的启动器打开资源管理器。
# 启动器把目标目录写进 CMC/tmp/open-folder.txt，助手轮询并消费它。
$ErrorActionPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$queue = Join-Path $root 'CMC\tmp\open-folder.txt'
$alive = Join-Path $root 'CMC\tmp\helper-alive.txt'
New-Item -ItemType Directory -Force -Path (Join-Path $root 'CMC\tmp') | Out-Null
while ($true) {
  Set-Content -Path $alive -Value (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') -Encoding ASCII
  if (Test-Path $queue) {
    $target = (Get-Content -Path $queue -Raw -Encoding UTF8).Trim()
    Remove-Item -Path $queue -Force
    if ($target -and (Test-Path $target)) {
      Start-Process -FilePath 'explorer.exe' -ArgumentList ('/e,"' + $target + '"')
    }
  }
  Start-Sleep -Milliseconds 350
}
