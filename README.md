# AIMG

**AI Motion Graphics**

AIMG is an AI-powered motion graphics and visual compositing studio. AIMG is based on the open-source Beutl project.

This repository is a rebrand of [Beutl](https://github.com/b-editor/beutl) at commit `41000f95f7def0546d0f97601056e10d81c5ffdb`. The editor, project format, extensions, AI agent, and MCP tools come from that upstream project. Internal namespaces, package identifiers, `.bep` project files, and the project-local `.beutl` folder stay as they are so existing Beutl projects and extensions continue to open.

## What you get

- Timeline compositing, keyframes, node graphs, effects, shaders, audio, text, and GPU preview
- An in-app AI agent, plus an MCP server that external agents can use
- Windows executable `AIMG.exe`
- Application data in `%USERPROFILE%\.aimg`, or in the folder named by `AIMG_HOME`

AIMG and Beutl can be installed on the same computer. AIMG does not read or write `%USERPROFILE%\.beutl`.

AIMG does not offer sign-in, sign-up, or OAuth login.

## Run

The portable Windows build is:

```text
output\AIMG\AIMG.exe
```

That folder is a self-contained Windows x64 publish. Keep `AIMG.exe` with the other files in the same folder.

## Build

Requirements:

- Windows 11 x64
- .NET SDK 11.0.100 or later
- Node.js 24 or later and pnpm, for the parts of the upstream build that use them

From the repository root:

```powershell
dotnet build src\Beutl\Beutl.csproj -c Release -f net11.0-windows
.\src\Beutl\bin\Release\net11.0-windows\AIMG.exe
```

Portable publish:

```powershell
dotnet publish src\Beutl\Beutl.csproj -c Release -f net11.0-windows -r win-x64 --self-contained true -o output\AIMG
```

The publish output is `output\AIMG\AIMG.exe`.

Windows installer, when Inno Setup is available:

```powershell
.\build.ps1 BuildInstaller --configuration Release --runtime win-x64
```

The installer is named `aimg-setup` or `aimg-standalone-setup`, installs to `AIMG`, and registers the `aimg://` protocol. `.bep` project files stay associated with the editor.

## Compatibility

| Item | AIMG behavior |
| --- | --- |
| Project files | `.bep` and the project `.beutl` folder are unchanged |
| App data | `AIMG_HOME` or `%USERPROFILE%\.aimg` |
| Account | AIMG does not offer sign-in, sign-up, or OAuth login |
| MCP server name | `beutl-agent`, kept so existing agent configurations still find the server |
| Links | `aimg://` is accepted and handled as the existing `beutl://` link scheme |
| Updates | AIMG does not download or install upstream Beutl application updates |
| Telemetry and crash feedback | AIMG does not send usage data or crash reports to the upstream Beutl collectors |
| Languages | English, Japanese, Korean, Spanish, German, French, Italian, Polish, Portuguese (Brazil), Russian, Turkish, and Vietnamese |

