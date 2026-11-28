# 管理された PC での利用 (管理者向け)

AppLocker / WDAC (Windows Defender Application Control) / ウイルス対策 / ファイアウォールなどで利用が制限された PC で
avaloniavs (Visual Studio 拡張機能と VS Code 拡張機能) を使うときに、何が起動し、何が通信し、どこに書き込むかをまとめたものです。

## 起動するプロセス

| プロセス | 内容 |
|---|---|
| `devenv.exe` (VS) | 拡張機能本体は VS のプロセス内で動きます。 |
| `dotnet.exe exec … Avalonia.Designer.HostApp.dll …` | プレビューを描画するプロセス。`Avalonia.Designer.HostApp.dll` は Avalonia の NuGet パッケージに含まれるもの (`%USERPROFILE%\.nuget\packages\avalonia\<版>\tools\<tfm>\designer\`)。プレビュー対象のアプリ (利用者がビルドした dll) をこのプロセスが読み込み、`App` やコントロール、デザイン時データなどの利用者コードを実行します。x86 専用アプリでは x86 版の `dotnet.exe` を使います。 |
| `Avalonia.Designer.HostApp.exe` | .NET Framework 向けアプリの場合は `dotnet.exe` の代わりにこれが起動します。 |
| `dotnet.exe AvaloniaVs.Server.dll` | VS Code 拡張機能のみ。言語サーバー兼プレビュー管理。 |

## 通信

| 誰が | 何を | 相手 |
|---|---|---|
| VS (または VS Code の言語サーバー) | TCP 待ち受け、`127.0.0.1` の空きポート (毎回変わる) | 描画プロセスだけが接続します (Avalonia 標準のプレビュー通信方式 `tcp-bson`)。 |
| 描画プロセス | 上記ポートへ接続 | `127.0.0.1` のみ |
| 描画プロセス (HTML 方式を選んだときだけ) | HTTP 待ち受け、`127.0.0.1` の空きポート | 利用者のブラウザ |
| VS ⇔ 描画プロセス (Ctrl+Click 補助を有効にしているとき) | 名前付きパイプ `avaloniavs-<GUID>` | 同じ PC 内のみ |

- `0.0.0.0` など外部から届くアドレスでは待ち受けません。Windows Defender ファイアウォールは `127.0.0.1` だけの待ち受けでは警告を出しません (VS 2026 で確認済み)。
- 拡張機能が自分から外部のサーバーへ通信することはありません (テレメトリ、ライセンス確認、サインインはありません)。ただし拡張機能内部の例外は VS 標準の障害報告の仕組みに渡しているため、VS 自体のテレメトリ設定に従って Microsoft に送られることがあります。

## 書き込むファイル

| 場所 | 内容 |
|---|---|
| `%TEMP%\avaloniavs\previewer.log` | ログ |
| `%TEMP%\avaloniavs-previewer-shadow\<GUID>\` | ビルド結果のコピー (シャドウコピー)。プレビューはここから実行され、終了時に削除されます。場所は設定で変えられます。 |

## 環境変数 / デバッガー

- Ctrl+Click 補助が有効なとき、描画プロセスに `DOTNET_STARTUP_HOOKS=<拡張機能のフォルダー>\AvaloniaVs.DesignerHook.dll` と `AVALONIAVS_INSPECTOR_PIPE` を設定して起動します (.NET の公式機能である「スタートアップフック」)。EDR 製品によってはこれを「別プロセスへの dll 読み込み」として記録することがあります。
- 開発者モードの「Debug」ボタンを押したときだけ、`AVALONIAVS_WAIT_FOR_DEBUGGER` などを設定し、VS のデバッガーを描画プロセスに接続します。

## 制限のある環境向けの設定

| 目的 | Visual Studio (ツール > オプション > Avalonia > Previewer) | VS Code (設定) |
|---|---|---|
| `%TEMP%` からの実行が禁止されている | **Shadow copy folder** に実行が許可されたフォルダーを指定 (`%LOCALAPPDATA%` などの環境変数可) | `avaloniavs.preview.shadowCopyFolder` |
| コピーそのものをやめる (ビルド出力フォルダーから直接実行) | **Use shadow copy** をオフ (ビルド中はプレビューが止まります) | `avaloniavs.preview.shadowCopy` |
| 補助 dll / スタートアップフックが禁止・検知される | **Ctrl+Click helper (startup hook)** をオフ (Ctrl+Click での要素ジャンプだけが使えなくなります) | `avaloniavs.preview.designerHook` |

描画プロセスがポリシーやウイルス対策でブロックされたと判断できた場合 (エラーコード `0x800704EC`, `0x800711C7`, `0x800700E1` など)、
プレビュー画面にその旨と上記の設定の案内を表示します。

## 許可リストに入れるもの (AppLocker / WDAC の例)

- `dotnet.exe` (Microsoft 署名)
- `%USERPROFILE%\.nuget\packages\avalonia\*\tools\**\Avalonia.Designer.HostApp.dll` (または `.exe`)
- 開発者がビルドしたアプリの出力フォルダー (例: `<ソース>\**\bin\`) と、シャドウコピー先フォルダー
- 拡張機能のフォルダー (`AvaloniaVs.*.dll`)。署名付きでビルドしていれば発行元ルールにできます (下記)。

## ブロックされたときの調べ方

イベント ビューアーで次のログを見ると、どのファイルが止められたか分かります。

- `アプリケーションとサービス ログ > Microsoft > Windows > AppLocker > EXE and DLL`
- `アプリケーションとサービス ログ > Microsoft > Windows > CodeIntegrity > Operational` (WDAC)
- `アプリケーションとサービス ログ > Microsoft > Windows > Windows Defender > Operational` (ウイルス対策)

あわせて `%TEMP%\avaloniavs\previewer.log` に、描画プロセスのコマンドラインと出力が残ります。

## 署名付きでビルドする

組織のコード署名証明書で、拡張機能の dll と .vsix に署名できます (証明書を指定しない通常のビルドでは署名しません)。
dll は Windows SDK の `signtool.exe`、.vsix は NuGet の `Microsoft.VSSDK.Vsixsigntool` で署名します。

```powershell
$msbuild = "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe"

# PFX ファイル: dll と .vsix の両方に署名
& $msbuild src\AvaloniaVs.Vsix\AvaloniaVs.Vsix.csproj /restore /t:Rebuild /p:Configuration=Release `
  /p:AvaloniaVsSignPfx=C:\certs\codesign.pfx /p:AvaloniaVsSignPfxPassword=<パスワード> `
  /p:AvaloniaVsSignTimestampUrl=http://timestamp.digicert.com

# 証明書ストア (CurrentUser\My) の拇印: dll のみ署名 (VsixSignTool は PFX しか受け付けないため .vsix は未署名)
& $msbuild src\AvaloniaVs.Vsix\AvaloniaVs.Vsix.csproj /restore /t:Rebuild /p:Configuration=Release `
  /p:AvaloniaVsSignThumbprint=<SHA-1 拇印>
```

- 署名の対象は `src\` 以下のプロジェクトがビルドする自前の dll (`AvaloniaVs.Vsix`, `AvaloniaVs.Previewer`, `AvaloniaVs.LanguageService`, `AvaloniaVs.DesignerHook`, `AvaloniaVs.Server`) です。
- 署名ありと署名なしのビルドを切り替えるときは `/t:Rebuild` を使ってください (署名済みの中間ファイルがそのまま使われることがあるため)。
- `signtool.exe` が見つからない場合は `/p:AvaloniaVsSignToolPath=...\signtool.exe` で指定します。
- パスワードはビルドログに出さないようにしていますが、コマンド履歴には残るので扱いに注意してください。
