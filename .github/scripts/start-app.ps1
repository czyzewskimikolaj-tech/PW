# Dot-sourced by the Windows App jobs. Start-App starts PhotoWeaving.App.exe with a startup report, waits with a
# limit, reads the key=value report back and returns it as a hashtable; a non-zero exit code or a report without
# result=ok is a ::error:: and throws.
# WinExe does not block the console: it is started as a process and its exit code is read;
# --exit-after counts from Opened, 6000 ms leaves room for the first raster frame of the canvas.
function Start-App([string]$exe, [string]$name, [string]$work, [string[]]$extra) {
  New-Item -ItemType Directory -Force $work | Out-Null
  $report = Join-Path $work "start-$name.txt"
  $psi = [Diagnostics.ProcessStartInfo]::new($exe)
  foreach ($a in @('--exit-after', '6000', '--startup-report', $report) + $extra) { $psi.ArgumentList.Add($a) }
  $psi.UseShellExecute = $false
  $psi.RedirectStandardError = $true
  $p = [Diagnostics.Process]::Start($psi)
  $stderr = $p.StandardError.ReadToEndAsync()
  if (-not $p.WaitForExit(60000)) {
    $p.Kill($true)
    Write-Host "::error title=App.exe start ($name)::no exit within 60 s"
    throw "App.exe ($name) did not exit within 60 s"
  }
  $p.WaitForExit()
  $code = $p.ExitCode
  if ($stderr.Result) { Write-Host "--- stderr $name"; Write-Host $stderr.Result }
  $kv = @{}
  if (Test-Path $report) {
    $text = Get-Content -Raw -Encoding utf8 $report
    Write-Host "--- startup report $name (exit $code)"
    Write-Host $text
    foreach ($line in $text -split "`n") {
      $k, $v = $line.Split('=', 2)
      if ($null -ne $v) { $kv[$k] = $v.TrimEnd("`r") }
    }
  } else {
    Write-Host "--- no startup report $name (exit $code)"
  }
  if ($code -ne 0 -or $kv['result'] -ne 'ok') {
    Write-Host "::error title=App.exe start ($name)::exit $code, result=$($kv['result']) $($kv['error_type']): $($kv['error_message'])"
    throw "App.exe ($name) failed"
  }
  Write-Host "::notice title=App.exe start ($name)::render_mode=$($kv['render_mode']), canvas_gpu=$($kv['canvas_gpu']), gl_renderer=$($kv['gl_renderer']), first frame $($kv['first_frame_ms']) ms (since Main $($kv['first_frame_since_main_ms']) ms), single_file=$($kv['single_file']), ui_culture=$($kv['ui_culture'])"
  return $kv
}
