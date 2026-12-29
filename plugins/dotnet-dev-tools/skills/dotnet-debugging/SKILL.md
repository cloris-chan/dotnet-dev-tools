---
name: dotnet-debugging
description: "Use the local dotnet-dbg MCP to debug CoreCLR programs with SharpDbg, inspect exceptions, breakpoints, awaits, ValueTask, stacks, hangs or threads. Includes C# 除錯、調試、调试、斷點、断点 and 執行緒."
---

# Debug a local .NET program

1. Use dbg_status to check adapter discovery. Prefer a trusted, unoptimized CoreCLR build with matching portable PDB and saved source. Use csharp-ls to locate the target in the same root. DAP lines and columns are one-based. LSP uses zero-based UTF-16.
2. Launch only a task-authorized program inside the workspace. Pass initial breakpoints and waitForStop when possible. For an authorized existing PID use dbg_attach. Check each breakpoint's verified state before driving short-lived work. Unloaded modules can leave breakpoints pending. dbg_breakpoints replaces the full set for a file. Compare file and actual line.
3. Check state, reason and threadId after every wait or step. Refresh stopId, frameId and variablesReference after resume. Use dbg_snapshot, dbg_threads and dbg_stack for observation first. Select the latest stopped thread after an await. A different thread may hit a breakpoint during a step. For a free-running async iterator, next on yield return can miss the consumer. Use dbg_run_until on the first executable line of the consumer's loop body if that stop matters. Optimized code can skip lines, lose locals or stop in the wrong invocation of an async method.
4. Use dbg_variables and dbg_evaluate only when inspecting values is appropriate. They can run getter, DebuggerDisplay or other application code. Conditions, logpoints and exception formatting may also run code. Keep evaluation bounded. Do not include sensitive variables in reports.
5. dbg_step uses in, over or out. singleThread can strand dependent threads. dbg_continue returns immediately by default. Use dbg_wait with a bounded timeout. On timeout inspect dbg_status and pause if needed. dbg_run_until restores prior breakpoints and reports intervening stops. dbg_capture_stacks perturbs timing and is unsuitable for performance measurement.
6. Detach from existing programs with dbg_detach. Terminate only a test program the debugger launched when appropriate. Keep sessionId explicit. No NativeAOT or GPU debugging.

## Windows UAC

Use the actual built apphost EXE to honor its embedded application manifest. A DLL launched through dotnet has no apphost manifest. A requireAdministrator EXE automatically requests elevation for its own debugger process. Use elevated=false to prohibit elevation. For another authorized elevated process use dbg_attach with its exact PID and elevated=true. Only the user can accept the native UAC dialog. If the user cancels, do not retry the elevation without a new request. Keep Codex, navigation and other debug sessions unprivileged.
