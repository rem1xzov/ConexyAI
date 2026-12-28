# OPENCODE_TASK: запуск Qwen4-35B-A3B UD-IQ2_XS на 16 ГБ RAM + RTX 3050 4 ГБ.
# Требует llama.cpp >= b12971 (qwen4): распакован в D:\llama.cpp (b12977).
# PLE n-грамм-таблица (~10.7 ГиБ) целиком на CPU (-ot per_layer_token_embd=CPU),
# на GPU — только сколько влезет в 4 ГБ VRAM (-ngl подбирается по факту запуска).
$exe = Get-ChildItem D:\llama.cpp -Recurse -Filter 'llama-server.exe' | Select-Object -First 1 -ExpandProperty FullName
$model = 'D:\models\Qwen4-35B-A3B-abliterated-UD-IQ2_XS\Qwen4-35B-A3B-abliterated-UD-IQ2_XS-00001-of-00002.gguf'
& $exe -m $model `
  -ot per_layer_token_embd=CPU `
  -ngl 8 `
  -c 4096 `
  --host 127.0.0.1 --port 8080 `
  --mmproj 'D:\models\Qwen4-35B-A3B-abliterated-UD-IQ2_XS\mmproj-BF16.gguf'