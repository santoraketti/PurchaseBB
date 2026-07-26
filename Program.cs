using PurchaseBB;

// ───────────────────────────────────────────────────────────────────
// PurchaseBB - しまむらオンラインストア カート自動投入ツール(個人利用)
//
// 使い方:
//   PurchaseBB watch       再販監視。終了時刻まで巡回し、在庫が出た商品を即カート投入
//   PurchaseBB run         時刻発火。発売時刻ちょうどにカート投入(発売の少し前に起動)
//   PurchaseBB setup       事前ログイン(手動ログインしてプロファイル保存)
//   PurchaseBB check       ログイン維持を確認
//   PurchaseBB test        今すぐ動作確認(発売時刻を数十秒後に上書きして通しで試す)
//   PurchaseBB install     初回のみ。Playwright driver準備(msedge利用なら通常不要)
//
//   任意の設定は --Key value で上書き可:
//     PurchaseBB watch --until "2026-07-08 15:00:00"
//     PurchaseBB run --ProductUrl https://www.shop-shimamura.com/item/XXXX/ --at "2026-07-08 12:00:00"
//
//   ※ ログインの自動化(資格情報の保存/フォーム自動入力)は廃止。ログインはブラウザで手動で行う。
// ───────────────────────────────────────────────────────────────────

Console.OutputEncoding = System.Text.Encoding.UTF8;

// 自動DLするChromiumはexeフォルダ配下(pw-browsers)に置く。
// これでフォルダごと持ち運んでも再ダウンロード不要になり自己完結性が高まる。
// (Channel=msedge/chrome利用時は使われないので無害)
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH")))
    Environment.SetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH",
        System.IO.Path.Combine(AppContext.BaseDirectory, "pw-browsers"));

var mode = args.Length > 0 && !args[0].StartsWith("--") ? args[0].ToLowerInvariant() : "help";
var rest = args.Length > 0 && !args[0].StartsWith("--") ? args[1..] : args;

// 引数なしでダブルクリック起動された場合はメニューを表示(即終了して見えないのを防ぐ)
if (mode == "help" && args.Length == 0 && !Console.IsInputRedirected)
    mode = ShowMenu();

try
{
    switch (mode)
    {
        case "install":
            return RunPlaywrightInstall(rest);

        case "setup":
        {
            var cfg = AppConfig.Load(rest);
            await using var bot = new ShimamuraBot(cfg);
            await bot.LaunchAsync();
            await bot.SetupLoginAsync();
            Hold("Enter で終了します...");
            return 0;
        }

        case "check":
        {
            var cfg = AppConfig.Load(rest);
            await using var bot = new ShimamuraBot(cfg);
            await bot.LaunchAsync();
            var ok = await bot.CheckLoginAsync();
            Hold("Enter で終了します...");
            return ok ? 0 : 1;
        }

        case "run":
        {
            var cfg = AppConfig.Load(rest);
            PrintRunBanner(cfg);
            return await RunAsync(cfg);
        }

        case "watch":
        {
            var cfg = AppConfig.Load(rest);
            PrintWatchBanner(cfg);
            var time = new TimeSync();
            await time.SyncAsync(cfg.NtpServer, cfg.UseServerTimeCheck, "https://www.shop-shimamura.com/");
            await using var bot = new ShimamuraBot(cfg);
            await bot.LaunchAsync();
            var ok = await bot.WatchAsync(time);
            Console.WriteLine();
            Hold(ok
                ? "監視終了(カート投入あり)。決済を完了したら Enter で終了してください..."
                : "監視終了(投入なし)。Enter で終了してください...");
            return ok ? 0 : 1;
        }

        case "find":
        {
            var cfg = AppConfig.Load(rest);
            await using var bot = new ShimamuraBot(cfg);
            await bot.LaunchAsync();
            await bot.FindCandidatesAsync();
            Hold("Enter で終了します...");
            return 0;
        }

        case "smoke":
        {
            // 非対話の自己診断: 時刻同期→ブラウザ起動→サイト到達(Akamai/Queue-it通過)→
            // ログイン/カートボタン状態を報告して終了。Enter待ちしない。
            var cfg = AppConfig.Load(rest);
            var time = new TimeSync();
            await time.SyncAsync(cfg.NtpServer, cfg.UseServerTimeCheck, "https://www.shop-shimamura.com/");
            await using var bot = new ShimamuraBot(cfg);
            await bot.LaunchAsync();
            await bot.SmokeCheckAsync();
            return 0;
        }

        case "test":
        {
            // 発売時刻を「30秒後」に上書きして通しで動作確認
            var soon = DateTime.Now.AddSeconds(30);
            var testArgs = rest.Concat(new[]
            {
                "--at", soon.ToString("yyyy-MM-dd HH:mm:ss"),
                "--PreOpenLeadSeconds", "20",
                "--FinalReloadSeconds", "10",
            }).ToArray();
            var cfg = AppConfig.Load(testArgs);
            Console.WriteLine("=== テスト実行(発売時刻を30秒後に設定) ===");
            PrintRunBanner(cfg);
            return await RunAsync(cfg);
        }

        case "exit":
            return 0;

        default:
            PrintHelp();
            return 0;
    }
}
catch (Exception ex)
{
    Console.WriteLine();
    Console.WriteLine($"❌ エラー: {ex.Message}");
    Console.WriteLine(ex.StackTrace);
    return 1;
}

// ───────────────────────── ローカル関数 ─────────────────────────

static async Task<int> RunAsync(AppConfig cfg)
{
    var time = new TimeSync();
    await time.SyncAsync(cfg.NtpServer, cfg.UseServerTimeCheck, "https://www.shop-shimamura.com/");

    await using var bot = new ShimamuraBot(cfg);
    await bot.LaunchAsync();

    var success = await bot.RunAsync(time);

    Console.WriteLine();
    Hold(success
        ? "処理完了。ウィンドウは開いたままにしています。決済を完了したら Enter で終了してください..."
        : "未購入のまま終了待機。ウィンドウはそのままです。手動操作後、Enter で終了してください...");
    return success ? 0 : 1;
}

// ダブルクリック起動時の簡易メニュー。選んだモード名を返す。
static string ShowMenu()
{
    Console.WriteLine("==================================================");
    Console.WriteLine(" PurchaseBB  しまむら カート自動投入ツール");
    Console.WriteLine("==================================================");
    Console.WriteLine(" 1) watch  再販監視(終了時刻まで巡回・在庫が出たら即投入)");
    Console.WriteLine(" 2) run    時刻発火(発売時刻までブラウザ常駐)");
    Console.WriteLine(" 3) setup  手動ログインしてプロファイル保存");
    Console.WriteLine(" 4) check  ログイン状態を確認");
    Console.WriteLine(" 5) find   商品候補の一覧を表示");
    Console.WriteLine(" 6) test   30秒後発売として通し動作確認");
    Console.WriteLine(" 0) 終了");
    Console.Write("番号を入力して Enter: ");
    var c = (Console.ReadLine() ?? "").Trim();
    return c switch
    {
        "1" => "watch",
        "2" => "run",
        "3" => "setup",
        "4" => "check",
        "5" => "find",
        "6" => "test",
        "0" or "" => "exit",
        _ => "help",
    };
}

// 非対話(stdinリダイレクト)時は入力待ちでハングしないようスキップする。
static void Hold(string message)
{
    Console.WriteLine(message);
    if (Console.IsInputRedirected)
    {
        Console.WriteLine("(非対話モードのため入力待ちをスキップします)");
        return;
    }
    Console.ReadLine();
}

static int RunPlaywrightInstall(string[] args)
{
    Console.WriteLine("Playwright のブラウザ/ドライバを準備します...");
    // msedge/chrome チャンネル利用時はブラウザDL不要。既定はChromiumもDLしておく。
    var installArgs = args.Contains("--with-deps")
        ? new[] { "install", "--with-deps", "chromium" }
        : new[] { "install", "chromium" };
    var exit = Microsoft.Playwright.Program.Main(installArgs);
    Console.WriteLine(exit == 0 ? "完了。" : $"playwright install がコード {exit} で終了。");
    Console.WriteLine("※ msedge/chrome チャンネルを使う場合、Chromium のDLは無くても動作します。");
    return exit;
}

static void PrintRunBanner(AppConfig cfg)
{
    var products = cfg.EffectiveProducts;
    Console.WriteLine("──────────────────────────────────────────────");
    if (products.Count == 0)
    {
        Console.WriteLine(" 対象商品 : (未設定→一覧から探索)");
    }
    else
    {
        Console.WriteLine($" 対象商品 : {products.Count}件(優先順・全タブ同時発火)");
        for (int i = 0; i < products.Count; i++)
            Console.WriteLine($"   {i + 1}. [{products[i].Label}] x{products[i].Quantity}");
    }
    Console.WriteLine($" 発売時刻 : {cfg.DescribeTarget()}");
    Console.WriteLine($" ブラウザ : {cfg.BrowserChannel} (Headless={cfg.Headless})");
    Console.WriteLine($" ﾌﾟﾛﾌｧｲﾙ  : {cfg.ResolvedUserDataDir}");
    Console.WriteLine($" 事前開始 : 発売{cfg.PreOpenLeadSeconds}秒前 / 最終ﾘﾛｰﾄﾞ {cfg.FinalReloadSeconds}秒前");
    Console.WriteLine($" ﾘﾄﾗｲ     : {cfg.RetryIntervalMs}ms間隔 / 最大{cfg.MaxAttempts}回 / 微調整{cfg.FireOffsetMs:+0;-0}ms");
    Console.WriteLine("──────────────────────────────────────────────");
}

static void PrintWatchBanner(AppConfig cfg)
{
    var items = cfg.EffectiveWatchItems;
    Console.WriteLine("──────────────────────────────────────────────");
    Console.WriteLine($" モード   : 再販監視(在庫が出た商品を即カート投入)");
    Console.WriteLine($" 監視対象 : {items.Count}件");
    for (int i = 0; i < items.Count; i++)
    {
        var t = items[i];
        var how = string.IsNullOrWhiteSpace(t.Url) ? $"一覧から自動検索: '{t.Keyword}'" : t.Url;
        Console.WriteLine($"   {i + 1}. [{t.Label}] x{t.Quantity}  {how}");
    }
    Console.WriteLine($" 監視終了 : {cfg.DescribeWatchUntil()}");
    if (cfg.WatchBurstUtc is DateTime burst)
        Console.WriteLine($" 再販発火 : {burst + TimeSpan.FromHours(9):yyyy-MM-dd HH:mm:ss} JST(時刻ちょうどに全商品同時投入)");
    Console.WriteLine($" 巡回間隔 : 1商品あたり約{cfg.WatchIntervalSeconds}秒(読み込み最小間隔{cfg.WatchMinGapMs}ms・ジッター・エラー時減速)");
    Console.WriteLine($" ブラウザ : {cfg.BrowserChannel} (Headless={cfg.Headless})");
    Console.WriteLine($" ﾌﾟﾛﾌｧｲﾙ  : {cfg.ResolvedUserDataDir}");
    Console.WriteLine(" ログイン : 手動(未ログインなら開いたブラウザでログイン→自動検出)");
    Console.WriteLine("──────────────────────────────────────────────");
}

static void PrintHelp()
{
    Console.WriteLine(@"PurchaseBB - しまむらオンラインストア カート自動投入(個人利用)

使い方:
  PurchaseBB watch       再販監視。終了時刻まで巡回し、在庫が出た商品を即カート投入
  PurchaseBB run         時刻発火。発売時刻にカート投入(発売の5〜10分前に起動)
  PurchaseBB setup       事前ログイン(手動。ブラウザでログイン)
  PurchaseBB check       ログインが維持できているか確認
  PurchaseBB find        一覧ページから商品候補を列挙
  PurchaseBB test        今すぐ通し動作確認(発売時刻を30秒後に設定)
  PurchaseBB install     初回準備(msedge利用なら基本不要)

設定は appsettings.json、または --Key value で上書き:
  PurchaseBB watch --until ""2026-07-08 15:00:00"" --interval 15
  PurchaseBB run --ProductUrl https://www.shop-shimamura.com/item/XXXX/ --at ""2026-07-08 12:00:00"" --Quantity 1

再販監視の手順:
  1) appsettings.json の WatchItems と WatchUntilJst を設定
  2) PurchaseBB watch を起動(未ログインならブラウザでログイン→自動検出で監視開始)
  3) 在庫が出た商品は自動でカートへ。ビープ音が鳴ったら決済へ(在庫確保は約60分)

※ ログインの自動化(資格情報の保存)は廃止しました。ログインは常にブラウザで手動です。");
}
