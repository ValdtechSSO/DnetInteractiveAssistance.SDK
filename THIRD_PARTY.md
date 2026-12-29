# Dependency inventory

This source release contains no external binaries. The table records the reference macOS ARM64 restore, including test tools and transitive packages. Additional platform packages may apply. Check the licenses shipped with your resolved versions before redistributing binaries, in particular the CLI with Playwright, its Node driver and browser downloads.

The core route uses [SemaTrail 0.7.0](https://github.com/ValdtechSSO/SemaTrail/blob/b9a76ea2b05b011575fd79013a13ddc0dd0c3207/LICENSING.md). The optional UI route uses [Dnet.NetWasm terms](https://github.com/ValdtechSSO/DnetNetWasmUI/blob/f0886cfe8b405bf095b79c679fdfd1f140340b0c/LICENSE.txt), NetWasm.UI and the NetWasm SDK. Review the NetWasm Community License in the SDK package before using that toolchain. The SDK license does not replace these terms.

Separately installed tools include Git, Bash, Python, the .NET SDK and runtimes, Node, Chromium, Docker, PostgreSQL and optional FFmpeg. Use of external speech or model services requires separate terms. The source archive includes no vendor accounts, models, recordings or hosted services.

| Component | Version or source | Declared terms |
| --- | --- | --- |
| Deque.AxeCore.Commons | 4.14.0 | MPL-2.0 |
| Deque.AxeCore.Playwright | 4.14.0 | MIT |
| Dnet.NetWasm.Themes | f0886cfe (source) | Datalnet LSA |
| Dnet.NetWasm | f0886cfe (source) | Datalnet LSA |
| Humanizer.Core | 2.14.1 | MIT |
| Microsoft.Bcl.AsyncInterfaces | 6.0.0 | MIT |
| Microsoft.Build.Framework | 17.11.48 | MIT |
| Microsoft.Build.Locator | 1.11.2 | MIT |
| Microsoft.CodeAnalysis.Analyzers | 5.9.0-1.26328.17 | MIT |
| Microsoft.CodeAnalysis.Common | 5.9.0 | MIT |
| Microsoft.CodeAnalysis.CSharp.Workspaces | 5.9.0 | MIT |
| Microsoft.CodeAnalysis.CSharp | 5.9.0 | MIT |
| Microsoft.CodeAnalysis.Workspaces.Common | 5.9.0 | MIT |
| Microsoft.CodeAnalysis.Workspaces.MSBuild | 5.9.0 | MIT |
| Microsoft.CodeCoverage | 17.14.1 | MIT |
| Microsoft.DotNet.ILCompiler | 10.0.16 | MIT |
| Microsoft.Extensions.AI.Abstractions | 11.0.0 | MIT |
| Microsoft.Extensions.AI.OpenAI | 11.0.0 | MIT |
| Microsoft.Extensions.Configuration.Abstractions | 10.0.10 | MIT |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.0 | MIT |
| Microsoft.Extensions.DependencyInjection.Abstractions | 11.0.0 | MIT |
| Microsoft.Extensions.DependencyInjection | 10.0.1 | MIT |
| Microsoft.Extensions.Diagnostics.Abstractions | 10.0.10 | MIT |
| Microsoft.Extensions.FileProviders.Abstractions | 10.0.10 | MIT |
| Microsoft.Extensions.Hosting.Abstractions | 10.0.10 | MIT |
| Microsoft.Extensions.Logging.Abstractions | 10.0.0 | MIT |
| Microsoft.Extensions.Logging.Abstractions | 11.0.0 | MIT |
| Microsoft.Extensions.Logging | 10.0.1 | MIT |
| Microsoft.Extensions.Options | 10.0.10 | MIT |
| Microsoft.Extensions.Primitives | 10.0.10 | MIT |
| Microsoft.Extensions.TimeProvider.Testing | 10.11.1 | MIT |
| Microsoft.NET.ILLink.Tasks | 10.0.16 | MIT |
| Microsoft.NET.Test.Sdk | 17.14.1 | MIT |
| Microsoft.Playwright | 1.61.0 | MIT |
| Microsoft.TestPlatform.ObjectModel | 17.14.1 | MIT |
| Microsoft.TestPlatform.TestHost | 17.14.1 | MIT |
| Microsoft.VisualStudio.SolutionPersistence | 1.0.52 | MIT |
| NetWasm.App.Ref | 0.17.0 | MIT |
| NetWasm.App.Runtime | 0.17.0 | MIT |
| NetWasm.Compiler.Tasks | 0.17.0 | NetWasm Community License 1.0 |
| NetWasm.Hosting.Build | 0.17.0 | NetWasm Community License 1.0 |
| NetWasm.Hosting | 0.17.0 | MIT |
| NetWasm.HostTools.osx-arm64 | 0.17.0 | nwc, the NetWasm compiler, is NetWasm software under its license. |
| NetWasm.Ref | 0.17.0 | MIT |
| NetWasm.Runtime.Pack | 0.17.0 | NetWasm.Runtime.Pack includes NetWasm code and selected system archives |
| NetWasm.Runtime.Wasm32 | 0.17.0 | MIT |
| NetWasm.Sdk | 0.17.0 | NetWasm Community License 1.0 |
| NetWasm.Toolchain | 0.17.0 | NetWasm Community License 1.0 |
| Newtonsoft.Json | 13.0.3 | MIT |
| Npgsql | 10.0.4 | PostgreSQL |
| NwUi.Browser | 0.22.0 | MIT |
| NwUi.Testing | 0.22.0 | MIT |
| NwUi | 0.22.0 | MIT |
| OpenAI | 2.15.0 | MIT |
| runtime.osx-arm64.Microsoft.DotNet.ILCompiler | 10.0.16 | MIT |
| SemaTrail.Contracts | 0.7.0-preview.1 | Apache-2.0 |
| System.ClientModel | 1.16.0 | MIT |
| System.ComponentModel.Annotations | 5.0.0 | MIT |
| System.Composition.AttributedModel | 10.0.1 | MIT |
| System.Composition.Convention | 10.0.1 | MIT |
| System.Composition.Hosting | 10.0.1 | MIT |
| System.Composition.Runtime | 10.0.1 | MIT |
| System.Composition.TypedParts | 10.0.1 | MIT |
| System.Composition | 10.0.1 | MIT |
| System.Diagnostics.DiagnosticSource | 11.0.0 | MIT |
| System.IO.Abstractions | 17.0.24 | MIT |
| System.Memory.Data | 10.0.10 | MIT |
| xunit.abstractions | 2.0.3 | https://raw.githubusercontent.com/xunit/xunit/master/license.txt |
| xunit.analyzers | 1.18.0 | Apache-2.0 |
| xunit.assert | 2.9.3 | Apache-2.0 |
| xunit.core | 2.9.3 | Apache-2.0 |
| xunit.extensibility.core | 2.9.3 | Apache-2.0 |
| xunit.extensibility.execution | 2.9.3 | Apache-2.0 |
| xunit.runner.visualstudio | 3.1.1 | Apache-2.0 |
| xunit | 2.9.3 | Apache-2.0 |
