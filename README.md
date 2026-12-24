# Viewer

Windows 用の画像生成AIにて作成された画像/動画ビューワー。

本アプリ全編をClaude Code(コーディングAI)により作成しています。

<div align="center">
<a href="img/sample1.png"><img src="img/sample1.png" width="500"></a>
</div>

## 主な機能

- **生成 AI 画像のメタデータ表示** : NovelAI（ステルス / アルファ LSB）、ComfyUI（PNG / WebP / JPEG）、C2PA / Content Credentials、EXIF をポップアップ・詳細ペインで表示
- **生成 AI 動画のメタデータ表示** : ComfyUI で作成された動画（MP4 / WebM / MKV）のプロンプト / モデル / LoRA / Text encoder / VAE 等
- **動画再生** : 専用プレーヤーで再生（繰り返し再生 / 連続再生 / A-B リピート / 再生速度 / コマ送り / スクリーンショット / 詳細ペイン）。[FFmpeg](https://ffmpeg.org/) で読み込み、自前の描画で表示するので、テレビ放送の録画（MPEG-2 TS）を含む多くの形式を再生できます。録画中で伸びていく TS もそのまま再生できます。インターレース解除（しない / する / する（2 倍））と、デコードと映像処理の方式（GPU ドライバーに任せる / GPU でデコードして Viewer が処理 / CPU でデコードして Viewer が処理）を設定画面で選べます
- **タグフィルター** : タグで一覧を絞り込み
  <div align="center">
  ("sitting"でフィルタリングした例)<br>
  <a href="img/sample4.png"><img src="img/sample4.png" width="400"></a>
  </div>
- **複数枚表示** : 1枚はもちろん、2枚だけでなく16枚まで同時表示可能  
  <div align="center">
  <a href="img/sample2.png"><img src="img/sample2.png" width="400"></a>
  </div>   
  <div align="center">
  表示時のトリミングON/OFFも指定可能<br>
  <a href="img/sample3.png"><img src="img/sample3.png" width="400"></a>
  </div>

### 対応形式

- 画像 :  
  JPEG / PNG / GIF / WebP / BMP / TIFF（TIFF は内部で PNG に変換して表示）
- 動画 :  
  MP4 / M4V / MOV / WebM / MKV / AVI / WMV / MPEG / TS / M2TS / FLV / 3GP など（再生できない動画は
  プレーヤーから「既定のアプリで開く」で外部再生できます。一覧のサムネイルはエクスプローラーと
  同じ範囲の形式で表示されます）

## 動作要件

- **Windows 11** : 追加モジュールなしで動作します。
- ソースからビルドする場合 : [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) が必要です。

配布バイナリは .NET 8 ランタイムを内包しており、初回起動時に展開処理が走るため少々起動に時間がかかります。
Windows 10 でも WebView2 ランタイムを入れれば理論上動作しますが、動作確認はとっていません。

## ビルド

単一 exe（ランタイム内包）として発行します。動画再生に使う FFmpeg の DLL は exe に含めず、exe の隣に出力します。発行すると、配布用の zip まで自動で作られます。

ビルドの前に FFmpeg を用意します（リポジトリには含めていません）。

1. [FFmpeg-Builds のリリース](https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases) から、FFmpeg 8.1 の
   **LGPL 版・共有ライブラリ**（`ffmpeg-n8.1-latest-win64-lgpl-shared-8.1.zip`）を入手します。
   GPL 版（名前に `gpl` を含むもの）は使いません。
2. 中の `bin` フォルダーの DLL（`av*.dll` / `sw*.dll`）をリポジトリの `vendor/ffmpeg/bin/` に置きます。
   ライセンス文はリポジトリの `licenses/ffmpeg-LICENSE.LGPL.txt` を使います。

`vendor/ffmpeg/bin/` に DLL が無くてもデバッグ用のビルドはできますが、動画は再生できません（その旨が表示されます）。
発行（下のコマンド）は DLL が無いとエラーになります。

```pwsh
dotnet publish Viewer/Viewer.csproj `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeAllContentForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true
```

出力:

- `dist/Viewer.zip` : 配布物。中身は `Viewer` フォルダー 1 つで、下の `dist/package/Viewer/` と同じです
- `dist/package/Viewer/` : 配布するファイル一式
  - `Viewer.exe`
  - FFmpeg の DLL（`avcodec-62.dll` / `avdevice-62.dll` / `avfilter-11.dll` / `avformat-62.dll` / `avutil-60.dll` / `swresample-6.dll` / `swscale-9.dll`）
  - `ffmpeg-LICENSE.LGPL.txt`
- `Viewer/bin/Release/net8.0-windows/win-x64/publish/` : 発行先（同じファイルが出力されます。ここで起動すると設定ファイルなどもここに作られます）

## 実行 / データの保存場所

`Viewer.exe` を任意のフォルダに置いて実行すると、その横に以下が作られます（ポータブル構成）:

- `settings.toml` — アプリ設定（起動フォルダ / 表示設定 / 各種オプション）
- `shortcuts.json` — ショートカット（キー / マウス / ジェスチャ）の割り当て
- `WebView2Data/` — WebView2 ランタイムのユーザーデータ

別マシンへ移行する場合は、これらを exe ごとコピーすれば設定込みで動きます。

## ディレクトリ構成

```
viewer.sln                      ソリューション
Viewer/
├── App.xaml(.cs)               アプリのエントリポイント
├── MainWindow.xaml(.cs)        メインウィンドウ（ツリー + ファイル一覧 + 詳細ペイン）
├── ImageWindow.xaml(.cs)       画像ビューアウィンドウ
├── VideoWindow.xaml(.cs)       動画プレーヤーウィンドウ
├── SettingsWindow.*            設定ウィンドウ
├── ShortcutsWindow.*           ショートカット設定ウィンドウ
├── Video/                      動画再生（Native/ が再生エンジン: FFmpeg で読み込み・デコードし、Direct3D 11 で描画）
├── Ipc/                        WebView2 ⇔ ホストの IPC ブリッジ（Tauri 互換シム）
├── Backend/                    列挙 / ファイル操作 / 書庫 / 画像変換 / メタデータ / 設定
├── Shell/                      Win32 シェル連携（ツリー / IFileOperation / コンテキストメニュー / アイコン）
├── WebAssets/                  WebView2 に配信する HTML / CSS / JS（一覧・ビューア・詳細・設定）
└── Resources/icon/app.ico      アプリアイコン
```

## 技術構成

- **WPF + .NET 8**（`net8.0-windows`）をホストに、UI の大部分を **WebView2**（HTML / CSS / JS）で描画
- WebView2 と C# ホスト間は postMessage 上に構築した **Tauri 互換 IPC シム**（`window.invoke` / イベント）で通信
- ファイル操作・ツリー・コンテキストメニューは Win32 シェル API（`IShellItem` / `IFileOperation` / `IContextMenu`）を直接利用してエクスプローラーと同等の挙動を実現
- 動画は自前の再生エンジンが子ウィンドウへ描画し、その上に背景を透過にした WebView2 の操作画面を重ねる。読み込みとデコードは [FFmpeg](https://ffmpeg.org/)（[FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) 経由）、描画は Direct3D 11、音声出力は XAudio2（どちらも [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) 経由）。インターレース解除・色変換・拡大縮小を 1 回の描画で済ませ、性能の低い GPU でも軽く動くようにしている
- 設定は [Tomlyn](https://github.com/xoofx/Tomlyn)（TOML）、書庫は [SharpCompress](https://github.com/adamhathcock/sharpcompress)、画像メタデータ（C2PA）は [PeterO.Cbor](https://github.com/peteroupc/CBOR) を使用

## 注意 / 免責事項

- 生成 AI 画像・動画のメタデータ表示は、各フォーマット（NovelAI / ComfyUI / C2PA など）の仕様に依存します。フォーマット側の変更や情報が埋め込まれていないファイルでは表示できないことがあります。
- ご利用は自己責任でお願いします。

## ライセンス

本プロジェクトは [MIT License](LICENSE) です。

配布物に同梱している FFmpeg の DLL は [FFmpeg-Builds](https://github.com/FFmpeg-Builds/FFmpeg-Builds) の LGPL 版ビルドで、
本プロジェクトとは別に LGPL（`ffmpeg-LICENSE.LGPL.txt`）で提供されます。ソースコードは
[FFmpeg](https://ffmpeg.org/) から入手できます。DLL は同じ名前の別のビルドに差し替えて使えます。
FFmpeg を呼び出すための [FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) も LGPL です。
