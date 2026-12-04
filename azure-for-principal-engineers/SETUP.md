# Setup

Every coding exercise in this crash course runs locally on your machine using **offline, dependency-free in-memory C# models** (`offline with a test framework` tier).
You do **not** need an Azure subscription, Entra ID tenant permissions, Docker containers, storage emulators, or internet access while working through the drills.

Budget five minutes to verify your `.NET` SDK and warm the NuGet test-runner cache once while online.

## 1. Verify or install the .NET SDK

The runnable drill project targets **`.NET 10.0` (`net10.0`)** with nullable reference types and warnings-as-errors enabled.
Check your installed SDK version in PowerShell or bash:

```powershell
dotnet --version
```

You should see `10.0.100` or newer (verified with `.NET SDK 11.0.100` targeting `net10.0` on Windows).
If you do not have `.NET 10` installed yet:
- **Windows**: Run `winget install Microsoft.DotNet.SDK.10` or download the installer from [dotnet.microsoft.com](https://dotnet.microsoft.com/download).
- **macOS**: Run `brew install --cask dotnet-sdk` or use the official macOS installer.
- **Linux**: Install `dotnet-sdk-10.0` from the Microsoft package feed or `dotnet-install.sh`.

*(Version-drift note: If your machine only has `.NET 8` or `.NET 9` installed, change `<TargetFramework>net10.0</TargetFramework>` to `net8.0` or `net9.0` in `exercises/AzurePrincipalDrills/AzurePrincipalDrills.csproj`; the code relies solely on standard Base Class Library types.)*

## 2. Warm the MSTest package cache once (online)

Because C#'s test runner (`MSTest`) is distributed via NuGet rather than bundled inside the compiler binary, run `dotnet test` **once while connected to the internet** to populate your local `~/.nuget/packages` cache:

```powershell
Set-Location E:\projects\learning\azure-for-principal-engineers\exercises\AzurePrincipalDrills
dotnet test
```

Expected verification output (`22` passing tests across `Chapter01` through `Chapter11`, zero warnings):

```text
Passed!  - Failed:     0, Passed:    22, Skipped:     0, Total:    22
```

After that one-time restore, every build and test run executes completely offline in milliseconds:

```powershell
dotnet test --no-restore
```

To run the drills for a single chapter while studying:

```powershell
dotnet test --no-restore --filter ClassName~Chapter07
```

## 3. Project layout and C# conventions

All drill code lives under [`exercises/AzurePrincipalDrills/`](./exercises/AzurePrincipalDrills/) and follows the repository's engineering conventions:
- **File-scoped namespaces** (`namespace AzurePrincipalDrills;`), traditional block-bodied methods, and explicit braces on all control-flow statements.
- **Classical state-based unit tests**: Zero mocking libraries (`Moq`, `NSubstitute`, etc.) are used. Each chapter (`Chapter01.cs` through `Chapter11.cs`) models the core Azure protocol or resource-management invariant directly in memory using `file`-scoped helper types so class names never collide across chapters.
- **What is simulated vs real**: Because drills execute offline without an Azure account, services like ARM, `IMDS`, Key Vault, Private DNS, and Cosmos DB physical partitions are modeled as deterministic state machines that enforce the documented Azure contracts and quotas. Always distinguish local protocol verification from live end-to-end cloud integration testing.

## 4. Pinned versions

| Component | Version verified |
| --- | --- |
| `.NET SDK` | `11.0.100` (targeting `net10.0`) |
| `Microsoft.NET.Test.Sdk` | `18.8.1` |
| `MSTest` | `4.0.2` |
| External cloud / SDK NuGet packages | None (BCL only) |

---

Proceed to [`00-START-HERE.md`](./00-START-HERE.md) for orientation and the running architecture example, or jump straight into [Module 01](./01-azure-fabric-hierarchy-and-arm-architecture.md).
