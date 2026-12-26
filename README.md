# TypeWhisper Plugin: GigaAM-v4 (Local CPU ONNX)

Неофициальный локальный плагин (`com.local.gigaam-v4`) для **TypeWhisper for Windows 1.3.0+**, добавляющий распознавание речи **GigaAM-v4 RNN-T int8** (русский + английский, автоматическая пунктуация и регистр) полностью на **CPU** через ONNX Runtime.

> **English summary:** Unofficial portable local plugin for TypeWhisper for Windows 1.3.0+ that runs **GigaAM-v4 RNN-T (`int8` ONNX)** on CPU via ONNX Runtime (Russian + English, automatic punctuation/capitalization, zero GPU/VRAM, `allow_spinning=0`, configurable `1-8` CPU threads, pure C# STFT/log-mel + minimal SentencePiece reader).

## Зачем нужен
- Официальный плагин `com.typewhisper.gigaam` для Windows поддерживает GigaAM v3 (только русский).
- **GigaAM-v4** значительно точнее на русском (особенно на IT-терминах) и дополнительно понимает английский.
- В отличие от `Whisper large-v3-turbo`, модель int8 весит ~244 МБ, не занимает VRAM и работает с `session.intra_op.allow_spinning = 0` и `session.inter_op.allow_spinning = 0` - в простое 0% CPU.
- Весь инференс (log-mel, ONNX encoder, ONNX advance-декодер и SentencePiece-токенизатор) реализован на чистом C# внутри TypeWhisper, без Python-серверов в фоне.

## Замеры на desktop CPU (i7-13700K, через TypeWhisper `/v1/transcribe`)

| Тест | Потоки CPU | Холодный запуск | Тёплый прогон | Скорость |
| :--- | :---: | :---: | :---: | :---: |
| RU (14.53 с) | 3 | 1258 мс | 261.3 мс | **55.6x RT** |
| EN (7.38 с) | 3 | - | 127.8 мс | **57.7x RT** |
| RU (14.53 с) | 8 | 1172 мс | **180.4 мс** | **80.6x RT** |
| EN (7.38 с) | 8 | - | **121.2 мс** | **60.9x RT** |

Для сравнения: штатный плагин `TypeWhisper.Plugin.GigaAm` (v3) использует `Environment.ProcessorCount / 2` (12 потоков на 24-поточном CPU) без отключения spin-wait.

## Модель
Загружается при первом использовании из закреплённого коммита [`ai-babai/gigaam-v4-onnx`](https://huggingface.co/ai-babai/gigaam-v4-onnx/tree/main/rnnt) (`b383b237364db47ff2e0682cde51be5396c97b7b`) с проверкой размера и SHA-256:
- `v4_rnnt_encoder.int8.onnx` (231.3 МБ)
- `v4_rnnt_advance.onnx` (12.2 МБ)
- `v4_rnnt_mel.npz` (42 КБ)
- `v4_rnnt_e2e_tokenizer.model` (14 КБ)

Веса моделей не входят в репозиторий и релизный архив.

## Требования
- Windows 10/11 x64
- TypeWhisper for Windows 1.3.0+ (`%LOCALAPPDATA%\TypeWhisper\current\TypeWhisper.PluginSDK.dll`)
- `.NET 11 SDK` (только при сборке из исходников)

## Установка из релиза (PowerShell)
1. Скачай `com.local.gigaam-v4-1.0.0-win-x64.zip` из раздела **Releases** (при желании проверь хэш по `.sha256`).
2. Закрой TypeWhisper.
3. Распакуй содержимое архива в:
   ```text
   %LOCALAPPDATA%\TypeWhisper-WinUI\PluginPackages\packages\4f8e91c7d3b24a6e91c0f4d8b2a5e701\
   ```
4. Добавь запись в `%LOCALAPPDATA%\TypeWhisper-WinUI\PluginPackages\installed.json`:
   ```json
   "com.local.gigaam-v4": {
     "directory": "4f8e91c7d3b24a6e91c0f4d8b2a5e701",
     "version": "1.0.0",
     "pendingDirectory": null,
     "pendingVersion": null,
     "updateWarning": null
   }
   ```
5. Запусти TypeWhisper, включи **GigaAM v4 (Local CPU)** в настройках плагинов, скачай модель (`gigaam-v4-e2e-rnnt`) и выбери её активной.

## Сборка и установка из исходников
```powershell
pwsh -NoProfile -File install.ps1 -CpuThreads 8 -SetActive
```
Дополнительные флаги `install.ps1`:
- `-PackageOnly` - только собрать `dist/com.local.gigaam-v4-1.0.0-win-x64.zip` и `.sha256`.
- `-SkipRestart` - не перезапускать TypeWhisper автоматически.
- `-CpuThreads <1..16>` - задать лимит потоков CPU по умолчанию (`8`).
- `-SetActive` - сразу назначить плагин активным провайдером диктовки.

Если TypeWhisper установлен в нестандартную папку, передай путь к SDK:
```powershell
dotnet build TypeWhisper.Plugin.GigaAmV4.csproj -c Release -p:TypeWhisperSdkDir="C:\path\to\TypeWhisper\current"
```

## Настройка потоков CPU
По умолчанию используется `8` потоков (`intra_op_num_threads = 8`, `inter_op_num_threads = 1`, `allow_spinning = 0`). В настройках плагина в TypeWhisper можно выбрать `1`, `2`, `3`, `4`, `6` или `8` потоков.

## Ограничения
- Только транскрибация (`ru` / `en`); перевод (`translate`) не поддерживается.
- Записи длиннее 25 секунд автоматически режутся по самому тихому участку (200 мс) в окне поиска.
- Это сторонний sideload-плагин: TypeWhisper запускает его in-process (изолированный worker-процесс разрешён только для официальных ID). При появлении официальной поддержки GigaAM-v4 в `TypeWhisper/typewhisper-win` можно перейти на штатный плагин.
- `TypeWhisper.PluginSDK.dll` предоставляется самим приложением TypeWhisper и не распространяется в этом репозитории.

## Лицензия и благодарности
- Код плагина: [MIT](LICENSE).
- Сторонние компоненты и модели: см. [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
  - [ai-sage/GigaAM-v4](https://huggingface.co/ai-sage/GigaAM-v4) (MIT)
  - [ai-babai/gigaam-v4-onnx](https://huggingface.co/ai-babai/gigaam-v4-onnx)
  - [TypeWhisper/typewhisper-win](https://github.com/TypeWhisper/typewhisper-win)
