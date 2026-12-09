# HandpickerStudio

複数のComfyUI環境で生成した画像を、Checkpointやフォルダごとに閲覧・整理するWindowsアプリです。

[English](#quick-start) · [简体中文](#快速入门)

## 起動

Windows 11 x64 と **.NET 10 Windows Desktop Runtime（x64）** が必要です。Microsoftの公式ページで「.NET Desktop Runtime」のWindows x64を選んでください。 [Microsoft公式の .NET 10 ダウンロード](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

[GitHub Releases](https://github.com/ruminar/HandpickerStudio/releases) から `HandpickerStudio-<version>-win-x64.zip` を取得してください。配布物はFramework-dependentのポータブルZIPです。.NETランタイムは同梱されません。書き込み可能なフォルダにZIPを展開し、`HandpickerStudio.exe` を起動してください。アプリ本体は標準ユーザー権限で利用できます。

<img width="1207" height="887" alt="image" src="https://github.com/user-attachments/assets/c8669421-c99f-45c5-9ef6-b212adc893b4" />


## 画像を閲覧する

1. **登録**からプロジェクト名とComfyUIフォルダーを指定します。ポータブル版の `ComfyUI_windows_portable` と、その中の `ComfyUI` 本体のどちらも選べます。標準フォルダーと `extra_model_paths.yaml` のCheckpoint参照先を確認し、検出したHandpickerSuiteの評価JSONと連携情報を表示します。手動で登録する場合は、**手動設定・キャッシュ保存先** を開きます。
2. **参照ルート**で画像のOutputをフォルダ選択または直接入力で指定します。入力を確定したときにArchiveが空欄なら、Outputと同じ階層に `_archive` を付けたパスが入ります。Archiveは変更できます。各参照ルートに専用のArchiveを指定し、その直下に `default` や任意のラベルを保存します。ルートはカードから有効・無効を切り替えられます。
   全プロジェクトのArchiveと他のArchive・Outputが同じフォルダーや親子関係を指す場合は、保存を止めます。ジャンクションや自分のPCのSMB共有など、実体を確認できる別名も検査します。別プロジェクトから同じOutputを参照できます。検査の範囲はこの展開先のHandpickerStudioに登録したプロジェクトです。
3. 評価別の一覧でCheckpointを選択します。画像は **一覧**、**タイル**、画像だけの **タイル(簡易)** で表示できます。ホイール1目盛りで画像を1段送ります。タイルでは `Ctrl`＋ホイールで画像の大きさを変えられます。
4. 画像をダブルクリックして個別ビューワを開きます。左右キー、またはホイールを上に回して前の画像、下に回して次の画像へ移動できます。所属を判定できない画像は **所属未確定** から確認できます。

**一覧** 表示では、ファイル名、参照ルート、パス、作成日時の順に表示します。画像一覧の右上で **辞書順**、**作成日時（新しい順）**、**作成日時（古い順）** を選べます。どのレイアウトでも選んだ順序で画像を並べます。

Checkpointの評価別ペインは、見出しをクリックすると開閉できます。ペインごとにスクロールでき、展開したペイン間の境界をドラッグすると高さを調整できます。

左右ペインのタブは、見出しをドラッグすると反対側へ移動したり、同じ側で並べ替えたりできます。閉じている側もドラッグ中は表示されます。配置と順序は次回起動時に復元されます。上部のアイコンは、現在右側にあるタブのペインを開閉します。

**フォルダビュー** では、有効な参照ルートごとにOutput・Archiveの実フォルダを確認できます。フォルダを選ぶと直下の画像を表示し、**サブフォルダを含む** をオンにすると配下も表示します。最上位を折りたたむと見出しだけになり、その分だけ開いているツリーが広がります。

0.1.7以降は、新規登録で **独立プロジェクト** を選べます。プロジェクト名と参照ルートを設定すると、ComfyUIやHandpickerSuiteの設定をせずにフォルダビューから画像を閲覧できます。振り分け設定とルールセット一覧の右クリックから、選択したOutputフォルダ以下やプロジェクト全体にルールを適用できます。前日以前の画像が対象で、日付フォルダのない画像も扱えます。Archive内ではラベルの `$$$` 配下に元の相対パスを保ちます。**表示画像** タブには参照ルート全体の枚数が表示され、同名ラベルをまとめて復元できます。

### Windowsとのファイル連携

- 画像一覧や個別画像ウインドウで `Ctrl+C` を押すと、1枚なら原寸の画像データと元ファイル、複数なら元ファイル一覧をコピーします。`Ctrl+X` は画像ファイルを切り取り、貼り付けると移動します。右クリックからファイル名やパスをコピーし、エクスプローラーで選択することもできます。
- フォルダビューでOutput・Archiveの実フォルダを選ぶと、`Ctrl+V` やドラッグ＆ドロップで画像ファイルを置けます。移動・コピー先は指定したフォルダの直下です。同名ファイルはスキップします。直接配置したArchive画像の所属と復元対象は既存のArchive構造に従います。
- `Ctrl+A` は現在の画像一覧を全選択、`F2` は画像1枚またはフォルダ名の変更、`F5` は再読み込みです。明示的なコピー・移動・改名は当日の画像にも使えます。

上部の右ペインのアイコン（**画像フィルター**）を押し、**JPEGコメント検索** タブで1枚選んだJPEGのコメントを表示・コピーできます。画像一覧との境界をドラッグすると、ペインの幅を調整できます。検索条件は1行ずつ入力し、各行の **適用** または `Enter` で確定します。適用中の条件すべてがコメント全文のどこかにあれば一致します。所属未確定の一覧も検索できます。見出しの漏斗で、条件を残したまま絞り込みを一時解除・再開できます。

**表示画像** タブでは、OutputとArchiveの各ラベルを組み合わせて表示できます。右上の現在の表示範囲を押しても同じタブが開きます。ツリーの枚数は現在のプロジェクト全体の集計で、JPEGコメントの絞り込みはオンにした保存場所に適用されます。OutputとArchiveを同時に表示すると、Archive画像の左上に `default` は中空の丸、ほかはラベルの先頭1文字が付きます。マークにマウスを置くと正式なラベル名を確認できます。

Outputの下にある **本日のOutput画像を表示** と **過去のOutput画像を表示** は個別に切り替えられます。日付フォルダーか最終更新日が本日の画像を本日分として扱います。親のOutputは両方オン・部分選択・両方オフを示し、クリックで両方をまとめて切り替えます。両方オフにすると、Outputは一覧とJPEGコメント検索の対象から外れます。現在の表示範囲は右上のボタンで確認できます。

画面下部には、選択中の枚数と、絞り込み後の画像一覧にあるOutput・Archiveラベル別の内訳、合計を表示します。ラベルが多い場合は、内訳にマウスを置くと全項目を確認できます。

**アプリの設定** の配色は **ライト**、**ダーク**、**システムに合わせる** から選べます。**画像キャッシュを作る** の初期値はオフです。オンにすると一覧用の縮小画像を保存します。オフに戻すと、このアプリの設定で作成した画像キャッシュを削除します。

キャッシュがオンのときは、前日以前のJPEGから読み取ったコメントも同じキャッシュ領域に保存します。表示・検索で再利用し、当日の画像は元のJPEGを読みます。Studioの外で画像を差し替えた場合は **更新** で一覧とファイル情報を読み直せます。キャッシュをオフにするとコメントのキャッシュも削除します。

**表示言語** はシステムに合わせる、日本語、English、简体中文から選べます。変更は次回起動時に反映されます。

画像をごみ箱に送ったときや、プロジェクト間の振り分け・Checkpoint廃棄で画像を移動したときは、元のパスに対応するキャッシュを取り除きます。キャッシュの整理に失敗した場合は別途お知らせします。

Archive化と解除では、作成済みのサムネイル・コメントキャッシュを移動先に引き継ぎます。キャッシュがまだない画像は、表示や検索で読み取ったときに作成します。

登録を外すには、プロジェクト設定の **登録の解除** タブで **登録解除** を押し、確認画面で承認します。画像とCheckpointは元の場所に残ります。

## 画像を整理する

**フォルダビュー** の右クリックメニューで、前日以前のOutput画像をまとめてArchiveへ移動できます。現在のプロジェクトのCheckpointに属する画像はCheckpoint別に、候補が見つからない画像は保存先ラベル配下の `$$$` に入ります。`$$$` の画像も元のOutputへ戻せます。OutputとArchiveのサブフォルダは改名やごみ箱への移動もできます。登録ルートや共有範囲、廃棄済みCheckpointのフォルダは改名・削除から保護されます。

Checkpointプロジェクトと独立プロジェクトの両方で、フォルダビューのArchive直下にあるラベルを右クリックし、**Outputに戻す** を選ぶと、その参照ルートの元の場所に画像を復元できます。プロジェクト全体を戻す場合は、プロジェクト設定の **Archiveを戻す** を使います。

フォルダ、Checkpoint、**所属未確定** の右クリックの **アーカイブ化** では、ラベルの直接指定または登録済みのルールセットでの振り分けを選べます。**対象を確認** でラベルごとの枚数を確認し、**Archive実行** で移動します。ルールに一致しない画像はOutputに残ります。承認時の保存方法・ラベル・ルールセットはプロジェクトごとに記憶します。フォルダにルールを適用するときは、対象のOutputフォルダを右クリックします。

Archive化やOutputへの復元、ラベルから `default` へ戻す操作の後は、**更新** と同じ処理でフォルダツリーと画像一覧を自動的に読み直します。

- 画像一覧の右クリックから、ごみ箱への移動、移動先プロジェクトの選択、代表サムネイルの設定ができます。`Ctrl` や `Shift` で複数選択できます。個別ビューワでは `Delete` キーで表示中の画像をごみ箱へ送れます。所属未確定の画像が含まれるときは、対象枚数と元の保存パスを確認できます。
- **プロジェクトへ移動** では、移動先のプロジェクトと参照ルートを指定します。画像のファイル名と一意に一致するCheckpointのArchiveへ移動します。所属未確定の画像や複数画像にも使えます。候補がない、または複数ある画像は元の場所に残ります。代表サムネイルは選んだ元画像からJPEGを生成し、Checkpointと同じフォルダーに保存します。
- 別のドライブやネットワーク共有にまたがる参照ルートを設定するときは、保存前に確認が出ます。画像を実際にコピーして移動する場合も実行前に確認し、コピーの完了を確認してから元画像を削除します。
- プロジェクト間のラベル重複は、Outputの実体が重なる範囲で判定します。同じPCのローカルパスとSMB共有経由のパスが同じ場所を指す場合も、重複するラベルの画像は **所属未確定** に表示します。旧版の保留が残り、候補が現在のプロジェクトで一意の場合は、所属を確認してから右クリックの **旧版の保留を解除…** で再照合できます。
- プロジェクト設定の **サムネイル** タブにある **サムネイル一括登録** で、保存済みの設定に基づいて未設定分をまとめて登録できます。Archiveを優先し、相対パス順で最初に読み込める画像を使います。登録済みのサムネイルはそのまま残ります。
- プロジェクト設定の **アーカイブ設定** で **Archive実行** を選ぶと、Output画像をCheckpoint別に移動します。対象は、Output内の相対パスに `YYYYMMDD` 形式の日付フォルダーがあり、その日付と画像の最終更新日がどちらも前日以前で、所属するCheckpointが一意に決まる画像です。たとえば `20261125/image_model_0001.jpg` は、11月26日以降に実行し、最終更新日も前日以前なら対象になります。
- **Archiveを開く** からエクスプローラーで成果物を取り出せます。**Archiveを戻す** では、Archive化で移動した画像のうちArchiveに残っているものを元のOutputへ戻します。Checkpointを複数選択し、右クリックの **アーカイブ化**・**アーカイブ化解除** から対象を絞ることもできます。起動時の自動実行は既定でオフで、解除を実行するとオフになります。
- JPEGコメントの検索結果から **一致画像をArchive化** を使えます。確認で保存先ラベルを指定すると、各Archive管理領域の **ラベル → Checkpoint** の階層に保存します。空欄と通常の手動Archive化では `default` を使います。表示中のCheckpointでは、対象を集計して件数を確認できます。プロジェクト全体では、現在表示していないCheckpointも含む旨を確認し、**Archive実行** を押してから対象を検索します。別ラベルを指定して **defaultの画像も対象にする** をオンにすると、同じ範囲と検索条件に合う `default` の画像もそのラベルに移動します。既定はオフです。保存先が別ラベルなら、`default` の対象画像が0件でもオンにできます。保存先が `default` のときはオフとして扱います。移動した画像を解除すると、最初にあったOutputの場所へ戻ります。
- **画像フィルター → 振り分け設定** の上部でルールセットを選択・追加し、名前を編集できます。上部とルール一覧下部にある **保存** は、どちらも名前と全ルールを一括保存します。**キャンセル** は名前と全ルールを最後の保存時点へ戻します。行を右クリックすると、その直下への新規追加・複製や、その行の削除ができます。一覧の空白を右クリックすると末尾に追加できます。**記録開始** のあとにJPEGコメント検索タブからArchive化を承認すると、その条件と保存先ラベルを記録します。二つの実行ボタンの下で、`Archive/default` の画像も対象に加えるか選べます。この指定は「このCheckpointで実行」と「全てのCheckpointで実行」の両方に適用されます。実行ボタンを押すと、画像を移動する前に確認画面を表示します。
  保存先ラベルが空欄のとき、JPEGコメント条件の1行目でEnterを押すと、その条件からフォルダー名に使えるラベルを補います。**コメント条件なし** をオンにしたときは、空欄に `default` を補います。
  ルール行のチェックボックス以外をドラッグすると、ルールを並べ替えられます。
  ルール一覧との仕切りをドラッグすると、JPEGコメント条件欄も編集エリアに合わせて伸縮します。振り分けルールの条件は1行に1件で、固定の件数上限はありません。
- **ルールセット** タブでは、セット名の下に保存先ラベルがルール順に並びます。マウスを置くとラベル全体を確認できます。行をクリックすると、そのセットを選択します。**振り分け設定** が反対側にあれば開き、同じ側なら一覧を表示したままにします。**編集** からは配置にかかわらず **振り分け設定** を開けます。右クリックで改名・複製・削除ができ、現在のプロジェクトでの手動実行や自動Archiveへの割り当てもできます。右クリックで手動実行する場合も、**振り分け設定** の **defaultの画像も対象にする** が適用されます。
- **プロジェクト設定 → アーカイブ設定** で、自動Archiveに使うルールセットと対象範囲、未一致のOutput画像の扱いを設定します。自動Archiveをオンにすると、起動時に開くプロジェクトにその設定を適用します。既定の対象はOutputで、チェックを付けると既存の `Archive/default` も対象になります。未一致のOutput画像は既定で `default` に移動し、未一致の `Archive/default` 画像はその場に残ります。共有セットを編集すると次回の実行から反映されます。削除すると、そのセットを指定したプロジェクトの指定が外れ、自動Archiveがオフになります。
- **所属未確定** の一覧から **一致画像をArchive化（所属未確定）** を使うと、絞り込みに一致する前日以前の適格なOutput画像を、保存先ラベル内の `_Unclassified` へ移動できます。確認画面に対象件数とOutputのパスが表示されます。移動後も **所属未確定** のArchive側に表示され、プロジェクト設定の **Archiveを戻す** で元のOutputへ戻せます。プロジェクト全体のArchive化や自動Archiveでは所属未確定画像を移動しません。
- 左下の **所属未確定** を右クリックすると、現在のプロジェクトの所属未確定全体に対して **アーカイブ化** と **アーカイブ化解除** を実行できます。どちらも件数とOutput参照ルートを確認してから実行します。解除はラベルの所属未確定フォルダーにある画像を相対パスに従ってOutputへ戻し、起動時の自動Archiveをオフにします。
- JPEGコメントの絞り込みを適用していない場合も、同じペインの **Archive化** ボタンを使えます。確認画面には、選んだ範囲のArchive対象画像が全件移動する旨を表示します。
- JPEGコメントペインからArchive化すると、画面下部に走査、対象確認、移動前の再走査、画像の移動、空フォルダーと画像キャッシュの整理を工程ごとに表示します。対象確認中はキャンセルできます。移動中は候補の処理済み件数と実際に移動した枚数を表示し、コピーが必要で確認を待っている場合はその旨を表示します。
- **表示画像** タブのArchiveラベルを右クリックすると、**defaultに戻す** と **Outputに戻す** を選べます。`default` には **Outputに戻す** だけが表示されます。前者は自動Archive設定を保持し、後者は自動Archiveをオフにして画像をOutputへ戻します。ラベルとCheckpoint以下の階層を保って移し、管理フォルダーに手作業で置いた画像も対象にします。
- アーカイブ化解除では、対象フォルダーの走査、画像の移動、空フォルダーと画像キャッシュの整理を進捗欄に表示します。画像ごとの移動記録は廃止し、通常起動時に従来の移動記録を削除します。
- 0.1.2以前のArchiveを移行する場合は、旧版の **Archiveを戻す** でOutputへ戻してから移行してください。0.1.3以降の解除はラベル付きArchiveを対象にします。
- Archive化や解除で空になった移動元フォルダーは自動で削除します。参照ルートと、他のファイルが残るフォルダーは保持します。
- 評価の変更、評価の取り込み、Checkpoint廃棄を使う場合は、ComfyUI Managerで **Checkpoint Handpicker Suite**（`checkpoint-handpicker-suite`）の **0.3.4** を導入し、ComfyUIを再起動してください。Studioのプロジェクト設定で検出された評価JSONを選びます。Suite側で変更した評価をStudioに反映するには、メイン画面の **更新** を押します。 [Comfy RegistryのHandpickerSuite](https://registry.comfy.org/nodes/checkpoint-handpicker-suite)
- Checkpointを目的の評価の見出しや一覧へドラッグするか、一覧の右クリックから評価を変更できます。折りたたんだ評価も見出しで受け付けます。廃棄は `delete` 評価を付けてから右クリックで実行します。対象の画像生成を停止してから実行すると、画像をArchiveへ退避し、Checkpoint本体をごみ箱へ送ります。
- Checkpointの廃棄が途中で止まった場合は、上段の **更新** を右クリックして **廃棄後処理を再開** を選びます。現在のプロジェクトに残っている未完了の記録を処理します。
- Suiteの連携対応版へ切り替える際は、旧版のSuiteと古い削除スクリプトを終了し、連携対応版が出力するスクリプトを使ってください。

## アプリの更新

**0.1.2以前から0.1.3以降へ更新する前に**、Archiveに画像がある場合は、旧版の全プロジェクトで **アーカイブ設定** の **Archiveを戻す** を実行してください。自動更新の確認画面はいったんキャンセルし、復元が完了してから更新してください。

0.1.3〜0.1.5のラベル付きArchiveは、0.1.6で該当プロジェクトを開いたときに移行します。たとえば `jpeg_archive` を同じ階層の `$jpeg_archive` に退避し、対象のプロジェクトID・ルートID以下の内容を、新しい `jpeg_archive` の直下に移します。ラベル、Checkpoint、画像の相対パスは引き継がれます。`$jpeg_archive` に残ったデータはエクスプローラーで確認できます。

既に同名の退避先がある場合は、それを別の場所に移してからプロジェクトを開き直してください。複数の登録が旧Archiveを共有している場合は、参照ルートごとに専用の保存先を指定してください。元の場所を継続して使うルートが移行した後、ほかのルートの画像は `$` 付きのフォルダに残ります。該当するプロジェクトID・ルートID配下の内容を、そのルートの専用Archiveへ移せます。

0.1.4の振り分けルールと自動Archive設定は、0.1.5の通常起動時に `data/archive-rule-sets.json` へ移行します。元のルールファイルと自動Archive設定は旧版へ戻す場合に使えるよう保持します。0.1.5でのルールや自動Archive設定の変更は、新形式に保存します。

署名付きの配布版は起動時にGitHub Releasesを確認します。手動で確認する場合は **アプリの設定 → アプリの更新を確認** を選んでください。起動時の確認も同じ画面で切り替えられます。承認後、画像や評価の処理が終わるまで待ち、新版が正常に起動することを確認します。

展開先の `HandpickerStudio.exe` を起動してください。本体は `app/versions`、設定は `data`、既定の画像キャッシュは展開先直下の `cache` に保存します。従来版の展開先で起動窓口を置き換える場合は旧版を終了し、旧版のZIPと設定を別の場所に控えてから展開してください。

起動窓口の差し替えが中断され、展開先のEXEを起動できない場合は、Studioのプロセスを終了してから `app/update/previous-launcher.exe` または更新作業フォルダー内の `launcher-backup.exe` のうち、最後に正常に使えた版の控えを展開先直下に `HandpickerStudio.exe` として復元してください。手元に控えがなければ、公式配布ZIPの起動窓口と本体を利用できます。復旧の際も `data` と `cache` は保存先に残してください。

## 評価を別のPCへ移す

プロジェクト設定の **評価の移行** タブから、そのプロジェクトの評価を `Anima_20261125_153000.json` のようなファイル名で書き出せます。移行先のStudioでは対象プロジェクトを選び、同じタブのインポートからファイルを開きます。ファイル名とバイト数が一意に一致するCheckpointに適用し、既存評価を変更する場合は件数を確認します。Suiteでは **Checkpoint Tag Export / Import** の **Import File…** で同じJSONのファイル名を指定します。

**エクスポートに廃棄したCheckpointの履歴を含める** を選ぶと、Studioで廃棄したCheckpointを `delete` 評価として引き継げます。チェックを外した場合は、現在あるCheckpointの評価だけを書き出します。Studio同士の取り込みでは、JSONに含まれる履歴を既存の履歴に追加します。

## 配布ZIPのビルド

アプリアイコンを組み込む場合は、ビルド前に `HandpickerStudio/HandpickerStudio/Assets/HandpickerStudio.ico` にICOファイルを置きます。

.NET 10 SDKを導入したWindows環境で、リポジトリのルートからPowerShellで実行します。

```powershell
.\build.ps1
```

`artifacts/HandpickerStudio-<version>-win-x64.zip` が生成されます。ビルドは実行ごとの作業フォルダで行い、検証済みのZIPを成果物ディレクトリに配置します。

正式配布では `Release` モードで署名付きZIP・`update-manifest.json`・`update-signatures.json` を生成し、同じGitHub Releaseに添付します。更新試験には `Test` モードを使います。 [自動アップデート詳細設計](https://github.com/ruminar/HandpickerStudio/blob/develop/spec/HandpickerStudio_AutoUpdate.md#3-ビルドと署名鍵)

## Quick start

HandpickerStudio organizes ComfyUI images by checkpoint. Install the **.NET 10 Windows Desktop Runtime (x64)** on Windows 11 x64, extract the portable ZIP to a writable folder, and run `HandpickerStudio.exe` from the top level. [Releases](https://github.com/ruminar/HandpickerStudio/releases) · [.NET 10 download](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

1. In **App settings → Display language**, choose **English** and restart the app.
2. Select **Add** to register your ComfyUI folder. Under **Reference roots**, add the image Output folder and check where Archive images will be stored.
3. Select a checkpoint to browse its images. Double-click an image to open the viewer. Use **Unassigned** for images that could not be matched. Open **Image filters** to search JPEG comments, combine Output and Archive labels, or restore a label from its context menu.

Use a dedicated Archive folder for each reference root. In 0.1.6, opening a project migrates its labeled archives from 0.1.3–0.1.5. Studio renames the old folder with a `$` prefix and moves the matching root's labels into the configured Archive folder. The `$` folder keeps anything left behind. A shared archive or an existing backup folder pauses the migration.

For rating edits, imports, and checkpoint retirement, install **Checkpoint Handpicker Suite 0.3.4** from ComfyUI Manager and restart ComfyUI. In the Studio project settings, select the detected ratings JSON. [Comfy Registry](https://registry.comfy.org/nodes/checkpoint-handpicker-suite)

## 快速入门

HandpickerStudio 可以按 Checkpoint 浏览和整理 ComfyUI 图像。在 Windows 11 x64 上安装 **.NET 10 Windows Desktop Runtime（x64）**，将便携版 ZIP 解压到可写入的文件夹，然后运行解压目录顶层的 `HandpickerStudio.exe`。 [下载发行版](https://github.com/ruminar/HandpickerStudio/releases) · [.NET 10 下载](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

1. 在 **应用设置 → 显示语言** 中选择 **简体中文**，然后重新启动应用。
2. 点击 **添加** 来注册 ComfyUI 文件夹。在 **引用根目录** 中添加图像的 Output 文件夹，并检查归档图像的保存位置。
3. 选择 Checkpoint 来浏览图像。双击图像可打开查看器。无法匹配的图像可在 **未归属** 中查看。打开 **图像筛选** 可搜索 JPEG 注释、组合显示 Output 和 Archive 标签，或通过标签的右键菜单还原归档。

请为每个引用根目录设置专用的 Archive 文件夹。在 0.1.6 中，打开项目时会迁移 0.1.3 至 0.1.5 的标签归档。Studio 会为旧文件夹添加 `$` 前缀，并将对应根目录的标签移至设置的 Archive 文件夹。其他内容保留在带 `$` 前缀的文件夹中。如果旧归档被共享或备份文件夹已存在，迁移将暂停。

如需修改或导入评分、淘汰 Checkpoint，请从 ComfyUI Manager 安装 **Checkpoint Handpicker Suite 0.3.4** 并重新启动 ComfyUI。然后在 Studio 的项目设置中选择检测到的评分 JSON。 [Comfy Registry](https://registry.comfy.org/nodes/checkpoint-handpicker-suite)
