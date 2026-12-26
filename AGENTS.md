# AGENTS.md - TypeWhisper Plugin GigaAM-v4

> **ROLE / SCOPE:** Local portable plugin (`com.local.gigaam-v4`) for TypeWhisper for Windows 1.3.0+ running `GigaAM-v4` RNN-T (`int8` ONNX) on CPU via ONNX Runtime.
> **OUTPUT LANGUAGE:** Russian (all user replies and `README.md`).
> **STRICT PROHIBITIONS:**
> - NEVER commit model weights (`*.onnx`, `*.npz`, `*.model`), binaries (`bin/`, `obj/`, `dist/`), or recorded audio (`*.wav`).
> - NEVER bundle `TypeWhisper.PluginSDK.dll` inside the plugin package (the TypeWhisper host provides it).
> - NEVER enable ONNX CPU spin-waiting (`session.intra_op.allow_spinning` MUST stay `"0"`).
> - NEVER edit TypeWhisper app binaries under `AppData\Local\TypeWhisper\current\`.
> - NEVER push to any remote repository without explicit user confirmation.
> - Use ASCII `-` (no `U+2014`/`U+2013`).

## Layout
- `manifest.json` - TypeWhisper portable plugin manifest (`com.local.gigaam-v4`).
- `TypeWhisper.Plugin.GigaAmV4.csproj` - `.NET 11` class library referencing host `TypeWhisper.PluginSDK.dll` (`Private=false`) and `Microsoft.ML.OnnxRuntime`.
- `GigaAmV4Features.cs` - pure C# NPZ/NPY loader + Hann STFT (320/160) + 64-bin log-mel extractor matching `gigaam.preprocess.FeatureExtractor`.
- `GigaAmV4Tokenizer.cs` - pure C# minimal SentencePiece `.model` protobuf parser + spacing normalizer.
- `GigaAmV4Chunking.cs` - silence-aware chunk splitter (max 25 s) with mid-sentence case continuation.
- `GigaAmV4ModelAssets.cs` - pinned Hugging Face downloader (`ai-babai/gigaam-v4-onnx/rnnt`) with SHA-256 verification.
- `GigaAmV4Runtime.cs` - CPU ONNX Runtime session manager (`encoder.int8.onnx` + `advance.onnx`, `allow_spinning=0`, configurable `cpuThreads`).
- `GigaAmV4Plugin.cs` - `IPcmTranscriptionEnginePlugin` entrypoint.
- `tests/` - smoke/parity verification harness.
- `install.ps1` - builds Release package, stages `dist/com.local.gigaam-v4`, and registers it in `%LOCALAPPDATA%\TypeWhisper-WinUI\PluginPackages`.

## Build & Verify
- Build: `dotnet build TypeWhisper.Plugin.GigaAmV4.csproj -c Release`
- Smoke test: `dotnet run --project tests/GigaAmV4.SmokeTest.csproj -c Release -- <wav16k>`
- Install into TypeWhisper: `pwsh -NoProfile -File install.ps1`
