# PurchaseBB — しまむらオンラインストア カート自動投入ツール

ローカル実行の .NET 8 コンソールアプリです。2つのモードがあります。

- **watch（再販監視）**: 指定した終了時刻まで商品ページを巡回し、**在庫が出た瞬間にカートへ自動投入**。URL不明の商品は型番キーワード（例: `UX-15`）で一覧ページから自動発見。
- **run（時刻発火）**: 発売時刻（例: 12:00:00 JST）ちょうどに**ミリ秒精度でカート投入**。新発売用。

Microsoft.Playwright で **実ブラウザ（Edge/Chrome）を事前ログイン済みプロファイルで駆動** します。
**ログインは常にブラウザで手動**です（資格情報の保存・自動ログイン機能は廃止しました）。

> ⚠️ 本ツールは**個人利用**（自分のアカウントで少数購入）を前提とした補助ツールです。
> shop-shimamura の利用規約は自動アクセス/解析を制限しています。転売目的や大量取得には使わないでください。カート投入までを補助し、**決済は手動**で行う設計です。

---

## なぜ Playwright（実ブラウザ）なのか

事前調査で判明したこのサイトの防御:

- **Akamai Bot Manager**: 素の HTTP リクエスト（HttpClient/WebFetch等）は 403 で弾かれる。`_abck` 等の検証CookieはブラウザのセンサーJS実行が必要。
- **Queue-it 順番待ち**（`waitroom.shop-shimamura.com`）: 混雑時は待合室に飛ばされる。JS処理が要る。
- ログインは **OAuth2/OIDC**（`auth.shop-shimamura.com`）。目視CAPTCHAは無いが挙動をAkamaiが採点。
- カート投入は **XHR** (`POST /cart/add-cart-J/`, `X-XSRF-TOKEN` ヘッダ + `goodsNo/count/...`)。CSRFトークンはページ毎。

→ これらを自前HTTPで再現するのは極めて脆く、規約的にもグレー。**ログイン済みの実ブラウザをそのまま操作する**のが唯一堅実。Selenium より Playwright（自動待機・.NET一級対応）が有利。`Channel="msedge"` で Windows11 標準の Edge を流用すれば Chromium ダウンロード不要・実指紋で最も検知されにくい。

商品ページは発売前でも 200 で開け、`カートに入れる` ボタンと数量selectが **disabled** 状態。発売時刻に有効化されるので、**事前に開いておき→時刻ちょうどにリロード→有効化されたら即クリック** する。カート投入で在庫は約60分確保されるため、**勝負はカート投入の1クリック**（決済は落ち着いて手動でOK）。

---

## 複数商品を「同時」に狙う設計

「商品ごとに別exeを3つ起動」ではなく、**1つのexe・1回のログイン・3タブ同時発火** を採用しています。理由:

- 永続プロファイル（ログイン保持フォルダ）は **1プロセスしか同時使用できない**。別exe×3だとログイン3回か、同一アカウント多重セッションで競合/検知リスク。
- 1プロファイルで商品ごとにタブを開けば、**1回のログインで全商品を並列**に狙え、同一アカウントなので **全部同じカート**に入り**支払い1回**で済む。

`appsettings.json` の `Products` 配列に並べた順が優先度です（現在: UX-20 → BX-00 → BX-50）。

> どうしても別プロセスに分けたい場合は、`--UserDataDir` と `--ProductUrl` を変えて複数起動できます（各プロファイルで個別ログインが必要）。`run-parallel.cmd` 参照。

---

## 使い方

### 0) 準備（初回のみ）
```
dotnet build -c Release
```
`Channel="msedge"` 利用時はブラウザDL不要。もし Chromium を使いたい場合のみ `PurchaseBB install`。

### 1) 商品と時刻を設定
`appsettings.json` の `Products`（URL/数量/オプション希望）と `TargetTimeJst` を設定。
候補一覧は次で確認できます:
```
dotnet run -- find
```
（`[もうすぐ販売]` が今回の発売対象。URLをProductsに設定）

### 2) ログイン（前日までに・手動）
```
dotnet run -- setup
```
開いた Edge でログイン → コンソールで Enter。プロファイルに保存されます。
`watch` / `run` 起動時に未ログインだった場合も、開いたブラウザで手動ログインすれば**自動検出して続行**します。

### 3) 当日、念のため確認
```
dotnet run -- check
```
`✅ ログイン済み` を確認。

### 4-A) 再販監視（watch）
```
dotnet run -- watch                          # appsettings.json の WatchUntilJst まで監視
dotnet run -- watch --until "15:00"          # 終了時刻だけ上書き(当日扱い)
```
`WatchItems` の商品を巡回し、カート投入可能になった商品を即投入します。投入成功後も**残りの商品の監視は継続**します（同一カートに追加されていく）。
- `Url` 指定の商品 → 商品ページを直接巡回
- `Keyword` 指定の商品（URL不明の新商品など）→ 一覧ページ(`ListUrl`)を定期チェックし、掲載され次第URLを解決してタブ追加
- 巡回頻度は既定で **1商品あたり約15秒間隔**（読み込み同士は最低2秒空け、ジッター付き、エラー連続時は自動減速）。これより攻めるとAkamaiにブロックされて**再販自体を取り逃す**ため、この既定値を推奨します。

### 4-B) 時刻発火（run。新発売用に温存）
```
dotnet run -- run
```
一度起動すれば**対象時刻までそのまま常駐**します。自動で:
NTP時刻同期 → 発売5分前に各タブで**商品URLへ直接アクセス**して開く → 発売時刻に全商品同時カート投入 → 成功でカートページを開く（ビープ音）→ **ブラウザは開いたまま**保持。あとは手動決済。

- 発売の5〜10分前起動で十分ですが、前夜から起動しっぱなしでもOK（remember-meでログイン維持。**PCがスリープしない設定**にしてください）。
- もっと早くページを開いておきたい場合は `PreOpenLeadSeconds` を増やす（例 1800=30分前）。
- 商品ページは一覧を経由せず**保存済みURLへ直接アクセス**するため、12時の混雑時もリンク探索は不要です。対象リンクは `product-links.txt` にもバックアップしています。

### その他モード
| コマンド | 説明 |
|---|---|
| `watch` | 再販監視。終了時刻まで巡回し、在庫が出た商品を即カート投入 |
| `run` | 時刻発火。発売時刻にカート投入（時刻まで常駐） |
| `find` | 一覧から商品候補とURL・状態を表示 |
| `setup` | 手動ログインしてプロファイル保存 |
| `check` | ログイン維持を確認 |
| `test` | 発売時刻を30秒後に設定して通し動作確認 |
| `smoke` | 非対話の自己診断（接続/ログイン/ボタン状態） |
| `install` | Playwright の Chromium 準備（msedge利用なら不要） |

### 設定の上書き（CLI）
```
dotnet run -- watch --until "2026-07-08 15:00:00" --interval 15
dotnet run -- run --at "2026-07-08 12:00:00" --FireOffsetMs -150 --MaxAttempts 30
dotnet run -- run --ProductUrl https://www.shop-shimamura.com/item/0363100014177/ --Quantity 1
```

---

## 時刻精度について

- 起動時に **NTP（ntp.nict.jp）** で端末時計のオフセットを算出し補正。対象サーバの `Date` ヘッダとも突き合わせ。
- 発売直前は `Stopwatch` によるスピン待ち＋`timeBeginPeriod(1)` で **数ミリ秒精度** に発火。
- 回線遅延に合わせ `FireOffsetMs`（負値で前倒し）で微調整可能。

> 実測: このPCの時計は起動時点で約 +0.2〜0.3 秒進んでいました（ツールが自動補正）。

---

## exe として配布したい場合

`PublishSingleFile` は Playwright driver 展開の相性が悪いため非推奨。**通常publish(フォルダ)** を使う。

### A. framework-dependent（小さい / 対象PCに .NET 8 が必要）
```
dotnet publish -c Release -r win-x64 --self-contained false
```
→ `PurchaseBB-dist.zip`（約33MB）

### B. self-contained（.NET同梱 / .NETインストール不要・推奨）
```
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o dist-selfcontained
```
→ `PurchaseBB-selfcontained.zip`（約64MB）。**対象PCに .NET を入れなくても動きます**。

どちらもフォルダごと置いて `PurchaseBB.exe run` で動作します。

### 必要物の自動用意について
- **.NET ランタイム**: exe起動時にダウンロードは原理的に不可（.NETが無いと.NETアプリは起動できないため）。→ **self-contained版(B)で同梱**することで「インストール不要」を実現。
- **ブラウザ**: 既定は Windows標準の **Edge を流用**（DL不要）。もし Edge/Chrome が無い環境では、起動時に **Chromium を自動ダウンロード**して続行します（`AutoInstallBrowser=true`。初回のみ、`exeフォルダ\pw-browsers` に保存されるのでフォルダごと移動しても再DL不要）。
- **Playwrightドライバ**: zipに同梱済み（DL不要）。

---

## 免責

- 購入を保証するものではありません（人気商品は数秒で完売し得ます）。Queue-it混雑時は待合室を通過するまで待機します。
- 規約・法令の範囲でご自身の責任のもと利用してください。決済確定は必ず人が行ってください。
