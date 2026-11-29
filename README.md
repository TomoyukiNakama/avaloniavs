# avaloniavs

An unofficial XAML previewer and editing toolkit for [Avalonia UI](https://avaloniaui.net/) in **Visual Studio 2022 / 2026**
and **Visual Studio Code**.

The preview is drawn by avaloniavs' own preview host: it loads your application and renders the XAML offscreen with
the application's own Avalonia version, so what you see is what Avalonia renders. It talks to the IDE over a named
pipe; no TCP port is opened (see [docs/OWN-PREVIEWER.md](docs/OWN-PREVIEWER.md), in Japanese). The editing features
live in editor-independent libraries; Visual Studio uses them directly and VS Code through a language server.

> This project is not affiliated with or endorsed by AvaloniaUI OÜ. "Avalonia" is a trademark of its owner.
> It is an early version (0.x): expect rough edges.

[日本語の説明](#日本語)

![avaloniavs in Visual Studio 2026: XAML editor, live preview, Avalonia Toolbox and Outline](docs/images/overview.png)

## Features

- **Live preview** next to the XAML, updated as you type; pointer input is forwarded to the application.
  Zoom, theme variant, device form factors with rotation, host application selection, detachable (Visual Studio).
- **Preview ↔ markup**: Ctrl+Click an element in the preview to go to its markup.
- **Design in the preview**: drop controls from the toolbox onto the preview; move elements by dragging and resize
  them with handles (Canvas position, order in a StackPanel / WrapPanel / DockPanel, or Margin).
- **Completion** for elements, properties, attached properties, events, enum values, markup extensions, bindings
  (through `x:DataType`), resources, selectors; namespaces are added automatically. New event handlers are written
  into the code-behind.
- **Quick info and go to definition**, with pictures for Grid cells, Margin/Padding/CornerRadius, path data and images.
- **Diagnostics** (AVS001…AVS020) with quick fixes, and **refactorings**: extract shared properties into a style,
  move a brush or DataTemplate to the resources, remove redundant values across a document.
- Document outline, breadcrumbs, toolbox, style indicators, colour swatches, colour schemes for XAML.
- Snippets, item templates (Window, UserControl, TemplatedControl, Styles, ResourceDictionary, converters) and
  `dotnet new` project templates.

## Screenshots

| | |
|---|---|
| ![Completion for properties and events](docs/images/completion.png) | ![Quick info showing the Grid cell of an element](docs/images/quick-info-grid.png) |
| Completion: properties, attached properties and events with their types | Quick info: the Grid cell an element is placed in |
| ![XAML error: the preview keeps the last good result and links to the line](docs/images/xaml-error.png) | ![Dark theme variant at a small phone size](docs/images/dark-phone.png) |
| XAML errors: squiggles, and the preview keeps the last good result with a link to the line | Theme variant and device form factor (Dark, small phone) |

Screenshots: Visual Studio 2026 with `samples/SampleApp`.

## Requirements

- The .NET SDK (8 or later) on `PATH`.
- An Avalonia application that builds: Avalonia 12, or Avalonia 11 on .NET or .NET Framework (Ctrl+Click needs 11.1
  or later). Developed and tested with Avalonia 12.2 and 11.3.
- Visual Studio 2022 (17.x) or 2026 (18.x) on Windows, or VS Code 1.85 or later.

Tested on Windows; the language server and the VS Code extension are also tested on Linux. **macOS has not been
tested.**

## Install

From the marketplaces:

- **Visual Studio**: [avaloniavs – XAML previewer for Avalonia](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.avaloniavs-vs)
  (or search for "avaloniavs" in Extensions > Manage Extensions).
- **VS Code**: [tomoyukinakama.avaloniavs](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.avaloniavs)
  (or `code --install-extension tomoyukinakama.avaloniavs`).

Or download the files from the [latest release](../../releases/latest): for Visual Studio, close it and
double-click `AvaloniaVs.Vsix.vsix`; for VS Code, run `Extensions: Install from VSIX…` and pick `avaloniavs-vscode.vsix`.

Then open an `.axaml` file of a built Avalonia application. In VS Code, run `Avalonia: Show Preview`
(the application is built automatically the first time).

## Build from source

    git clone --recurse-submodules <this repository>

- Libraries, language server and tests: `dotnet build` / `dotnet test tests/AvaloniaVs.Previewer.Tests`
  (build `samples/SampleApp` first: the tests preview it).
- Visual Studio extension: build `src/AvaloniaVs.Vsix` with Visual Studio's MSBuild
  (`msbuild src\AvaloniaVs.Vsix\AvaloniaVs.Vsix.csproj /restore`); `scripts/deploy-exp.ps1` installs the result into
  the experimental instance.
- VS Code extension: see [vscode/README.md](vscode/README.md).

## Layout

| Path | Contents |
|---|---|
| `src/AvaloniaVs.Previewer` | Designer host process and protocol (netstandard2.0) |
| `src/AvaloniaVs.LanguageService` | Completion, diagnostics, refactorings, design edits (netstandard2.0) |
| `src/AvaloniaVs.PreviewHost` | Own preview host: loads the app, renders the XAML, input and hit testing (named pipe) |
| `src/AvaloniaVs.PreviewHost.Avalonia11`, `.X86` | The same host built for Avalonia 11 (.NET, .NET Framework, .NET Framework x86) |
| `samples/SampleApp11` | An Avalonia 11 app for .NET and .NET Framework (tests) |
| `src/AvaloniaVs.Server` | Language server (LSP over stdio) with the preview protocol |
| `src/AvaloniaVs.Vsix` | Visual Studio extension |
| `vscode` | VS Code extension |
| `templates` | `dotnet new` project templates |
| `docs/ENTERPRISE.md` | Notes for locked-down machines (Japanese) |

## License

MIT, see [LICENSE.md](LICENSE.md). Parts are ported from AvaloniaRider (MIT), see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## 日本語

Avalonia UI 向けの非公式な XAML プレビューアー兼編集支援ツールです。Visual Studio 2022 / 2026 と Visual Studio Code で
使えます。プレビューは avaloniavs 独自のプレビューホストが、アプリ自身の Avalonia で描画します（TCP は使わず名前付きパイプで通信）。

- **インストール**: 拡張機能の画面で「avaloniavs」を検索するか、Marketplace の
  [Visual Studio 版](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.avaloniavs-vs) /
  [VS Code 版](https://marketplace.visualstudio.com/items?itemName=tomoyukinakama.avaloniavs) から入れます。
  [リリース](../../releases/latest)の `.vsix` ファイルからも入れられます。
- **必要なもの**: .NET SDK 8 以降、ビルドできる Avalonia アプリ（Avalonia 12、または .NET / .NET Framework の Avalonia 11。Ctrl+クリックは 11.1 以降。Avalonia 12.2 と 11.3 で確認）。
- **確認している環境**: Windows。言語サーバーと VS Code 拡張は Linux でも確認しています。macOS は未確認です。
- **主な機能**: ライブプレビュー、プレビューと XAML の相互移動（Ctrl+クリック）、プレビュー上での配置・移動・
  サイズ変更、補完、診断とクイックフィックス、リファクタリング、アウトライン、ツールボックス、配色スキーム、
  スニペット、テンプレート。
- 画面の例は上の [Screenshots](#screenshots) を参照してください（Visual Studio 2026）。
- 管理された PC（AppLocker など）で使う場合は [docs/ENTERPRISE.md](docs/ENTERPRISE.md) を参照してください。

AvaloniaUI OÜ とは関係のない非公式のプロジェクトです。初期版（0.x）のため、不具合があり得ます。
