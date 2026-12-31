# Codex File Inspector

A small Windows-native, read-only MCP server that gives Codex direct tools for reading, searching, and discovering files. It provides fixed inputs, bounded results, and explicit continuation for routine file inspection.

This is a personal tool built to address a practical need in my Windows Codex workflow. I'm sharing it in case others find it useful, and I'd be happy to switch to first-party tools that cover the same needs. This is an independent project, not an official OpenAI product.

Version **0.4.3** fixes a race that could leave ripgrep's working directory briefly locked after a cancelled search returned. File Inspector now waits for the Windows process exit signal, including when a search stops after filling a page. The four tools, .NET 10 runtime requirements, MCP C# SDK 2.5.0 and bundled ripgrep 15.2.0 stay the same. [Upgrade and rollback](#upgrading-an-existing-installation)

Version 0.4.2 updated the [MCP C# SDK to 2.5.0](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.5.0). The SDK improves validation of malformed HTTP requests and fixes a crash during idle session cleanup.

Version 0.4.1 silenced HTTP console warnings when a client probes the two optional resource listings. File Inspector still advertises no resources and returns the same JSON-RPC error for unsupported methods. Other warnings and STDIO logging are unchanged.

Version 0.4.0 reduced the cost of fitting large pages into the 32 KiB response budget and added cancellation during page construction for searches and directory listings. Versions 0.4.0 and 0.4.1 used MCP C# SDK 2.4.0.

**Filter change for existing callers.** In `glob` and `grep`, replace a leading `#` in an include with `[#]`. For example, use `["[#]*.txt"]` to find files like `#notes.txt`. An include starting with `#` or a whitespace-only pattern in either array now returns `invalid_pattern` with the field name and index. An exclude like `"#*.txt"` remains valid.

## Background

In the Windows Codex workflow tested for this project, routine file inspection depended mainly on model-written Shell commands rather than a consistently available set of direct file tools. Quoting, path handling, and output truncation added extra handling around otherwise simple reads and searches. This describes the tested workflow, not every Codex version or configuration.

The coding-agent toolsets reviewed for this project, including [Gemini CLI](https://github.com/google-gemini/gemini-cli/blob/87a9c71d57a4ec56c00f3ff628970fea8291d812/packages/core/src/tools/definitions/coreTools.ts), [OpenCode](https://github.com/anomalyco/opencode/tree/03cb6324352b5e09477e56324aaaefb9e149b298/packages/opencode/src/tool), and [Pi](https://github.com/earendil-works/pi/tree/6aedd1066e540642165aa30fa7b4a1b863778aa7/packages/coding-agent/src/core/tools), already offered dedicated file-reading, search, and discovery tools. File Inspector fills that practical gap for this workflow without trying to replace Shell for builds or Git.

## Tools

All four tools support both legacy initialize clients and MCP `2026-07-28` clients over STDIO or local Streamable HTTP.

| Tool | Purpose |
| --- | --- |
| `read_file` | Read a bounded line range as logical text, without injected line numbers. |
| `grep` | Search text with literal/regex matching, numbered context, file-list and count modes. |
| `glob` | Find files using root-relative include/exclude patterns. |
| `list_directory` | List actual direct children, including directories and hidden/ignored entries. |

All concrete paths must be fully qualified Windows absolute paths. Drive paths, UNC paths, and mapped drives are accepted; relative paths and caller-supplied device namespaces are not. The tools do not modify inspected files. See [DESIGN.md](DESIGN.md) for the final contract and limits.

## Why these choices?

### Why does read_file omit line-number prefixes?

`read_file` is often used to quote text, explain code, or prepare patch context. Keeping line-number prefixes out of `content` avoids making the model strip them before reusing text. Location information remains in structured line ranges and numbered `grep` results; decoding, newline handling, and clipping still mean this is not byte-for-byte transfer.

### Why direct calls rather than Code Mode?

These basic operations are intended to be direct calls with self-contained results, without the model first writing JavaScript to discover tools, unpack responses, or format output. This avoids an extra handling layer that can duplicate mirrored MCP content or truncate combined results under an outer `functions.exec` budget. This is a choice for File Inspector, not a general rejection of Code Mode. `functions.exec` remains available for other tools, and independent reads can run concurrently when the Host supports parallel calls.

## Requirements

- Windows x64. Tested on Windows 11 x64; Linux, macOS, and ARM64 are not supported by this distribution.
- The .NET 10 and ASP.NET Core 10 x64 runtimes, in both transport modes. This is a framework-dependent application, not a single-file self-contained executable. `dotnet --list-runtimes` should include both `Microsoft.NETCore.App 10.x` and `Microsoft.AspNetCore.App 10.x`.
- Codex with STDIO or Streamable HTTP MCP support and the per-server `omit_tools_from` setting used below. Host exposure can vary by version: confirm direct tools are actually present after restarting.

Official ripgrep 15.2.0 is bundled in the binary archive. No global ripgrep installation, PATH modification, or runtime download is needed.

## Install in Codex

1. Extract the complete versioned Windows x64 binary archive to a stable directory, for example `C:\Tools\CodexFileInspector`. Keep the executable, assemblies, tools, and licenses together in their original directory structure.
2. Run the executable with `--version` and confirm it reports `0.4.3.0`.
3. Choose STDIO or HTTP. STDIO is the default: merge the following into your user-level `%USERPROFILE%\.codex\config.toml`, changing only the example executable path as needed. Preserve unrelated settings and deliberate approval/output-limit customizations.

```toml
[mcp_servers.codex_file_inspector]
command = "C:\\Tools\\CodexFileInspector\\CodexFileInspector.exe"
enabled = true
required = true
enabled_tools = ["read_file", "grep", "glob", "list_directory"]
default_tools_approval_mode = "writes"
startup_timeout_sec = 10
tool_timeout_sec = 300
omit_tools_from = ["code_mode", "deferred"]

[mcp_servers.codex_file_inspector.tools.read_file]
output_token_limit = 40000

[mcp_servers.codex_file_inspector.tools.grep]
output_token_limit = 40000

[mcp_servers.codex_file_inspector.tools.glob]
output_token_limit = 40000

[mcp_servers.codex_file_inspector.tools.list_directory]
output_token_limit = 40000
```

`omit_tools_from` belongs to the server table, before the per-tool tables. It makes File Inspector direct-only without disabling `functions.exec` for other tools. Do not set a blanket `code_mode_host = false` as a substitute. No MCP `cwd` setting is needed for path semantics. `required=true` deliberately fails startup if this server cannot initialize.

For HTTP, double-click the packaged `Start-Http.bat` beside the executable and keep its console window open. It starts the neighboring executable with the default port 43127 and diagnostics disabled. After the executable exits, the script pauses so its output remains visible. From a terminal it also accepts extra arguments, for example `Start-Http.bat --port 43128 --diagnostics`. Alternatively, start the executable directly:

```powershell
& 'C:\Tools\CodexFileInspector\CodexFileInspector.exe' --transport http
```

Then replace the STDIO server table above with this HTTP table, keeping the same four per-tool subtables:

```toml
[mcp_servers.codex_file_inspector]
url = "http://127.0.0.1:43127/mcp"
enabled = true
required = true
enabled_tools = ["read_file", "grep", "glob", "list_directory"]
default_tools_approval_mode = "writes"
startup_timeout_sec = 10
tool_timeout_sec = 300
omit_tools_from = ["code_mode", "deferred"]
```

Do not keep `command` or `args` in the HTTP server table. The client connects to the existing service; it does not start or stop it. Use `Ctrl+C` in the service terminal to stop it. To select another port, start with `--transport http --port 43128` and change the configuration URL to the same port. If `required=true`, the service must already be running when Codex initializes it. To return to STDIO, restore the `command` table, remove `url`, and restart Codex; the HTTP service may then be stopped.

HTTP binds only `127.0.0.1`. It has no authentication and can be called by other local MCP clients with the service process's filesystem permissions. Host and any supplied Origin must identify `127.0.0.1`, `localhost`, or `[::1]` on the listening port; clients without Origin are supported. The listener remains IPv4-only despite accepting those loopback request names. No CORS policy or access-log trail is enabled.

4. Choose one of the three templates below for your active user-level `AGENTS.md` (or `AGENTS.override.md` if you use that override). Copy only the selected Markdown block. Replace any existing `## Filesystem inspection` section and keep unrelated instructions intact.

**MCP-first**

Use this policy when routine inspection should default to File Inspector, with Shell available when the MCP tools cannot reasonably meet the task's requirements.

```md
## Filesystem inspection

- Prefer `codex_file_inspector` for routine file discovery, directory listing, text search, and bounded text reading. This preference overrides general guidance to use shell commands, `rg`, or `rg --files`.
- Use shell commands when File Inspector's available options and pagination cannot reasonably meet the task's needs. Skip unnecessary MCP attempts when a limitation is already known.
```

**Autonomous choice**

Both versions let the model use File Inspector, shell commands, or both in any order. Use GPT-6.3-Astra as a rough reference for how reliably the model selects and combines tools.

**Detailed**

For models below that level, the detailed version describes the available tools and gives criteria for choosing between them.

```md
## Filesystem inspection

- `codex_file_inspector` provides read-only file discovery, directory listing, text search, and bounded text reading, with structured results and explicit continuation.
- Use these MCP tools, shell commands, or both according to the task. Neither needs to be tried first.
- Consider reliability, execution time, and context usage. File Inspector is useful for targeted inspection and pagination. Shell can be useful for batching, filtering, and aggregating results locally.
```

**Minimal**

For models close to or above that level, the minimal version gives a one-sentence reminder.

```md
## Filesystem inspection

For read-only filesystem inspection, you can use `codex_file_inspector`, shell commands, or both as appropriate.
```

These templates set the consumer's tool-selection policy only. The MCP Server instructions still describe how to call its tools, including direct exposure, absolute paths, continuation, truncation recovery, and read-only semantics. The user applies the selected template; changing it does not change the installed Server.

5. Restart Codex. Confirm all four File Inspector tools appear in the model's direct tool list and can inspect a known non-sensitive file. An MCP connection alone does not prove direct exposure. If they are missing, check the effective configuration and higher-priority project overrides; do not work around this by writing JavaScript wrappers.

Configuration background: [official MCP documentation](https://learn.chatgpt.com/docs/extend/mcp) and [AGENTS.md instructions](https://learn.chatgpt.com/docs/agent-configuration/agents-md). The direct-only setting above is part of this project's tested deployment; not every host/version exposes every MCP option identically.

### Upgrading an existing installation

When upgrading from 0.3.1, 0.4.0, 0.4.1 or 0.4.2, keep the previous folder for rollback. Extract the complete 0.4.3 archive into a new folder and check `--version` there. Install the complete folder to keep the executable and its dependencies together. The bundled 11.x libraries support the .NET 10 and ASP.NET Core 10 x64 runtimes.

- **STDIO** — Change only the executable path and restart Codex. To roll back, restore the previous path and restart Codex again.
- **HTTP** — Wait for active work to finish, stop the old service, and launch the new executable on the same port with the same options. Keep the existing URL and tool configuration. To roll back, stop the new service and restart the old executable on that port.

You can keep your existing user-level inspection template.

## Optional failure diagnostics

An agent can work around a failed tool call and finish its task without drawing attention to the failure. Optional diagnostics leave evidence for later review without asking the agent to interrupt its main task and report every problem.

Starting in 0.2.5, file diagnostics are disabled by default. In STDIO mode, enable them by adding this line to the existing `[mcp_servers.codex_file_inspector]` table, next to `command` and **before the first per-tool table**:

```toml
args = ["--diagnostics"]
```

If `args` already exists, append `"--diagnostics"` to that array instead of adding another key. Restart Codex to apply the startup argument. To disable diagnostics, remove that argument and restart again; existing logs remain on disk.

In HTTP mode, add the flag to the manually started service command instead of the URL configuration:

```powershell
& 'C:\Tools\CodexFileInspector\CodexFileInspector.exe' --transport http --diagnostics
```

Stop and restart that service to change diagnostic activation. Both modes use the same default-off sink and capture boundary.

Only final tool results with `status=error` or `status=partial` are recorded. Successful calls, ordinary cancellation, and SDK/protocol/startup failures outside the standard tool-result boundary are excluded. The first eligible record creates `logs` under the application directory, independent of the Host working directory or inspected path. For the example installation, this is `C:\Tools\CodexFileInspector\logs`.

Each process writes its own JSONL files in the background. Tool calls do not wait for disk writes; full queues, write failures, and shutdown can lose records. Records and storage have fixed limits, described in [DESIGN.md](DESIGN.md#optional-failure-diagnostics). The tools still do not modify inspected files; the optional internal logs are the only diagnostic write exception.

Logs contain original bound paths, queries, filters, error/warning information, and already-caught exception details without redaction. They do not copy read/search output. Review log contents before sharing them. A recorded failure is a clue for investigation, not an automatic determination that the model or implementation is at fault.

## Scope and safety

- This server is **not a sandbox or a directory allowlist**. It can attempt to read any path accessible to its OS process identity, including named network-backed paths. Install it only in an environment whose filesystem access you intend to give the agent.
- Hidden and ignore options are search filters, not access controls. Explicit includes and ignore-file allow rules can whitelist hidden entries; explicit excludes win.
- Recursive searches do not enable ripgrep link following. Explicitly named link roots use ordinary OS behavior.
- No file editing, command-execution tool, media decoding, semantic indexing, or language-server integration is provided. Build/test/Git commands remain separate tools.
- Results have fixed budgets and can be partial or truncated. Totals are exact when present; absent totals mean unknown. Offset pagination is not a snapshot across filesystem changes.

Known limitations remain in repository-parent ignore isolation, grep's handling of bare-CR line separators, and long search working directories. The recovery messages do not remove these limits. See [known limitations](DESIGN.md#known-limitations) for their effects and targeted workarounds.

## Development and verification

Use PowerShell 7 and the latest .NET SDK 10.0.4xx patch allowed by `global.json`. Run the following commands from a source checkout or the matching source archive.

```powershell
pwsh -NoProfile -File .\scripts\Acquire-Ripgrep.ps1
pwsh -NoProfile -File .\build.ps1 -Configuration Release
pwsh -NoProfile -File .\build.ps1 -Target Publish -Configuration Release
```

The acquisition script verifies the official archive against the pinned SHA-256. Build scripts keep homes, caches, temporary data, and artifacts inside the checkout; they do not change permanent environment variables or global configuration. The locked dependency graph is restored from NuGet. Publication checks exercise both transports and both supported MCP protocol eras and compare the executable's actual descriptions, schemas, and annotations with the intended contract.

The 0.4.0 tests also check the published tools against a fixed snapshot from 0.3.1. They cover budget boundaries, cancellation after traversal, context loss in individual blocks, and process cleanup when termination fails. See the accompanying release notes for the verification results for this distribution.

On 2026-10-05, a local 0.3.0 build passed 423/423 Release tests and 32/32 published-executable tests: 19 STDIO and 13 HTTP. Both protocol eras were tested for tool metadata and calls; HTTP checks also cover parallel clients, configuration isolation, Host/Origin validation, occupied ports, and absence of successful-request access logs. Six lifecycle cases use real bundled rg and Windows Jobs to verify explicit cancellation, service shutdown, and the different protocol disconnect rules. The legacy cancellation test sends the standard cancellation notification explicitly; it does not assume the SDK test client's token cancellation already sent it.

The 2026-10-06 manual-launcher addition retained the same production assembly and passed the 32 published-executable tests again. Native cmd checks covered relocation to a directory with spaces and `!`, an unrelated working directory, extra startup arguments, a missing neighboring executable, and preserved error exit codes. The full 423-test suite was not rerun for that packaging addition.

A foreground HTTP test of 0.3.0 verified that Ctrl+C stopped the listener and closed the port. For 0.3.1, a local Release build passed all 425 tests and its published executable passed all 33 STDIO and HTTP integration tests. After installing 0.3.1 and restarting Codex, the configured HTTP endpoint reported `0.3.1.0`. Codex called all four tools directly and verified pagination, missing-path handling, and agreement between the text and structured results.

These results describe the locally verified build; separately rebuilt or relocated release archives require their own verification. They are not a claim of complete coverage or broad cross-machine certification. Published binaries are unsigned.

## AI development and maintenance

The implementation and tests were generated with Codex through an iterative AI-driven workflow. The maintainer directed requirements and design decisions, performed real-use checks, and fed failures back into regression tests. The project has not received an independent manual code or security audit.

Shared as-is, with maintenance subject to personal availability. No fixed support schedule or future feature commitment is offered. Useful issue reports include the server/Codex versions, sanitized arguments, actual output, expected behavior, and reproducibility; do not upload secrets or private source files.

## License and source

Original project code and project-authored documentation are licensed under **GPL-3.0-only**, not "GPLv3 or later". See [LICENSE](LICENSE). Third-party components retain their own terms; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Binary releases must be accompanied by matching source access. [SOURCE.md](SOURCE.md) identifies the source archive, build inputs, and pinned upstream sources for bundled dependencies.
