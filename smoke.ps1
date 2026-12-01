$exe = Join-Path $PSScriptRoot 'bin\Debug\net8.0-windows\CrossCut.exe'
if (-not (Test-Path $exe)) { Write-Output "MISSING $exe"; exit 1 }

$proc = Start-Process -FilePath $exe -PassThru
Start-Sleep -Seconds 6

$live = Get-Process -Id $proc.Id -ErrorAction SilentlyContinue
if ($null -eq $live) {
  Write-Output "EXITED early"
  exit 1
}

$live.Refresh()
Write-Output ("ALIVE pid={0} title='{1}' handle={2} mem={3:N0}KB" -f $live.Id, $live.MainWindowTitle, $live.MainWindowHandle, ($live.WorkingSet64 / 1KB))

Stop-Process -Id $proc.Id -Force
Write-Output "CLOSED $($proc.Id)"
