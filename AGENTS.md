# AGENTS.md

## 概要

Lumin4ti は Windows 10/11 向けのメンテナンス・最適化 GUI ツール。管理者権限で自己昇格し、レジストリ・DISM・powercfg・winget・COM などを操作する。AegisOverhaul の `Maintenance.bat` から移植したもので、**コマンド丸投げをやめ可能な限り C# ネイティブに制御する**方針を継続する。

## 必須の確認

- 変更後は `dotnet build Lumin4ti.slnx` (0 warnings) と `dotnet test Lumin4ti.slnx` を通す。
- 操作フローの変更後は `pwsh -NoProfile -File scripts/verify-review-fixes.ps1` も通す。
- バージョンは `/vava` 経由でのみ更新する。
- テストでレジストリ・SCM・COM・デバイスを実変更しない。ファイル削除はテスト専用一時領域に限る。

ビルド・テスト・CI を扱う前に [commands.md](docs/agents/commands.md) を読む。

## 共通の規約

- Core から UI を参照しない。DI は `App.axaml.cs` の手動構成 (全 Singleton) を維持する。
- 外部プロセスは `ICommandExecutor` を通し、`SystemProcessResolver` のフルパス解決を外さない。
- 状態変更は `MaintenanceOperationCoordinator` の lease を通す。補償を含む `finally` より先に終了しない。
- クリーンアップは根拠 (tier A/B/L) を持つ規則データと利用者が明示した範囲だけを対象にし、認証情報・鍵・アプリ設定を消さない (詳細は [security.md](docs/agents/security.md))。実機のデバイスやデータを消して確認しない。
- 部分失敗を成功と偽らない。UI 文言を直書きせず 17 言語の辞書を更新する。
- 配布契約 (PerMachine MSI・Velopack・`win-x64`・channel `win`) は利用者の個別の明示なしに変えない (レビューや「全部直してよい」は含めない)。
- 梱包・署名・R2 公開は、リリースまたは `/vava` が明示された場合だけ行う。

## 変更前に読む詳細

- メンテナンス項目を変える前に [architecture.md](docs/agents/architecture.md) を読む (項目の型ごとの契約と親子表示)。
- 外部プロセス・復元・ファイル削除・排他・昇格・デバイス削除を変える前に [security.md](docs/agents/security.md) を読む。
- クリーンアップの規則・走査・削除・高度・スリム化を変える前に [cleanup-rules-and-deletion.md](docs/agents/cleanup-rules-and-deletion.md) を読む。
- 内容に応じて [cleanup-rule-data.md](docs/agents/cleanup-rule-data.md)、[cleanup-deletion-guards.md](docs/agents/cleanup-deletion-guards.md)、[cleanup-path-trust.md](docs/agents/cleanup-path-trust.md)、[cleanup-running-products-sqlite.md](docs/agents/cleanup-running-products-sqlite.md)、[cleanup-advanced-slim-restore.md](docs/agents/cleanup-advanced-slim-restore.md) も読む。
- レジストリクリーナーを変える前に [registry-cleaner-guards.md](docs/agents/registry-cleaner-guards.md)・[registry-cleaner-restore.md](docs/agents/registry-cleaner-restore.md)・[registry-cleaner-backup-deletion.md](docs/agents/registry-cleaner-backup-deletion.md) を読む。
- 未接続 PnP デバイスの削除を変える前に [disconnected-pnp-devices.md](docs/agents/disconnected-pnp-devices.md) を読む。
- 起動時再試行・終了・タスク実行を変える前に [workflow.md](docs/agents/workflow.md) を読む。
- コードレビューの前に [code-review-pitfalls.md](docs/agents/code-review-pitfalls.md) を読む。
- リリースの実行手順を扱う前に [release-process.md](docs/agents/release-process.md) を読む。
- ログ・winget・AUMID・状態表示の変更時とレビュー前に [conventions.md](docs/agents/conventions.md) を読む。
- UI 文言・辞書を変える前に [localization.md](docs/agents/localization.md) を読む。
- 配布・署名・リリース・移行コードを変える前に [cloudflare-r2-sigilune.md](docs/agents/cloudflare-r2-sigilune.md) を読む。
- ドメイン・更新 URL を変える前に [2026-07-2027-05-31.md](docs/agents/2026-07-2027-05-31.md) を読む (旧ドメイン `nephilim.jp` は 2026-12-06 に削除済みで、旧ホストの配信は終了した)。
- 構造と設計判断の正本は [DESIGN.md](DESIGN.md)。
