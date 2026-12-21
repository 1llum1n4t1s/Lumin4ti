# ON/OFF設定とUWP一括設定

[data-model.md](data-model.md) から分割した詳細。

## ON/OFFと補償

ON/OFFの設定切り替えとDefenderの既定設定へのリセットは永続バックアップを作成・参照しない。OFFは各RegistryToggleSpecの解除値（nullなら値の削除）へ設定し、適用前の元値には戻さない。HKLMの変更はマシン全体に作用し、CEIPのような混在項目でも利用者ごとの所有者管理はしない（OFFは共有HKLM値を解除し、他利用者のHKCUは変えない）。旧バックアップは扱わない。

操作途中の失敗・キャンセルへの補償は、直前の型付き実値をメモリにだけ保持して行う。書込み後と補償後に再照合し、補償不能・外部変更・部分失敗をログと結果へ表示する。プロセス強制終了後の復元は保証しない。Defenderリセットは改ざん防止・サービス確認・変更後検証を維持し、途中失敗で変更が残り得ることを明示する。

## VBS/HVCI

ONはBCDとレジストリ3値の無効化。OFFは`EnableVirtualizationBasedSecurity`とHVCIの`Enabled`を1にし、`hypervisorlaunchtype`と`LsaCfgFlags`は削除する（値の削除だけでは保護が戻るとは限らないため）。表示は4値すべて無効ならON、`hypervisorlaunchtype`が`off`でなくHVCIが0でもなければOFF、それ以外はカスタム（Windowsの更新や設定画面で`LsaCfgFlags`等が残ってもOFFと示すため）。HVCIを直接有効にすると互換性確認を経ないので、非対応ドライバーで起動に失敗し得ることを説明文に出す。実効状態はOS・ポリシー・再起動に依存する。

## おまかせ高速化設定

`AutoSpeedupAction`（`auto-speedup`）は、カタログの項目（各カードと同じインスタンス）を`AutoSpeedupStep`（項目と目標ON/OFF）の列として順に適用し、新しい設定は持たない。`IMaintenanceBundle.BundledItemIds`で束ねたIdを公開し、ViewModelは実行後（キャンセル・失敗でも）該当カードを読み直す。

- 対象: 利用者が指定した項目の一覧とする。保護を下げる項目（VBS/HVCI）は含めない。順序は、トグル・一括設定（メモリ圧縮ON、アプリ起動プリフェッチOFF、ページ結合ON、UWPアプリの事前起動OFF、Edgeバックグラウンド無効化、Recall無効化ON、電力スロットリング無効化、スタートアップ遅延解除、UWPバックグラウンド実行の一括OFF）、単発の操作（システムフォルダ名の修復、トレイのアイコンキャッシュのリセット、カーネルページング設定を既定へ、NVIDIAの割り込み分散設定、環境変数Pathのソート）、電源プランのリセット、最後にDWMのリセット。SysMainのトグル、Prefetchの削除、修復カテゴリの削除系の項目は含めない。対象と除外は`MaintenanceActionCatalogTests`で検査する。
- 動作: トグルは`GetStateAsync`で目標と同じならスキップし、違うものだけ`SetStateAsync`する。一括設定は目標の向きを毎回`ApplyAsync`し、Actionは毎回実行する。`NotApplicableReason`がある項目（Recallの機能が無いPC、SysMainが無効のPCのMMAgent項目）は理由を示して対象外にし、失敗に数えない。判定不能はスキップするが成功に数えず、失敗・一部適用・判定不能があれば`Partial`、全件不成立は`Failed`。キャンセルは項目間で止める。永続バックアップ・一括の元に戻す・復元ポイントは持たない。
- `PowerPlanResetAction`: `powercfg -restoredefaultschemes`後にバランスを`/setactive`する。カスタムプラン等が消えることを説明文に明記する。リセット失敗は`Failed`、`/setactive`失敗は`Partial`。リセット成功後は取消が来ても`/setactive`まで完了させる。`/setactive`成功後に`powercfg /change`で画面オフとスリープを明示する（リセット後の既定値が短すぎるため。AC: 画面オフ120分・スリープなし、DC: 画面オフ15分・スリープ30分。バッテリーの無いPCでもDCを設定）。4項目すべてを試し、失敗は`Partial`のDetailに理由付きで書く。
- `DwmResetAction`: 外部コマンドを使わず、現在セッションの`System32\dwm.exe`（再解析ポイントでなく署名検証済み。埋め込み署名が無い場合`0x800B0100`に限りOSのカタログ署名を検証し、署名者Common Nameは`Microsoft Windows`を要求する。どの段階の失敗も拒否する。カタログ検証はOSファイル向けの`TryVerifyOperatingSystemFile`だけが行う）の`dwm`プロセスだけを`Process.Kill`し、Winlogonによる自動再起動で別PIDの正規`dwm.exe`が20秒以内に現れたことを確認する。現れない・対象を特定できない場合は`Failed`。昇格トークンの継承を避けるためdwm.exeを自前で起動しない。再起動確認は取消が来ても完了させる。画面が一瞬ちらつく。テストでdwmを終了しない。
- 電源モード（Windows 11の設定の「電源モード」）: `/setactive`成功後に、`IPowerModeSettings`（本番は`PowrprofPowerModeSettings`）で`powrprof.dll`の`PowerSetUserConfiguredACPowerMode`に「最適なパフォーマンス」、`PowerSetUserConfiguredDCPowerMode`に「最適な電力効率」を設定し、対応する`PowerGetUserConfigured{AC,DC}PowerMode`で読み戻して確かめる。`powercfg`に電源モードの切替手段が無いためAPIを使う（GUIDの根拠は[電源スライダーの仕様](https://learn.microsoft.com/en-us/windows-hardware/customize/desktop/customize-power-slider)）。片方の失敗・不一致はもう片方を試したうえで`Partial`。このAPIが無いOS（Windows 10など）では、`IPowerOverlayScheme`（本番は`PowrprofOverlayScheme`）で非公開の`PowerSetActiveOverlayScheme`を呼び、今の電源の側（接続中は最適なパフォーマンス、バッテリー中は最適な電力効率）だけを設定して`PowerGetEffectiveOverlayScheme`で読み戻し、もう一方を変えていないことをDetailに書く。電源の状態を判定できない場合は変更せず`Partial`。どちらのAPIも無いOSではその旨をDetailに書き、電源プランの結果を返す。テストは偽の`IPowerModeSettings`と`IPowerOverlayScheme`だけを使う。

## SysMainとMMAgent

`SysMainServiceToggle`（`sysmain-service`）はONが自動開始で実行中（Windows既定）、OFFが無効で停止。開始の種類と稼働状態の読み取りのどちらかに失敗すれば判定不能とし、片方だけ変わった結果は`Partial`にする。停止は依存サービスが停止中と確認できる場合に限る。MMAgentの実装は`sysmain.dll`にあるため、MMAgentのトグル4件はこの項目の子にする（`mmagent-operation-api`はアプリ起動プリフェッチの子のまま）。SysMainは他の操作から自動で有効化しない。

## 不具合解消の削除

容量を増やすことが目的でない削除は、クリーンアップ画面の規則にせず修復カテゴリのカードにする（アイコン・サムネイル・フォントキャッシュ、検索インデックス、DNSキャッシュ、無効なショートカット、無効なタスク）。Prefetchの削除はパフォーマンスの単発項目（`prefetch-reset`）。`cleanup-shell-cache`と`cleanup-os-index`のIdは保存済みの対象除外と起動時再試行のため変えず、`prefetch-reset`は`cleanup-os-index`の対象除外を引き継ぐ。無効なショートカット・タスクは固定ハンドラーを`IMaintenanceConfirmedAction`で呼び、走査して件数を示し、利用者が確認した場合だけ削除する。走査していない実行と、対話利用者を確認できない場合は何も削除しない。

## UWPバックグラウンド実行

トグルではなく一括設定として扱い、毎回インストール済み対象を再列挙する。「一括OFF」はDisabled/DisabledByUserを両方1、「一括ON」は両方0にする明示的な許可であり、値の削除やWindows既定への復帰ではない。Windowsのポリシーやアプリ側の制約は解除しない。

対象は現在の利用者のパッケージから、framework・resource・bundleを除外し、固定の`AppxManifest.xml`のApplicationとExtensionの起動属性で判定する。背景タスク専用のUWPも含め、起動属性のないデータ・コーデック宣言やデスクトップ専用アプリ、Windows 8/8.1形式は対象外とする。manifestを読み取れない場合や未知・矛盾した起動属性は、パッケージ名と原因を示して全対象の書込前に中止する。対象外と判定できる宣言は判定不能と区別し、無関係なパッケージで失敗させない。
