---
name: csharp-navigation
description: "Use for C# symbol navigation, definitions, references, callers, implementations, diagnostics or refactoring in .NET projects. Also applies to C# 定義、引用、呼叫點、實作、重構 and 定义、调用、实现."
---

# Navigate saved C# solutions

1. Use the csharp-ls MCP first. Call lsp_start with the absolute root of a trusted project and solution when ambiguous. Poll lsp_status until ready if starting or indexing. Pass workspaceId for concurrent roots. Repeat lsp_start after reloadRequired. The server inherits the environment of the Codex host. Set project-specific build properties in the project or before starting the host.
2. Use lsp_resolve_symbol for exact names, lsp_workspace_symbols for discovery and lsp_document_symbols for one file. Select a candidate by signature or use a saved file position. Keep symbolId within the same workspace revision. Positions are zero-based UTF-16. Report one-based lines to the user.
3. Use lsp_definition, lsp_references and lsp_implementation for precise binding. Use lsp_find_implementations to group partial declarations. Use lsp_callers, lsp_callees, lsp_type_hierarchy or lsp_type_definition for relationships. References can include declarations. Inspect actual call sites before inferring runtime behavior.
4. Use lsp_page with nextCursor until complete. A grouped result's cursor opens its members. Use lsp_batch for independent queries and lsp_read_symbol for declaration source. Project filtering is based on the nearest project directory and test filtering uses path conventions. For exhaustive changes avoid filters.
5. Use lsp_diagnostics or lsp_project_diagnostics as hints. Rename and code actions are previews. Re-resolve symbols after changes and verify behavioral changes with builds or tests. Use text search for strings, configuration, initial locations and fallback when the server cannot load a project.
6. For a live stopped frame use its lsp coordinates with the same workspace root. For runtime behavior follow the dotnet-debugging skill. Ordinary navigation never needs a debugger.
