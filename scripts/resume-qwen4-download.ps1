# OPENCODE_TASK: докачка сплита Qwen4-35B-A3B UD-IQ2_XS после переименования репозитория
# SC117/...-UD-IQ2_XS -> SC117/Qwen4-35B-A3B-abliterated-UD-GGUF (файлы байт-в-байт те же).
# curl -C - продолжает с текущего размера; --retry лечит обрывы транспорта (прежний агент
# ловил EOF на Invoke-WebRequest и hf/xet). Запускать фоном, прогресс — в выводе ниже.
$ErrorActionPreference = 'Continue'
$dir = 'D:\models\Qwen4-35B-A3B-abliterated-UD-IQ2_XS'
$base = 'https://huggingface.co/SC117/Qwen4-35B-A3B-abliterated-UD-GGUF/resolve/main/UD-IQ2_XS/'
$parts = @(
  @{ name = 'Qwen4-35B-A3B-abliterated-UD-IQ2_XS-00001-of-00002.gguf'; size = 12954108000 },
  @{ name = 'Qwen4-35B-A3B-abliterated-UD-IQ2_XS-00002-of-00002.gguf'; size = 11520258240 }
)
foreach ($p in $parts) {
  $out = Join-Path $dir $p.name
  for ($attempt = 1; $attempt -le 40; $attempt++) {
    $have = (Get-Item $out -ErrorAction SilentlyContinue).Length
    if ($have -ge $p.size) { break }
    Write-Output ("{0} attempt {1}: {2:N0} / {3:N0}" -f $p.name, $attempt, $have, $p.size)
    curl.exe -sS -L -C - --retry 6 --retry-delay 4 --retry-all-errors --connect-timeout 30 `
      --speed-limit 1024 --speed-time 60 -o $out ($base + $p.name)
    $code = $LASTEXITCODE
    Write-Output ("{0} curl exit {1}" -f $p.name, $code)
    if ($code -eq 0) { break }
    Start-Sleep -Seconds 5
  }
  $final = (Get-Item $out -ErrorAction SilentlyContinue).Length
  Write-Output ("DONE {0}: {1:N0} / {2:N0}" -f $p.name, $final, $p.size)
}
Write-Output 'ALL PARTS PROCESSED'