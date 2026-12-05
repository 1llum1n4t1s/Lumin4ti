# ON/OFF設定とUWP一括設定

[data-model.md](data-model.md) から分割した詳細。

## ON/OFFと補償

ON/OFFの設定切り替えとDefenderの既定設定へのリセットは永続バックアップを作成・参照しない。OFFは各RegistryToggleSpecの解除値（nullなら値の削除）へ設定し、適用前の元値には戻さない。HKLMの変更はマシン全体に作用し、CEIPのようなHKLM/HKCU混在項目でも利用者ごとの共有所有者管理は行わない。ある利用者のOFFは共有HKLM値を解除するが、他利用者のHKCUは変更しない。旧バックアップは読み込み・移行・削除しない。

操作途中の失敗・キャンセルへの補償は、直前の型付き実値をメモリにだけ保持して行う。書込み後と補償後に再照合し、補償不能・外部変更・部分失敗をログと結果へ表示する。プロセス強制終了後の復元は保証しない。Defenderリセットは既存の改ざん防止・サービス確認・変更後検証を維持し、途中失敗では変更が一部残る可能性を明示する。

## VBS/HVCI

ONはBCDとレジストリ3値の無効化、OFFはその明示設定の削除。実効状態はOS・ポリシー・再起動に依存し、OFFで保護機能が必ず有効になるとは保証しない。

## おまかせ高速化設定

`AutoSpeedupAction`（`auto-speedup`）は、Performanceカテゴリの安全な高速化項目を`AutoSpeedupStep`（項目と目標ON/OFF）の列として順に適用し、新しい設定は持たない。`IMaintenanceBundle.BundledItemIds`で束ねたIdを公開し、ViewModelは実行後（キャンセル・失敗でも）該当トグルカードを読み直す。

- 対象: 既定へ戻せて、特定のハード・症状に依らず、保護を下げず、好みやプライバシーの選択でもなく、副作用が小さいトグル。現在はメモリ圧縮（ON）、アプリ起動プリフェッチ（OFF）、ページ結合（ON）、Edgeバックグラウンド無効化、電力スロットリング無効化、スタートアップ遅延解除、電源プランのリセット、最後にDWMのリセット。除外（VBS/HVCI、好み・プライバシー系、ハード依存、UWP一括、ハイバネーション、事前起動、メニュー遅延など）は`MaintenanceActionCatalogTests`で検査する。
- 動作: トグルは`GetStateAsync`で目標と同じならスキップし、違うものだけ`SetStateAsync`する。Actionは毎回実行する。判定不能はスキップするが成功に数えず、失敗・一部適用・判定不能があれば`Partial`、全件不成立は`Failed`。キャンセルは項目間で止める。各トグルのOFF契約をそのまま使うため、永続バックアップ・一括の元に戻す・復元ポイントは持たない。
- `PowerPlanResetAction`: `powercfg -restoredefaultschemes`後にバランスを`/setactive`する。カスタムプランと個別設定が消えることを説明文に明記する。リセット失敗は`Failed`、`/setactive`失敗は`Partial`。リセット成功後は取消が来ても`/setactive`まで完了させる。`/setactive`成功後に`powercfg /change`で画面オフとスリープを明示する（電源接続時: 画面オフ120分・スリープなし(0)、バッテリー時: 画面オフ15分・スリープ30分。バッテリーが無いPCでもdcの値は設定する）。4項目すべてを試し、失敗した項目は`Partial`のDetailに理由付きで書く。リセットで既定値が短すぎるため。
- `DwmResetAction`: 外部コマンドを使わず、現在セッションの`System32\dwm.exe`（再解析ポイントでなく署名検証済み）の`dwm`プロセスだけを`Process.Kill`し、Winlogonによる自動再起動で別PIDの正規`dwm.exe`が20秒以内に現れたことを確認する。現れなければ`Failed`、対象を特定できなければ`Failed`。dwm.exeを自前で起動しない（昇格トークンの継承を避ける）。終了後の再起動確認は取消が来ても完了させる。実行中は画面が一瞬暗転・ちらつく。おまかせ高速化の最後（電源関連の後）にも束ねる。テストで実際にdwmを終了しない。
- 電源モード（Windows 11 の電源スライダーのオーバーレイ）: `/setactive`成功後に、`IPowerOverlayScheme`（本番は`PowrprofOverlayScheme`）で`powrprof.dll`の`PowerSetActiveOverlayScheme`を呼んで「最適なパフォーマンス」（`ded574b5-45a0-4f42-8737-46345c09c238`）にし、`PowerGetEffectiveOverlayScheme`で実効値を読み戻して確かめる（ノートPCではバッテリー消費が増えるため説明文に明記）。非公開APIを使う理由は、`powercfg`に電源モードを切り替える手段が無いため（実機で`/setactiveoverlay`・`/overlaysetactive`は無効なパラメーターになる）。GUIDの根拠は[電源スライダーの仕様](https://learn.microsoft.com/en-us/windows-hardware/customize/desktop/customize-power-slider)で、読み取りは実機で動作確認済み。設定の失敗・読み戻しの失敗や不一致は`Partial`。APIが無いOS（`EntryPointNotFoundException`・`DllNotFoundException`）には電源モードが無く設定対象が無いため、その旨をDetailに書き、電源プランの結果だけを返す。テストは偽の`IPowerOverlayScheme`だけを使い、実APIを呼ばない。

## UWPバックグラウンド実行

トグルではなく一括設定として扱い、毎回インストール済み対象を再列挙する。「一括OFF」はDisabled/DisabledByUserを両方1、「一括ON」は両方0にする明示的な許可であり、値の削除やWindows既定への復帰ではない。アプリ追加後も同じボタンを続けて実行できる。Windowsのポリシーやアプリ側の制約まで解除するものではない。

対象は現在の利用者のパッケージから、framework・resource・bundleを除外し、固定の`AppxManifest.xml`のApplicationとExtensionの起動属性で判定する。背景タスク専用のUWPも含め、起動属性のないデータ・コーデック宣言やデスクトップ専用アプリ、Windows 8/8.1形式は対象外とする。manifestを読み取れない場合や未知・矛盾した起動属性は、パッケージ名と原因を示して全対象の書込前に中止する。対象外と判定できる宣言と判定不能を区別し、関係のないパッケージの存在だけで一括設定を失敗させない。
