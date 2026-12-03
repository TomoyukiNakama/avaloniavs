# 管理された PC での利用 (管理者向け)

AppLocker / WDAC (Windows Defender Application Control) / ウイルス対策 / ファイアウォールなどで利用が制限された PC で
xamlpane (Visual Studio 拡張機能と VS Code 拡張機能) を使うときに、何が起動し、何が通信し、どこに書き込むかをまとめたものです。

## 起動するプロセス

| プロセス | 内容 |
|---|---|
| `devenv.exe` (VS) | 拡張機能本体は VS のプロセス内で動きます。 |
| `dotnet.exe exec … <拡張機能のフォルダー>\PreviewHost\XamlPane.PreviewHost.dll …` | プレビューを描画するプロセス (xamlpane 独自のプレビューホスト)。プレビュー対象のアプリ (利用者がビルドした dll) とそれが使う Avalonia® フレームワークをこのプロセスが読み込み、`App` やコントロール、デザイン時データなどの利用者コードを実行します。画面には何も表示しません (Avalonia.Headless で描画)。XAML のコンパイルには Avalonia の NuGet パッケージに含まれる `Avalonia.Designer.HostApp.dll` (`%USERPROFILE%\.nuget\packages\avalonia\<版>\tools\<tfm>\designer\`) をライブラリとして読み込みます。x86 専用アプリでは x86 版の `dotnet.exe` を使います。 |
| `<拡張機能のフォルダー>\PreviewHost\v11-netfx\XamlPane.PreviewHost.V11.exe` (x86 専用アプリは `v11-netfx-x86`) | .NET Framework 向けの Avalonia 11 アプリのときの描画プロセス。アプリの出力フォルダを基準にした AppDomain でアプリを読み込みます。Avalonia 11 の .NET アプリでは `PreviewHost\v11-netcore\XamlPane.PreviewHost.V11.dll` を `dotnet.exe exec` で起動します。 |
| `dotnet.exe restore` | アプリと同じ版の `Avalonia.Headless` が NuGet キャッシュに無いときだけ、最初の 1 回、`%TEMP%\xamlpane-headless-restore\<版>\` で実行します (利用者のビルドと同じ NuGet フィード・設定を使います)。 |
| `dotnet.exe XamlPane.Server.dll` | VS Code 拡張機能のみ。言語サーバー兼プレビュー管理。 |

## 通信

| 誰が | 何を | 相手 |
|---|---|---|
| VS (または VS Code の言語サーバー) ⇔ 描画プロセス | 名前付きパイプ `xamlpane-preview-<GUID>` (VS 側が作成し、描画プロセスが接続) | 同じ PC 内のみ |
| `dotnet restore` (上記の場合だけ) | NuGet フィード | 利用者の NuGet 設定どおり |

- TCP/UDP のポートは一切開きません (以前の版は Avalonia 標準の `tcp-bson` 方式で `127.0.0.1` の TCP ポートを開いていました)。ファイアウォールの設定は不要です。
- 拡張機能が自分から外部のサーバーへ通信することはありません (テレメトリ、ライセンス確認、サインインはありません)。ただし拡張機能内部の例外は VS 標準の障害報告の仕組みに渡しているため、VS 自体のテレメトリ設定に従って Microsoft に送られることがあります。

## 書き込むファイル

| 場所 | 内容 |
|---|---|
| `%TEMP%\xamlpane\previewer.log` | ログ |
| `%TEMP%\xamlpane-previewer-shadow\<アプリ名>-<ハッシュ>-<番号>\` | ビルド結果のコピー (シャドウコピー)。プレビューはここから実行されます。次の起動で再利用され (変わったファイルだけコピー)、14 日使われないと削除されます。他 OS 用のネイティブライブラリとネイティブの .pdb はコピーしません。場所は設定で変えられます。 |

## 環境変数 / デバッガー

- 環境変数による dll の注入 (スタートアップフック) は使いません。Ctrl+Click などの要素の判定は描画プロセス自身が行います。
- 開発者モードの「Debug」ボタンを押したときだけ、描画プロセスを `--wait-for-debugger` 付きで起動し、VS のデバッガーを接続します。

## 制限のある環境向けの設定

| 目的 | Visual Studio (ツール > オプション > XamlPane > Previewer) | VS Code (設定) |
|---|---|---|
| `%TEMP%` からの実行が禁止されている | **Shadow copy folder** に実行が許可されたフォルダーを指定 (`%LOCALAPPDATA%` などの環境変数可) | `xamlpane.preview.shadowCopyFolder` |
| コピーそのものをやめる (ビルド出力フォルダーから直接実行) | **Use shadow copy** をオフ (ビルド中はプレビューが止まります) | `xamlpane.preview.shadowCopy` |

描画プロセスがポリシーやウイルス対策でブロックされたと判断できた場合 (エラーコード `0x800704EC`, `0x800711C7`, `0x800700E1` など)、
プレビュー画面にその旨と上記の設定の案内を表示します。

## 許可リストに入れるもの (AppLocker / WDAC の例)

- `dotnet.exe` (Microsoft 署名)
- `%USERPROFILE%\.nuget\packages\avalonia\*\tools\**\Avalonia.Designer.HostApp.dll` と `%USERPROFILE%\.nuget\packages\avalonia.headless\**\Avalonia.Headless.dll` (描画プロセスが読み込む dll)
- 開発者がビルドしたアプリの出力フォルダー (例: `<ソース>\**\bin\`) と、シャドウコピー先フォルダー
- 拡張機能のフォルダー (`XamlPane.*.dll`、`PreviewHost\` 以下の `XamlPane.PreviewHost*.dll` / `.exe`)。署名付きでビルドしていれば発行元ルールにできます (下記)。

## ブロックされたときの調べ方

イベント ビューアーで次のログを見ると、どのファイルが止められたか分かります。

- `アプリケーションとサービス ログ > Microsoft > Windows > AppLocker > EXE and DLL`
- `アプリケーションとサービス ログ > Microsoft > Windows > CodeIntegrity > Operational` (WDAC)
- `アプリケーションとサービス ログ > Microsoft > Windows > Windows Defender > Operational` (ウイルス対策)

あわせて `%TEMP%\xamlpane\previewer.log` に、描画プロセスのコマンドラインと出力が残ります。

## 署名付きでビルドする

組織のコード署名証明書で、拡張機能の dll と .vsix に署名できます (証明書を指定しない通常のビルドでは署名しません)。
dll は Windows SDK の `signtool.exe`、.vsix は NuGet の `Microsoft.VSSDK.Vsixsigntool` で署名します。

```powershell
$msbuild = "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe"

# PFX ファイル: dll と .vsix の両方に署名
& $msbuild src\XamlPane.Vsix\XamlPane.Vsix.csproj /restore /t:Rebuild /p:Configuration=Release `
  /p:XamlPaneSignPfx=C:\certs\codesign.pfx /p:XamlPaneSignPfxPassword=<パスワード> `
  /p:XamlPaneSignTimestampUrl=http://timestamp.digicert.com

# 証明書ストア (CurrentUser\My) の拇印: dll のみ署名 (VsixSignTool は PFX しか受け付けないため .vsix は未署名)
& $msbuild src\XamlPane.Vsix\XamlPane.Vsix.csproj /restore /t:Rebuild /p:Configuration=Release `
  /p:XamlPaneSignThumbprint=<SHA-1 拇印>
```

- 署名の対象は `src\` 以下のプロジェクトがビルドする自前の dll (`XamlPane.Vsix`, `XamlPane.Previewer`, `XamlPane.LanguageService`, `XamlPane.PreviewHost`, `XamlPane.PreviewHost.V11` (.exe を含む), `XamlPane.Server`) です。
- 署名ありと署名なしのビルドを切り替えるときは `/t:Rebuild` を使ってください (署名済みの中間ファイルがそのまま使われることがあるため)。
- `signtool.exe` が見つからない場合は `/p:XamlPaneSignToolPath=...\signtool.exe` で指定します。
- パスワードはビルドログに出さないようにしていますが、コマンド履歴には残るので扱いに注意してください。

---

Avalonia は AvaloniaUI OÜ の登録商標です (Avalonia is a registered trademark of AvaloniaUI OÜ.)。
