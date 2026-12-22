# 設計資料

Agent Limit Checker は、Claude Code と Codex の利用状況を取得する Windows のトレイ常駐アプリです。
UI と Windows 連携を WPF アプリに置き、プロバイダ、設定、通知、更新の処理を Core プロジェクトに分けています。

## Claude の利用状況

Claude の利用状況は `GET https://api.anthropic.com/api/oauth/usage` から取得します。
リクエストには Bearer token と `anthropic-beta: oauth-2025-04-20` を付け、HTTP リダイレクトは追いません。
資格情報は `CLAUDE_CONFIG_DIR` があればそのフォルダーの `.credentials.json`、なければユーザーの `.claude/.credentials.json` から読みます。

`expiresAt` が現在時刻に達した場合だけ refresh token を使って OAuth を更新します。
期限前に更新すると、CLI が保持する回転済み refresh token を無効にするおそれがあるため、前倒しでは更新しません。
HTTP 401 を受けた場合は資格情報ファイルを読み直し、CLI が更新した access token があればその値で一度再試行します。
ファイルへ更新を書き戻す直前にも読み直し、別プロセスが先に access token を更新していた場合はファイルを上書きしません。
更新時は既存 JSON の未知の値を保ち、一時ファイルから置き換えます。

OAuth の token endpoint と client ID は CLI と同じ既定値を使い、`CLAUDE_OAUTH_TOKEN_ENDPOINT` と `CLAUDE_OAUTH_CLIENT_ID` で上書きできます。
refresh token の期限切れや OAuth endpoint の拒否は再ログインを求めます。
通信障害や HTTP 429、5xx は再ログインの要求に変換しません。

5 時間枠は `five_hour`、週次枠は `seven_day` から読みます。
`utilization` があれば `resets_at` が `null` でも利用枠を保持し、画面ではウィンドウ未開始として表示します。
週次スコープ情報は `limits` の weekly-scoped 項目から読み、該当項目が無い場合は `seven_day_sonnet` を使います。
`spend.balance` の `amount_minor` と `exponent` から金額を計算し、正の残高だけを通貨付きで表示します。
`iguana_necktie` に有効な上限と使用額または残額があれば、クラウドセッション用クレジットとして表示します。

## Codex の利用状況

Codex の各ホームでは `codex app-server` を起動し、標準入出力の JSON-RPC で通信します。
起動後に `initialize` を要求し、`initialized` 通知を送り、`account/rateLimits/read` で利用状況を取得します。

ホーム探索ではユーザーのホーム直下にある `.codex` で始まるディレクトリと `CODEX_HOME` を候補にします。
`auth.json` または `config.toml` がある候補だけを残し、正規化した絶対パスで重複を除きます。
既定ホームは `CODEX_HOME`、未設定なら `~/.codex` です。
ホームごとに app-server を 1 つ持ち、子プロセスの `CODEX_HOME` をそのホームに固定します。

Codex の実行ファイルが npm の `.ps1` shim の場合は、shim 経由で標準入力を渡すと app-server の初期化が停止するため、`node` と `node_modules/@openai/codex/bin/codex.js` を直接起動します。
`.cmd` と `.bat` は `cmd.exe` 経由で起動します。
app-server の子プロセスは Windows Job Object に割り当て、所有プロセスの終了時に一緒に終了させます。
プロセスを一時停止状態で Job Object に割り当ててから実行するため、その前に生成した子プロセスが後始末から漏れません。

5 時間枠と週次枠は `windowDurationMins` の 300 と 10080 に対応します。
`usedPercent` は 100 で割り、`resetsAt` は Unix epoch 秒からミリ秒へ変換します。
利用可能クレジットは `rateLimits` を優先し、無い場合は limit ID 順にプロファイルを調べます。
Codex の残高は通貨額ではなくクレジット数として扱い、`unlimited` は残高と区別します。
リセット権は `rateLimitResetCredits.availableCount` と利用可能な項目の最短 `expiresAt` から表示します。

## Grok Build の利用状況

Grok Build の利用状況は、取得のたびに `grok agent stdio` を起動し、標準入出力の改行区切りの JSON-RPC(ACP)で問い合わせます。
`initialize`(`protocolVersion: 1`)の応答を受けてから `_x.ai/billing`(パラメーターは空のオブジェクト)を要求し、応答を受けたら標準入力を閉じます。
セッションは作りません。
agent からの要求には method not found を返し、通知は読み捨てます。
`_x.ai/billing` は Grok Build の公開文書に無い内部のメソッドのため、応答を解釈できない場合はエラーとして表示します。
解釈できないとするのは、必須の `config`(オブジェクト)と `config.creditUsagePercent`(数値)が無いか型が違う場合に限ります。
ただし `creditUsagePercent` が無いか null で、`currentPeriod`(オブジェクト)がある場合は、使用率 0% として扱います。
Grok Build のサーバーの応答は proto3 の JSON で値が 0 の項目を省き、CLI も無い項目を書き出さないため、枠がリセットされてから使うまでの間は `creditUsagePercent` が届きません。
型の違う `currentPeriod` は、この判定でも無いものとして扱います。
`subscription_tier`、`currentPeriod`、`currentPeriod.type`、`currentPeriod.end`、`prepaidBalance`、`prepaidBalance.val` は、型が違えば項目なしとして扱い、エラーにしません。
`currentPeriod.end` が日時として解釈できない文字列の場合も、リセット時刻なしとして扱います。

実行ファイルは `GROK_PATH`、PATH の `grok.exe`、`%USERPROFILE%\.grok\bin\grok.exe`、WinGet の `%LOCALAPPDATA%\Microsoft\WinGet\Links\grok.exe` の順に探します。
ホームはユーザーのホーム直下にある `.grok` で始まるディレクトリと `GROK_HOME` を候補にし、`auth.json` がある候補だけを残します。
正規化した絶対パスで重複を除き、アカウントの識別子は `grok:` に正規化した絶対パスを続けたものです(同じディレクトリ名で場所の違うホームは別の識別子になります。表示名と非表示の設定は、ディレクトリ名で扱います)。
既定ホームは `GROK_HOME`、未設定なら `~/.grok` です。
Grok Build のホームが 1 つも見つからない場合は、Grok Build の行を表示しません。
子プロセスの `GROK_HOME` と作業フォルダーはそのホームに固定し、利用者のプロジェクトのフォルダーを読ませません。
子プロセスは Codex と同じく Windows Job Object に割り当てます。

Grok Build の access token は 6 時間で失効し、refresh token は使うたびに置き換わります。
このアプリは token を更新せず、`auth.json` の `expires_at` だけを読みます。
起動時に最も新しい `expires_at` が期限切れなら、agent が更新を `auth.json` に書くのを最大 15 秒待ってから `_x.ai/billing` を要求します。
`_x.ai/billing` が上流のエラー(JSON-RPC の -32603)を返した場合は、`auth.json` の書き換えを最大 10 秒待ち、同じプロセスで 1 回だけ再試行します。
更新の途中で終了させると新しい token を失うため、標準入力を閉じた後は 10 秒待ち、それでも終わらない場合だけ強制終了します。
-32000(認証が無い)を受けた場合は再試行せず、`grok login` を促します。
`expires_at` が無いエントリは、期限切れとして扱いません。`expires_at` を持つエントリが 1 つも無い場合も、期限切れとして扱いません。
待つあいだの `auth.json` の確認は、ファイルを開かずに更新時刻だけを見ます。agent が一時ファイルから置き換える rename を妨げないためです。更新時刻を読めない間は変化なしとして待ちを続け、読めなかった状態から読める状態になれば変化とみなします。起動前に `expires_at` を読む 1 回だけは、削除と書き込みを許す共有モードで中身を読みます。
`initialize` は 30 秒、`_x.ai/billing` は 1 回あたり 20 秒で打ち切ります。
同じホームの取得が重なった場合は、新しく起動せずに進行中の取得の結果を共有します。

5 時間枠はありません。
`config.creditUsagePercent` を 100 で割って使用率とし、`config.currentPeriod.end` をリセット時刻とします。
`config.currentPeriod.type` が `USAGE_PERIOD_TYPE_MONTHLY` の場合は月次枠、それ以外の場合は週次枠として扱います。
プラン名は応答の最上位の `subscription_tier` から読みます。
`config.prepaidBalance.val` は負のセント値で返るため、絶対値を 100 で割った米ドルを、正の場合だけ残高として表示します。

## 取得周期とトレイ

起動後に利用状況を取得し、設定した周期で再取得します。
既定の周期は 5 分で、30 秒、1 分、2 分、5 分、10 分から選べます。
Claude と Codex の取得は UI スレッド外で非同期に行い、画面とトレイの更新は WPF の Dispatcher に渡します。
取得中に再度更新を要求した場合は、進行中の取得を待ち、新しい取得を重ねて開始しません。
Grok Build の取得は Claude と Codex の取得と並行して始めますが、期限切れの token の更新待ちで 15 秒以上かかることがあるため、Claude と Codex がそろった時点でそれらの結果を先に反映し、Grok Build の結果は取得が終わってから改めて反映します。
更新の完了は Grok Build の取得の完了までを含みます。そのため、取得が終わるまでの間に起きる周期の再取得、「今すぐ更新」、Claude と Codex の表示切り替えによる再取得も、Grok Build の完了を待ちます。

トレイアイコンは利用率を円形のメーターで示し、Codex の複数アカウントでは 5 時間枠の使用率が最も高いアカウントを選びます。
ツールチップとメニューにはサービスの利用率とエラー状態を表示します。
Grok Build は 5 時間枠が無いため、アイコンの円には含めず、ツールチップとメニューにだけ Codex の後ろに行を出します。
使用率は週次枠、無ければ月次枠のものを使い、メニューの見出しは「Grok Build 週:」または「Grok Build 月:」です。
取得に失敗した結果(データが無い場合を含む)の見出しは枠を特定できないため、「週」「月」を付けず「Grok Build:」の形にします。
Grok Build の表示名は、ホームが `.grok` なら「Grok Build」、それ以外は先頭の `.` を除いたホーム名を括弧で添えます。
メニューに `grok login` の項目はありません。
Claude の認証エラーが続く場合は、ポップオーバー表示時にログインを促します。

## ポップオーバー

ポップオーバーの幅は 360 WPF 論理単位で、高さは内容に合わせます。
最大高さは 900 論理単位で、画面の作業領域に合わせて制限します。
トレイアイコンの中央に合わせて配置し、上側に収まらない場合は下側へ移し、最後に作業領域内へ収めます。
ディスプレイごとの物理ピクセルと論理単位を DPI で換算し、DPI が変わったときは位置を計算し直します。

アプリケーションマニフェストは Per-Monitor V2 を宣言し、ポップオーバーは `Ideal` の文字整形と ClearType を使います。
レイアウトの端数を丸めて、150% の表示倍率でも文字やメーターがずれにくくします。
通常の文字には `Segoe UI`、`Yu Gothic UI`、`Meiryo` を使います。
アイコンボタンの `⚙` は既定のフォント代替で大きな Emoji に変わるため、`Segoe UI Symbol` を個別に指定します。

Grok Build のアカウントは Codex の後ろにカードで表示します。
週次枠は Codex と同じ週次のメーターとペースを、月次枠は「月間」のメーターをペースなしで表示し、残高があれば「クレジット残高」に出します。
ログインはターミナルの `grok login` で行うため、カードにログインのボタンはなく、ログイン切れはエラーの案内で伝えます。

## 設定

設定ファイルは `%APPDATA%\agent-limit-checker\settings.json` です。
3.x と同じ JSON を読み、未知のプロパティを保持して部分更新します。
ntfy と Codex 表示名も部分更新し、ほかの保存済みキーを消しません。
設定の「表示するアカウント」で、Claude Code と探索で見つかった Codex ホーム、Grok Build ホームの表示を切り替えられます。
Grok Build のホームが 1 つも見つからない場合は、この一覧にも Grok Build の行を出しません。
設定パネルは、claude-codex-bridge がユーザーホームの `.claude/gpt-agents/` に置く `impl-hard`、`impl-standard`、`impl-light`、`codex-subagent`、`codex-review` の定義から `codex_home`、`codex_enabled`、`codex_model` を読み、該当する Codex ホームの行に用途を補足します。
そのホームを使う用途の定義がすべて `codex_enabled: false` または `codex_model` 未設定の場合は「(定義で無効)」を付けます。
この補足は判断材料として表示し、アカウントの表示設定は自動で切り替えません。
`showClaude` は Claude Code を表示するかを示し、既定値は `true` です。
`hiddenCodexAccounts` には非表示にした Codex ホームのディレクトリ名を保存し、新たに見つかったホームは既定で表示します。
非表示のホームが見つからなくなった場合も、設定から再び表示できます。
`hiddenGrokAccounts` には非表示にした Grok Build ホームのディレクトリ名を保存し、新たに見つかったホームは既定で表示します。
非表示にしたアカウントの利用状況は取得せず、ntfy 通知の対象からも外します。
「Codex 表示名」では、表示中の Codex アカウントの名前を編集できます。
書き込みは同じフォルダーに一時ファイルを作成してから置き換えます。
ログは `%APPDATA%\agent-limit-checker\logs\agent-limit-checker.log` に記録します。

## 自動起動

自動起動は現在のユーザーの `Software\Microsoft\Windows\CurrentVersion\Run` に登録します。
Run 値の名前は `com.agent-limit-checker.app` で、値は現在の exe のパスと `--hidden` 引数です。
Windows の `StartupApproved\Run` に無効状態がある場合は、自動起動の設定表示にも反映します。
利用者が自動起動を有効にした場合は無効状態の記録を削除してから Run 値を書きます。
Release 版は設定が有効なら起動時に Run 値のパスを現在の exe へ更新し、Windows 側の無効状態は残します。
Debug 版は Run 値を変更しません。

## 自動アップデート

既定の manifest は `https://ktysne.info/agent-limit-checker/update-v2.json` で、schema 2 の `latest` に版、zip URL、SHA-256、公開日を含みます。
設定で有効なら起動時と 24 時間ごとに確認し、設定画面から手動でも確認できます。
開発用の `AGENT_LIMIT_CHECKER_UPDATE_MANIFEST_URL` は localhost の URL だけを採用します。

配布 zip の URL は HTTPS の許可先に限定します。
GitHub Release の zip は対象版に対応する正確なパスであることを確認し、ダウンロードのリダイレクトは HTTPS の `github.com` または `*.githubusercontent.com` のホストに最大 5 回まで追従します。
ダウンロードした zip は SHA-256 を照合してから検査します。
zip は相対パスを含まないファイル名だけを許し、重複名、予約デバイス名、上限を超えるエントリーを拒否し、直下に `AgentLimitChecker.exe` があることを確認します。

自動適用は、配布用の単一 exe から起動し、インストール先へ書き込める場合に限ります。
一時フォルダーからの起動や書き込み不可などで適用できない場合は配布ページを開きます。
更新作業は `%LOCALAPPDATA%\agent-limit-checker\update` に準備します。
展開した新しい exe を適用役として起動し、旧版の終了を待ってからファイルを置き換えます。
適用後は新しい exe の起動通知または 15 秒間の稼働を確認し、確認できなければ退避ファイルから元へ戻します。
成功した更新の退避ファイルと作業フォルダーは次回起動時に後始末します。

## ntfy 通知

通知先には Topic URL と任意の Access token を設定します。
送信時は Topic URL へ HTTP POST し、Access token があれば Bearer 認証を付けます。
通知対象は 5 時間枠のリセット、週次枠のリセット、Codex リセット権の期限です。
Grok Build は週次枠のリセットが対象で、月次枠は通知しません。
リセット権は最も早い期限の 5 時間前に通知し、その時点を過ぎて期限前であればすぐに通知します。
通知は設定で個別に有効化でき、同じリセットまたは期限を重複して送りません。
