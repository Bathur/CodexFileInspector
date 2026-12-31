# Third-party notices

The original Codex File Inspector project is licensed under GPL-3.0-only; see `LICENSE`. Third-party components retain their own licenses and are not relicensed by that project-level grant.

## .NET runtime dependencies

The server ships 14 NuGet packages. The inventory records copyright notices, license expressions, exact versions, source commits, archive links, NuGet content hashes and package-supplied notices for each package.

- Source checkout: `third_party/dotnet/packages.json` and the license/notice files beside it.
- Binary distribution: `licenses/dotnet/packages.json` and the license/notice files beside it.

| Components | Version | Package-declared license |
| --- | --- | --- |
| ModelContextProtocol, ModelContextProtocol.Core, ModelContextProtocol.AspNetCore | 2.5.0 | Apache-2.0 |
| Microsoft.Extensions.AI.Abstractions | 11.1.0 | MIT |
| Microsoft.Extensions.Caching.Abstractions, Microsoft.Extensions.Configuration.Abstractions, Microsoft.Extensions.DependencyInjection.Abstractions | 11.0.1 | MIT |
| Microsoft.Extensions.Diagnostics.Abstractions, Microsoft.Extensions.FileProviders.Abstractions, Microsoft.Extensions.Hosting.Abstractions | 11.0.1 | MIT |
| Microsoft.Extensions.Logging.Abstractions, Microsoft.Extensions.Options, Microsoft.Extensions.Primitives | 11.0.1 | MIT |
| System.Diagnostics.DiagnosticSource | 11.0.1 | MIT |

The Model Context Protocol packages identify source commit `4e4544d127659e0966aeaa404c12932cc0e1572f`. The complete upstream text in `MCP-SDK-LICENSE.txt` includes an MIT-to-Apache licensing-transition notice, retained MIT terms and a documentation-license statement. No SDK manuals are included in this distribution.

The Microsoft license texts come from the pinned `dotnet/dotnet` and `dotnet/extensions` commits. The inventory maps each package to its original notices, deduplicated by hash. Test dependencies stay in the development environment. The application requires the .NET 10 and ASP.NET Core 10 x64 shared runtimes. The archive includes the 11.x libraries listed above for use on .NET 10.

## ripgrep 15.2.0

- Official asset: `ripgrep-15.2.0-x86_64-pc-windows-msvc.zip`
- Release: <https://github.com/BurntSushi/ripgrep/releases/tag/15.2.0>
- Pinned SHA-256: `71b2fef860abe467217a538ff31de02f5258807c0129f771846f87bd029aafc5`
- Revision reported by the binary: `e89fff89ac`
- License: MIT or the Unlicense, at the recipient's option

Both upstream license texts are retained under `third_party/ripgrep/` in source and `licenses/ripgrep/` in the binary distribution. See `SOURCE.md` for project and dependency source access.
