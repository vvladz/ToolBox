# Contributing to ToolBox

## Build and test

Use a stable .NET SDK version 11.0.100 or later and the x64 .NET 11 runtime. The build-recipe tests also use Git and the platform shell. Run these commands from the repository root.

```sh
dotnet test ToolBox.slnx -c Release
dotnet run --project src/ToolBox -- --help
```

The application lives in `src/ToolBox`. Tests in `tests/ToolBox.Tests` use temporary profiles to exercise manifests, package publication and process supervision. Run the same `dotnet test` command in a Linux checkout to test under WSL2.

## Publish a binary locally

Choose `win-x64` or `linux-x64` as the runtime identifier. For example, to build and inspect the Linux executable, run the following on Linux.

```sh
dotnet publish src/ToolBox -c Release -r linux-x64 -o artifacts/linux-x64
./artifacts/linux-x64/toolbox --version
```

## Publish to GitHub

Push or merge to `main` to publish a release. Main runs are queued so successive pushes can finish in order. GitHub Actions runs the Windows and Linux tests, builds the five release assets and publishes them for that push's commit. The version is `0.1.<workflow run number>`. GitHub CLI creates the corresponding `v0.1.<workflow run number>` tag automatically at the tested SHA. Pull requests run the tests and can leave gaps in the release numbers.

The install commands download the latest stable GitHub Release. [README](README.md#install)
