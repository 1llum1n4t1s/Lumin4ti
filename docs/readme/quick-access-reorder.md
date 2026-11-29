# クイックアクセスの並べ替え

[data-model.md](../design/data-model.md) から分割した詳細。

## 外すピン留めと残すピン留め

Shell名前空間を開けないピン留めのうち、存在しないと確実に言えるものだけを外す。それ以外（UNC、`::{GUID}`、`shell:`、ライブラリ、準備未完了のドライブ、ネットワークドライブ、CDなど）は、外すと付け直せずピン留めを失うため残す。残した項目があれば部分成功として対象パスを表示する。

存在しないと判定するのは次のどちらかだけである。

- (a) `X:\` 形式で、ドライブ種類がFixed・Ramかつ準備完了（Removableは残す）、`[IO.File]::GetAttributes` がFileNotFound・DirectoryNotFoundを投げ、上位の既存フォルダーに再解析ポイントが無いもの（その他の例外は残す）。
- (b) ドライブ文字自体が無く（`NoRootDirectory`）、`HKLM\SYSTEM\MountedDevices`・`HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\DOS Devices`・`HKCU:\Network\<文字>` のどれにも割り当てが無いもの。ドライブ文字を割り当てる既知アプリ（Google ドライブ（`Drive File Stream\<版>\GoogleDriveFS.exe` が実在するときだけ）、VeraCrypt、rclone、Cryptomator、pCloud Drive、Box Drive、ImDisk、WinFsp、Dokan）がファイルの存在で導入済みと分かれば(b)は使わない（一覧外のソフトが割り当てる文字は外れ得る）。HKLMの2か所は昇格側が読み、`[A-Z]` の文字だけをスクリプトへ埋め込む（読めなければ(b)を無効にする）。

外す件数は1回50件までで、超えた分は残して警告する。

## 検証と復元

位置は保証しない（再ピン留めした項目の位置はShellが決める）。実状態の検証は「集合が一致する（大文字小文字無視）」ことと「開ける項目だけの並びが昇順」であることを確かめる。復元後の最終検証だけは元の並びと完全一致を求める。

判定は検証済みバックアップとjournalより前に行い、外す処理はjournal保存後に同じトランザクションで項目ごとに行って、一覧から消えたことを確認する。途中で失敗したら外した項目も含めてバックアップから全件復元する。結果schema 4の `RemovedMissingPaths` に外したパスを入れる。
