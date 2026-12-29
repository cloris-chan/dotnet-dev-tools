# <img src="plugins/dotnet-dev-tools/assets/icon.png" width="42" height="42" alt=""> .NET Dev Tools for Codex

Trace a C# call, stop a .NET program at a breakpoint, and jump from a stack frame back to its source. The plugin provides two local MCP servers, each with its own skill. You can use code navigation independently of the debugger.

| MCP server | Backend repository | Tools | What you can do |
| --- | --- | ---: | --- |
| `csharp-ls` | [C# Language Server](https://github.com/razzmatazz/csharp-language-server) | 24 | Find definitions, references, implementations, callers and diagnostics. Preview refactorings. |
| `dotnet-dbg` | [SharpDbg](https://github.com/MattParkerDev/sharpdbg) | 19 | Launch or attach, set breakpoints, step through async methods, inspect threads, exceptions and locals. |

## Install on Windows x64

Install Codex Desktop and the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0). Check that `dotnet --list-sdks` includes 11.x. The plugin, installer and test suite run without Node.js or npm.

Install the adapters in the same Windows account you use for Codex. The commands below pin the versions used in testing. Skip SharpDbg.Cli if you only need navigation.

```powershell
dotnet tool install -g csharp-ls --version 0.30.0
dotnet tool install -g SharpDbg.Cli --version 0.1.22
dotnet tool list -g
```

Use `update` in place of `install` for existing tools. The plugin prefers the user's global .NET tools and also searches PATH for ordinary sessions.

Choose one installation method to avoid duplicate registrations. Download the appropriate ZIP from [GitHub Releases](https://github.com/cloris-chan/dotnet-dev-tools/releases) or [build the archives from source](#build-and-test).

### Import in Codex

1. Use **`dotnet-dev-tools.zip`**. To check the file, compare `Get-FileHash .\dotnet-dev-tools.zip -Algorithm SHA256` with `SHA256SUMS.txt`.
2. In **New Plugin**, drop the **unmodified ZIP** onto the upload area or select **click to upload**, then choose **Add plugin**. This path requires access to plugin uploads and local MCP servers in your workspace.
3. Enable the plugin and open a fresh chat. Ask Codex to call `lsp_status` and `dbg_status`. An idle language server is normal before loading a workspace. The debugger should report the path to `sharpdbg.exe`.

### Local installation

To keep installation local or use the native Codex CLI, extract **`DotNet-Dev-Tools-Windows.zip`** and run `Install-DotNet-Dev-Tools.cmd`. The installer locates `codex.exe` from PATH or Codex Desktop, registers a local marketplace and checks the global adapters. It preserves existing approval settings by default and backs up previous plugin sources under `CODEX_HOME\backups\dotnet-dev-tools`. The default Codex home is `%USERPROFILE%\.codex`.

For trusted projects, `dotnet .\DotNetDevTools.Installer.dll --approve-lsp` explicitly enables automatic approval of `lsp_start` and `lsp_stop`. Remove the local installation with `codex plugin remove dotnet-dev-tools@dotnet-dev-tools-local`. Global tools remain installed.

If Windows reports that another plugin version remains active, finish your debug sessions, exit the Codex processes using the plugin and run the installer from a separate terminal. When moving from a higher development version to a lower release version, uninstall the local copy first. Uninstalling may clear that plugin's per-tool approvals.

## Try it

Open `tests/navigation` and ask Codex to find the implementations and callers of `IMessageSink.Deliver` in `Probe.slnx`. For debugging, build a trusted CoreCLR application with portable PDBs, then ask Codex to break at an await and inspect its continuation.

- Use `lsp_start` on a trusted absolute directory. Poll `lsp_status` until ready. Saved-file positions use zero-based UTF-16. Symbol IDs and result cursors expire after source changes. Follow `nextCursor` with `lsp_page`.
- Use `dbg_launch` with a workspace and a built DLL or EXE. Only attach to an authorized local PID. DAP positions are one-based. Each stopped frame can include an `lsp` position for navigation. Refresh the stop token and frame handles after stepping.
- Inspect stacks before evaluating expressions. Getters and debugger displays can run code. Optimized builds may skip stops. For async iterators, `dbg_run_until` at the consumer is more reliable than stepping across `yield return`.
- An EXE with `requireAdministrator` requests UAC for its own session. The unsigned helper is `CodexSharpDbgHost.exe`. Set `elevated=false` to block elevation. Attaching to an elevated process requires explicit `elevated=true`. Only the user can accept UAC.

See [Security and data handling](SECURITY.md) for workspace trust, debugger permissions and private vulnerability reporting.

## Build and test

Install both global tools above, then run these commands from the repository root.

```powershell
dotnet build DotNetDevTools.slnx -c Release
dotnet run --project build -c Release
dotnet run --project tests/Integration -c Release -- verify
```

The build writes both ZIPs and `SHA256SUMS.txt` to `artifacts/`. The `verify` check starts both servers from the packaged plugin and checks all 43 tool registrations.

Run `dotnet run --project tests/Integration -c Release -- test` for the full navigation and debugging suite. To test elevation separately on a trusted machine, replace `test` with `uac` and review the Windows prompt.

## License

.NET Dev Tools is licensed under [Apache-2.0](LICENSE). Its C# navigation bridge adapts the [C# LSP port](https://github.com/Wayzer107/codex-plugin-ports/tree/20d468bda2df4057c2102db52fc86ef8f0fcaa17/plugins/csharp-lsp). See [NOTICE](NOTICE) for credits, changes and the .NET app host license.

The two backends are installed separately from NuGet. The tested versions of [csharp-ls](https://www.nuget.org/packages/csharp-ls/0.30.0) and [SharpDbg.Cli](https://www.nuget.org/packages/SharpDbg.Cli/0.1.22) are both MIT-licensed.
