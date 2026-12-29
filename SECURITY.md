# Security and data handling

## Trust boundary

.NET Dev Tools runs local processes with the current user's permissions. The plugin itself has no hosted backend or analytics endpoint. The MCP results returned to Codex can include project paths, source, debugger output and variable values. Handle them according to your Codex account and workspace policies. Project restore, build tooling and the program being debugged may access files, networks and credentials available to those processes.

- Open trusted workspaces only. Loading a solution can execute MSBuild logic. Rename and code actions return previews.
- The installer registers a local marketplace and enables the plugin. Its default path leaves tool approval decisions to Codex. The optional `--approve-lsp` argument writes approval settings for `lsp_start` and `lsp_stop` only.
- Use the debugger only on programs you are authorized to launch or inspect. Breakpoints with expressions, evaluation, getters, exception formatting and debugger displays may execute target code. Prefer stack snapshots for initial inspection.
- Attach uses a specific PID. Detach preserves that process. Termination is reserved for sessions launched by the plugin. Pausing and sampling change program timing.

## Windows elevation

The included `CodexSharpDbgHost.exe` helper is unsigned. An apphost EXE with an embedded `requireAdministrator` manifest requests UAC unless `elevated=false`. Launching a DLL does not check an adjacent EXE. Attach defaults to normal permissions. Use `elevated=true` only when necessary and keep the Codex host unelevated.

The relay and elevated worker each resolve `%USERPROFILE%\.dotnet\tools\sharpdbg.exe` for their Windows account. Both paths must match and the executable must be a regular file. Using a different administrator account at the prompt can therefore prevent startup. The plugin trusts the installed tool and its files. Check your global tool installation before authorizing elevation.

The helper and the elevated worker forward debugger messages over a per-session named pipe and check peer process IDs. Confirm the executable and the intended target before accepting a prompt. Decline any unexpected request. Cancelling the prompt does not trigger a retry.

## Reporting

Never post credentials, private source, memory dumps or an exploit in a public issue. Use GitHub's private vulnerability reporting option on this repository if enabled. Otherwise ask the maintainer for a private contact channel without including sensitive details. Include the plugin and adapter versions, Windows architecture and a minimal reproduction using synthetic data.
