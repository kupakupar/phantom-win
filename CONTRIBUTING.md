# Contributing to PhantomWin

Thank you for your interest in contributing to PhantomWin!

## Development Prerequisites

- Windows 10/11 x64 (Build 19041+)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (see `global.json`)
- PowerShell 7 (`pwsh`)

## Build & Verification Gates

All changes must compile cleanly with `TreatWarningsAsErrors=true` and `Nullable=enable`:

```powershell
# Fast architecture + V4 gate (~45s)
.\scripts\gate.ps1 -Milestone V4

# Full non-desktop verification gate (Unit + Win32Msg + Capture + Chromium + E2E)
.\scripts\gate.ps1 -Milestone All
```

## Architectural Rules (Enforced Automatically)

Before opening a pull request, keep these machine-enforced invariants (`tests/PhantomWin.Tests.Unit/ArchitectureTests.cs`) in mind:

1. **Zero Cyclic Dependencies**: All projects under `src/` and `tools/` must form a strict DAG.
2. **Host / Worker Separation**:
   - `PhantomWin.Contracts` must stay pure `net10.0` with zero project or NuGet dependencies.
   - `PhantomWin.Host` must never reference `Uia`, `Capture`, `Ocr`, `Adapters.*`, or `Worker`.
   - `PhantomWin.Worker` must never reference `Policy`, `Guard`, `Host`, or `ModelContextProtocol`.
3. **Single Source of Truth**:
   - Put IPC DTOs in `PhantomWin.Contracts/Ipc/IpcProtocol.cs` and register them in `PhantomWinJsonContext` (no shadow DTOs or extra `JsonSerializerContext` classes).
   - Reuse `BrowserCatalog`, `WindowFrameworkExtensions`, `ExecutionTiers`, and `SecurityPrimitives` instead of duplicating domain rules.
4. **File Size & Cohesion Ceilings**: Keep source files focused and under the ceilings enforced by `ArchitectureTests`.
5. **Banned APIs**: Respect `BannedSymbols.txt` and `NativeMethodsAllowlistTests` in all zero-intrusion libraries.
6. **Public MCP Contracts**: Any intentional change to the 9 MCP tool signatures must be explicitly documented and updated in `ArchitectureTests.McpServerTools_PreservesExactNinePublicToolContractSnapshot`.
