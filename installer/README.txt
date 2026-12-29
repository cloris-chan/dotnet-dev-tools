.NET Dev Tools 1.0.0 for Codex on Windows

You need Windows x64, the .NET 11 SDK and Codex Desktop or the native Codex
CLI (codex.exe). Run these commands in PowerShell as the user who runs Codex.

  dotnet tool install -g csharp-ls --version 0.30.0
  dotnet tool install -g SharpDbg.Cli --version 0.1.22
  dotnet tool list -g

Use "update" in place of "install" for existing tools. Skip SharpDbg.Cli
if you only need C# navigation. The installer checks the tools and leaves
their installation and updates to you.

Choose one installation method

- In Codex Desktop, open New Plugin and upload the included dotnet-dev-tools.zip
  without extracting it.
- For local installation, extract the entire Windows installer archive and run
  Install-DotNet-Dev-Tools.cmd. This registers a local marketplace and preserves
  your existing approval settings.

Restart Codex and open a new chat. Ask Codex to call lsp_status and dbg_status.
The language server stays idle until you open a workspace.

Debugging and permissions

Use an unoptimized CoreCLR build with matching portable PDBs. Inspecting
variables can run property getters. Only debug programs you trust.

Launching an EXE with requireAdministrator prompts for Windows UAC approval.
Check the target and the unsigned helper CodexSharpDbgHost.exe before accepting.
Set elevated=false to block elevation. Attaching to an elevated process requires
elevated=true. Elevated sessions use %USERPROFILE%\.dotnet\tools\sharpdbg.exe.
