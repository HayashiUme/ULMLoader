# ULMLoader

ULMLoader manages llama.cpp runtimes and local GGUF models for TranslateUs on Windows.

The plugin project is built with the Among Us and BepInEx IL2CPP dependencies. The public request and status contracts are under `API/` and can be reused by a host plugin through the project reference or the generated package.

## Build

```powershell
dotnet build ULMLoader.csproj -c Release
dotnet pack ULMLoader.csproj -c Release
```

The NuGet package is written to `bin/Release/`.
