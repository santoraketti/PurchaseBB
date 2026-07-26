using System.Collections.Concurrent;
using Microsoft.Playwright;

namespace PurchaseBB;

/// <summary>
/// しまむらオンラインストア(shop-shimamura.com)に対する実ブラウザ自動化。
/// 生HTTPはAkamai/Queue-itに阻まれるため、msedgeチャンネル＋永続プロファイルで
/// 事前ログイン済みのセッションを再利用し、発売時刻に「カートに入れる」を押す。
///
/// 複数商品(Products)指定時は 1プロファイル(=1ログイン) で商品ごとにタブを開き、
/// 発売時刻に全タブ同時にカート投入する(同一アカウントなので全て同じカートに入る)。
/// </summary>
public sealed class ShimamuraBot : IAsyncDisposable
{
    private const string TopUrl = "https://www.shop-shimamura.com/";
    private const string CartUrl = "https://www.shop-shimamura.com/cart/";
    private const string LoginLinkText = "ログイン／新規会員登録";
    private static readonly TimeSpan JstOffset = TimeSpan.FromHours(9);

    private readonly AppConfig _cfg;
    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private IPage? _page; // setup/check/find/smoke/一覧チェック用の主ページ
    private IPage? _cartTab; // 成功時に開くカートタブ(使い回し)

    public enum AddResult { Success, NotOpenYet, SoldOut, ButtonNotFound, Error }

    public ShimamuraBot(AppConfig cfg) => _cfg = cfg;

    private IPage Page => _page ?? throw new InvalidOperationException("ブラウザ未起動");
    private IBrowserContext Context => _context ?? throw new InvalidOperationException("ブラウザ未起動");

    /// <summary>主ページ(setup/check/login系で使用)。</summary>
    public IPage MainPage => Page;

    public async Task LaunchAsync()
    {
        _playwright = await Playwright.CreateAsync();

        BrowserTypeLaunchPersistentContextOptions Options(string? channel) => new()
        {
            Channel = channel,                      // null なら Playwright管理のChromium
            Headless = _cfg.Headless,
            Locale = "ja-JP",
            TimezoneId = "Asia/Tokyo",
            ViewportSize = ViewportSize.NoViewport, // 実ウィンドウサイズを使う
            Args = new[]
            {
                "--disable-blink-features=AutomationControlled",
                "--start-maximized",
            },
        };

        // 起動戦略を順に試す: 設定チャンネル(既定msedge) → chrome → (自動DLした)Chromium
        var attempts = new List<(string desc, string? channel)>
        {
            ($"チャンネル {_cfg.BrowserChannel}", _cfg.BrowserChannel),
        };
        if (!string.Equals(_cfg.BrowserChannel, "chrome", StringComparison.OrdinalIgnoreCase))
            attempts.Add(("チャンネル chrome", "chrome"));

        Exception? lastError = null;
        foreach (var (desc, channel) in attempts)
        {
            try
            {
                _context = await _playwright.Chromium.LaunchPersistentContextAsync(_cfg.ResolvedUserDataDir, Options(channel));
                Console.WriteLine($"[起動] ブラウザ: {desc}");
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                Console.WriteLine($"[起動] {desc} で起動できず。次を試します。");
            }
        }

        // Edge/Chromeが無い等で全滅した場合、Chromiumを自動ダウンロードして再試行
        if (_context is null && _cfg.AutoInstallBrowser)
        {
            Console.WriteLine("[起動] Edge/Chromeが見つかりません。Chromium を自動ダウンロードします(初回のみ・数分)...");
            try
            {
                var code = Microsoft.Playwright.Program.Main(new[] { "install", "chromium" });
                if (code != 0) Console.WriteLine($"[起動] chromium install が戻り値 {code}。");
                _context = await _playwright.Chromium.LaunchPersistentContextAsync(_cfg.ResolvedUserDataDir, Options(null));
                Console.WriteLine("[起動] ブラウザ: 自動DLした Chromium");
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        if (_context is null)
        {
            throw new InvalidOperationException(
                "ブラウザ起動に失敗しました。別のPurchaseBBが同じプロファイルを使用中でないか確認してください。" +
                $"Edge/Chromeが無い場合は AutoInstallBrowser=true で自動DLされます。詳細: {lastError?.Message}", lastError);
        }

        _context.SetDefaultTimeout(30000);
        _page = _context.Pages.Count > 0 ? _context.Pages[0] : await _context.NewPageAsync();
    }

    // ───────────────────────── setup: 手動ログインしてプロファイルを保存 ─────────────────────────

    public async Task SetupLoginAsync()
    {
        Console.WriteLine("=== セットアップ(事前ログイン) ===");
        Console.WriteLine($"プロファイル保存先: {_cfg.ResolvedUserDataDir}");

        // まずトップへ(こちらの方が安定)。既にログイン済みならログイン操作は不要。
        await GotoAndSettleAsync(Page, TopUrl);
        await EnsureThroughQueueAsync(Page, "setup");
        if (await IsLoggedInAsync(Page))
        {
            Console.WriteLine("✅ 既にログイン済みです。追加のログインは不要です。");
        }
        else
        {
            Console.WriteLine("ブラウザ画面右上の「ログイン」からログインしてください(メールアドレス/パスワード)。");
            Console.WriteLine("『次回から自動ログイン(remember-me)』は付けたままにしておくと当日も維持されやすいです。");
            Console.WriteLine("ログインが完了したら、このコンソールで Enter を押してください...");
            if (Console.IsInputRedirected)
                Console.WriteLine("(非対話モード: setup は手動ログインが必要です。対話ターミナルで実行してください)");
            else
                Console.ReadLine();
            await GotoAndSettleAsync(Page, TopUrl);
            await EnsureThroughQueueAsync(Page, "setup");
        }

        var loggedIn = await IsLoggedInAsync(Page);
        if (loggedIn)
        {
            Console.WriteLine("✅ ログインを確認しました。プロファイルに保存済みです。");
            try
            {
                var backup = Path.Combine(Path.GetDirectoryName(_cfg.ResolvedUserDataDir)!, "storage-state.json");
                await Context.StorageStateAsync(new BrowserContextStorageStateOptions { Path = backup });
                Console.WriteLine($"   バックアップの状態を保存: {backup}");
            }
            catch { /* 予備なので失敗は無視 */ }
        }
        else
        {
            Console.WriteLine("⚠ ログインを確認できませんでした。もう一度 setup を実行するか、画面でログイン状態をご確認ください。");
        }

        Console.WriteLine("ウィンドウを閉じます...");
        await CloseCleanlyAsync();
    }

    // ───────────────────────── 手動ログインの確認/待機 ─────────────────────────
    // 自動ログイン(資格情報の保存・フォーム自動入力)は廃止。ログインはユーザーがブラウザで行い、
    // ここでは「ログイン済みになるまで待つ」ことだけを担当する。

    /// <summary>
    /// トップページでログイン状態を確認し、未ログインなら開いているブラウザでの手動ログインを待つ。
    /// deadlineUtc までに検出できなければ false(呼び出し側は続行可)。
    /// </summary>
    public async Task<bool> WaitForManualLoginAsync(DateTime deadlineUtc)
    {
        await GotoAndSettleAsync(Page, TopUrl);
        await EnsureThroughQueueAsync(Page, "login");
        if (await IsLoggedInAsync(Page))
        {
            Console.WriteLine("[ログイン] ログイン済みです。");
            return true;
        }

        Console.WriteLine("⚠ 未ログインです。開いているブラウザ画面の右上からログインしてください。");
        Console.WriteLine("  (ログイン完了を自動検出したら、そのまま処理を続行します)");

        while (DateTime.UtcNow < deadlineUtc)
        {
            await Task.Delay(3000);
            try
            {
                // ログインフォーム(auth.〜)入力中はページを触らない。ショップに戻ってきた時だけ判定する。
                if (await IsLoggedInStrictAsync(Page))
                {
                    Console.WriteLine("[ログイン] ✅ ログインを検出しました。処理を続行します。");
                    return true;
                }
            }
            catch { /* ページ遷移中などは無視して継続 */ }
        }
        Console.WriteLine("[ログイン] ⚠ 時間内にログインを検出できませんでした。未ログインのまま続行します。");
        return false;
    }

    /// <summary>
    /// 厳密なログイン判定。ショップ本体のページ上で「マイページ/ログアウト」が見える時のみ true。
    /// (IsLoggedInAsync は判定不能時に true へ倒すため、ログイン待ちには使えない)
    /// </summary>
    private static async Task<bool> IsLoggedInStrictAsync(IPage page)
    {
        if (!page.Url.Contains("shop-shimamura.com", StringComparison.OrdinalIgnoreCase)) return false;
        if (page.Url.Contains("waitroom.", StringComparison.OrdinalIgnoreCase)
            || page.Url.Contains("auth.", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var loginLink = page.GetByText(LoginLinkText, new PageGetByTextOptions { Exact = false });
            if (await loginLink.CountAsync() > 0) return false;
            var mypage = page.GetByText("マイページ", new PageGetByTextOptions { Exact = false });
            var logout = page.GetByText("ログアウト", new PageGetByTextOptions { Exact = false });
            return await mypage.CountAsync() > 0 || await logout.CountAsync() > 0;
        }
        catch { return false; }
    }

    // ───────────────────────── check: ログイン維持の確認 ─────────────────────────

    public async Task<bool> CheckLoginAsync()
    {
        Console.WriteLine("=== ログイン状態の確認 ===");
        await GotoAndSettleAsync(Page, TopUrl);
        var ok = await IsLoggedInAsync(Page);
        Console.WriteLine(ok ? "✅ ログイン済みです。" : "⚠ 未ログインです。setup を実行してください。");
        return ok;
    }

    // ───────────────────────── run: 本番。発売時刻にカート投入(複数商品並列) ─────────────────────────

    public async Task<bool> RunAsync(TimeSync time)
    {
        // まず起動直後にログインを確認。未ログインなら最終リロード時刻まで手動ログインを待つ。
        var loginDeadline = _cfg.TargetUtc.AddSeconds(-_cfg.FinalReloadSeconds);
        await WaitForManualLoginAsync(loginDeadline);

        var products = _cfg.EffectiveProducts;
        if (products.Count == 0)
        {
            Console.WriteLine("[実行] 商品が未設定です。一覧から候補を探します(本番は Products/ProductUrl 指定を推奨)。");
            var url = await ResolveProductUrlFromListAsync();
            if (url is null)
            {
                Console.WriteLine("[実行] 商品URLを特定できませんでした。appsettings.json を設定してください。");
                return false;
            }
            products = new List<ProductTarget> { new() { Url = url, Quantity = _cfg.Quantity, Label = AppConfig.ExtractItemId(url) } };
        }

        var target = _cfg.TargetUtc;
        Console.WriteLine($"[実行] 発売時刻: {_cfg.DescribeTarget()}");
        Console.WriteLine($"[実行] 現在(補正): {(time.CorrectedUtcNow + TimeSpan.FromHours(9)):yyyy-MM-dd HH:mm:ss.fff} JST");
        Console.WriteLine($"[実行] 狙う商品 {products.Count}件(優先順):");
        for (int i = 0; i < products.Count; i++)
            Console.WriteLine($"        {i + 1}. [{products[i].Label}] x{products[i].Quantity}  {products[i].Url}");

        // 商品ごとにタブを用意(1枚目は既存ページを流用)
        var pages = new List<(IPage page, ProductTarget product)>();
        for (int i = 0; i < products.Count; i++)
        {
            var pg = i == 0 ? Page : await Context.NewPageAsync();
            pages.Add((pg, products[i]));
        }

        // 1) 起動直後に各タブで商品ページを開く(=すぐにブラウザが立ち上がりログイン状態が見える)
        Console.WriteLine("[実行] 各タブで商品ページを開きます(このまま発売時刻まで常駐します)...");
        await Task.WhenAll(pages.Select(async pp =>
        {
            await GotoAndSettleAsync(pp.page, pp.product.Url);
            await EnsureThroughQueueAsync(pp.page, pp.product.Label);
            await ReportButtonStateAsync(pp.page, pp.product.Label);
        }));

        if (!await IsLoggedInAsync(pages[0].page))
            Console.WriteLine("⚠ 未ログインの可能性があります。ブラウザ画面から手動でログインしてください。処理は続行します。");

        // 2) 発売時刻まで「稼働中」表示＋定期リロード(生存の可視化＆セッション維持)
        var finalReloadAt = target.AddSeconds(-_cfg.FinalReloadSeconds);
        await WaitWithStatusAndKeepWarmAsync(finalReloadAt, target, time, pages);

        // 3) 最終リロード(最新の受付状態/トークンを取得)
        if (time.CorrectedUtcNow < finalReloadAt)
        {
            Console.WriteLine("[実行] 最終リロード実行");
            await Task.WhenAll(pages.Select(async pp =>
            {
                await ReloadAndSettleAsync(pp.page);
                await EnsureThroughQueueAsync(pp.page, pp.product.Label);
            }));
        }

        // 4) 発売時刻(+微調整)まで高精度待機
        Console.WriteLine($"[実行] 発売時刻まで高精度待機(微調整 {_cfg.FireOffsetMs:+0;-0}ms)...");
        await time.WaitUntilAsync(target, _cfg.FireOffsetMs);
        Console.WriteLine($"[実行] ★発火 {DateTime.Now:HH:mm:ss.fff}(端末時計)。全{pages.Count}商品へ同時にカート投入を開始します。");

        // 5) 全商品を並列でカート投入(それぞれ独立にリトライ)
        var results = new ConcurrentDictionary<string, AddResult>();
        await Task.WhenAll(pages.Select(async pp =>
        {
            var r = await AddProductLoopAsync(pp.page, pp.product);
            results[pp.product.Label] = r;
        }));

        // 5) 結果サマリ
        Console.WriteLine();
        Console.WriteLine("──────── 結果 ────────");
        bool anySuccess = false;
        foreach (var p in products)
        {
            var r = results.TryGetValue(p.Label, out var rr) ? rr : AddResult.Error;
            if (r == AddResult.Success) anySuccess = true;
            Console.WriteLine($"  [{p.Label}] {(r == AddResult.Success ? "✅ カート投入成功" : "✖ " + DescribeResult(r))}");
        }
        Console.WriteLine("──────────────────────");

        if (anySuccess)
        {
            await OnAnySuccessAsync(pages[0].page);
            return true;
        }

        Console.WriteLine("[実行] いずれもカート投入できませんでした。画面はそのまま残します。手動操作に切り替えてください。");
        return false;
    }

    /// <summary>
    /// 発売時刻直前まで「稼働中」ステータスを毎秒表示し、一定間隔でタブを再読込して
    /// セッションを維持しつつ生存を可視化する。untilUtc(=最終リロード時刻)に達したら戻る。
    /// </summary>
    private async Task WaitWithStatusAndKeepWarmAsync(DateTime untilUtc, DateTime targetUtc, TimeSync time,
        List<(IPage page, ProductTarget product)> pages)
    {
        int keepWarm = Math.Max(0, _cfg.KeepWarmReloadSeconds);
        var lastWarm = time.CorrectedUtcNow;
        bool canRewrite = !Console.IsOutputRedirected;

        while (true)
        {
            var now = time.CorrectedUtcNow;
            if (now >= untilUtc) break;

            var remaining = targetUtc - now;
            var jst = now + TimeSpan.FromHours(9);
            var line = $"[稼働中] {jst:HH:mm:ss} JST ｜ 発売まで {FormatSpan(remaining)} ｜ タブ{pages.Count}枚 常駐中";
            if (canRewrite) Console.Write("\r" + line + "   ");
            else Console.WriteLine(line);

            // キープウォーム(直前120秒は行わない=最終リロードに任せる)
            if (keepWarm > 0 && (now - lastWarm).TotalSeconds >= keepWarm && remaining > TimeSpan.FromSeconds(120))
            {
                if (canRewrite) Console.WriteLine();
                Console.WriteLine($"[稼働中] セッション維持のためタブ再読込 ({jst:HH:mm:ss} JST)");
                try
                {
                    await Task.WhenAll(pages.Select(async pp =>
                    {
                        await ReloadAndSettleAsync(pp.page);
                        await EnsureThroughQueueAsync(pp.page, pp.product.Label);
                    }));
                }
                catch (Exception ex) { Console.WriteLine($"[稼働中] 再読込で例外(継続): {ex.Message}"); }
                lastWarm = time.CorrectedUtcNow;
            }

            await Task.Delay(1000);
        }
        if (canRewrite) Console.WriteLine();
    }

    private static string FormatSpan(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}時間{t.Minutes:00}分{t.Seconds:00}秒"
            : $"{t.Minutes:00}分{t.Seconds:00}秒";
    }

    /// <summary>1商品分のリトライループ。最後に観測した結果を返す。</summary>
    private async Task<AddResult> AddProductLoopAsync(IPage page, ProductTarget product, int soldOutTolerance = 3)
    {
        AddResult last = AddResult.Error;
        for (int attempt = 1; attempt <= _cfg.MaxAttempts; attempt++)
        {
            try
            {
                await ReloadAndSettleAsync(page);
                await EnsureThroughQueueAsync(page, product.Label);
                last = await AddToCartOnceAsync(page, product);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{product.Label}] 試行{attempt}で例外: {ex.Message}");
                last = AddResult.Error;
            }

            Console.WriteLine($"[{product.Label}] 試行{attempt}/{_cfg.MaxAttempts}: {DescribeResult(last)}");

            if (last == AddResult.Success) return last;

            // 完売が確定したら早めに打ち切る(無駄な連打を避ける)。再販待ちバーストでは多めに粘る。
            if (last == AddResult.SoldOut && attempt >= soldOutTolerance) return last;

            var jitter = (attempt % 3) * 50;
            await Task.Delay(_cfg.RetryIntervalMs + jitter);
        }
        return last;
    }

    private static string DescribeResult(AddResult r) => r switch
    {
        AddResult.Success => "成功",
        AddResult.NotOpenYet => "まだ受付開始前(ボタン無効)",
        AddResult.SoldOut => "在庫なし/予定数終了",
        AddResult.ButtonNotFound => "カートボタンが見つからない",
        AddResult.Error => "エラー",
        _ => r.ToString(),
    };

    /// <summary>1回分のカート投入処理。</summary>
    private async Task<AddResult> AddToCartOnceAsync(IPage page, ProductTarget product)
    {
        var addBtn = page.Locator("button.evt-add-cart").First;
        var reserveBtn = page.Locator("button.evt-add-reserve, .evt-add-reserve").First;

        var hasAdd = await addBtn.CountAsync() > 0;
        var hasReserve = await reserveBtn.CountAsync() > 0;

        if (!hasAdd && !hasReserve)
        {
            // 判定は商品本体フォームのテキストに限定(おすすめ欄の「在庫なし」を誤検出しない)
            if (ClassifyFormState(await FormTextAsync(page)) == AddResult.SoldOut) return AddResult.SoldOut;
            return AddResult.ButtonNotFound;
        }

        if (hasAdd)
        {
            if (await addBtn.IsDisabledAsync())
            {
                // 無効=受付前(受付期間外/もうすぐ販売) か 完売(在庫なし/予定数終了) かをフォーム本体で判別
                return ClassifyFormState(await FormTextAsync(page)) == AddResult.SoldOut
                    ? AddResult.SoldOut
                    : AddResult.NotOpenYet;
            }

            await SelectQuantityAndOptionsAsync(page, product);
            await addBtn.ScrollIntoViewIfNeededAsync();
            await addBtn.ClickAsync(new LocatorClickOptions { Timeout = 5000 });
            return await WaitForAddOutcomeAsync(page);
        }

        // 予約(受注生産)ボタン
        if (await reserveBtn.IsDisabledAsync()) return AddResult.NotOpenYet;

        await SelectQuantityAndOptionsAsync(page, product);
        await reserveBtn.ScrollIntoViewIfNeededAsync();
        await reserveBtn.ClickAsync(new LocatorClickOptions { Timeout = 5000 });

        try
        {
            var confirm = page.Locator("#modal-pre-comfirm button, .modal button:has-text(\"確定\"), button:has-text(\"予約を確定\")").First;
            if (await confirm.CountAsync() > 0)
                await confirm.ClickAsync(new LocatorClickOptions { Timeout = 3000 });
        }
        catch { /* モーダルが無ければ無視 */ }

        return await WaitForAddOutcomeAsync(page);
    }

    private async Task<AddResult> WaitForAddOutcomeAsync(IPage page)
    {
        // 成功シグナル(モーダル文言/カート遷移)を最優先で検出。失敗判定は商品本体フォームに限定。
        var success = page.GetByText("カートに追加しました", new PageGetByTextOptions { Exact = false }).First;
        var deadline = DateTime.UtcNow.AddSeconds(6);

        while (DateTime.UtcNow < deadline)
        {
            if (await success.CountAsync() > 0 && await success.IsVisibleAsync()) return AddResult.Success;
            if (page.Url.Contains("/cart", StringComparison.OrdinalIgnoreCase)) return AddResult.Success;
            await Task.Delay(200);
        }

        // 時間内に成功が出なければ本体状態で分類
        return ClassifyFormState(await FormTextAsync(page)) == AddResult.SoldOut ? AddResult.SoldOut : AddResult.Error;
    }

    /// <summary>商品本体フォーム(form.item-detail-form)のテキストを取得。</summary>
    private static async Task<string> FormTextAsync(IPage page)
    {
        try
        {
            var form = page.Locator("form.item-detail-form").First;
            if (await form.CountAsync() > 0)
                return await form.InnerTextAsync(new LocatorInnerTextOptions { Timeout = 1500 });
        }
        catch { }
        return "";
    }

    /// <summary>フォーム本体テキストから状態を分類。完売系→SoldOut、受付前系→NotOpenYet、それ以外→Error。</summary>
    private static AddResult ClassifyFormState(string formText)
    {
        if (string.IsNullOrEmpty(formText)) return AddResult.Error;
        if (formText.Contains("在庫なし") || formText.Contains("予定数") || formText.Contains("完売")
            || formText.Contains("販売を終了") || formText.Contains("SOLD", StringComparison.OrdinalIgnoreCase))
            return AddResult.SoldOut;
        if (formText.Contains("受付期間外") || formText.Contains("もうすぐ販売") || formText.Contains("受付期間"))
            return AddResult.NotOpenYet;
        return AddResult.Error;
    }

    private async Task SelectQuantityAndOptionsAsync(IPage page, ProductTarget product)
    {
        // 数量
        try
        {
            var countSelect = page.Locator("select[name=\"count\"]").First;
            if (await countSelect.CountAsync() > 0 && await countSelect.IsEnabledAsync())
            {
                try { await countSelect.SelectOptionAsync(new SelectOptionValue { Value = product.Quantity.ToString() }); }
                catch { await countSelect.SelectOptionAsync(new SelectOptionValue { Label = product.Quantity.ToString() }); }
            }
        }
        catch (Exception ex) { Console.WriteLine($"[{product.Label}] 数量選択をスキップ: {ex.Message}"); }

        // 色/サイズ等のオプション。誤操作防止のため、実際のカートAPIパラメータ名
        // (optId1/optDtlId1/optId2/optDtlId2)に一致するselectだけを対象にする。
        try
        {
            var selects = page.Locator("form.item-detail-form select[name^=\"opt\"]");
            int n = await selects.CountAsync();
            for (int i = 0; i < n; i++)
            {
                var s = selects.Nth(i);
                if (!await s.IsEnabledAsync()) continue;

                var options = s.Locator("option");
                int optCount = await options.CountAsync();
                if (optCount == 0) continue;

                string? chosenLabel = null;
                for (int j = 0; j < optCount; j++)
                {
                    var text = (await options.Nth(j).InnerTextAsync()).Trim();
                    var val = await options.Nth(j).GetAttributeAsync("value");
                    if (string.IsNullOrEmpty(val)) continue;

                    if (product.OptionPreferences.Any(pref => text.Contains(pref, StringComparison.OrdinalIgnoreCase)))
                    {
                        chosenLabel = text;
                        break;
                    }
                    chosenLabel ??= text;
                }

                if (chosenLabel != null)
                {
                    try { await s.SelectOptionAsync(new SelectOptionValue { Label = chosenLabel }); }
                    catch { /* 無視 */ }
                }
            }
        }
        catch (Exception ex) { Console.WriteLine($"[{product.Label}] オプション選択をスキップ: {ex.Message}"); }
    }

    private async Task OnAnySuccessAsync(IPage page)
    {
        Console.WriteLine();
        Console.WriteLine("🎉🎉🎉 カート投入に成功した商品があります！ 🎉🎉🎉");
        Console.WriteLine("在庫は約60分確保されます。落ち着いて手動で決済を完了してください。");

        if (_cfg.BeepOnSuccess && OperatingSystem.IsWindows())
        {
            try { for (int i = 0; i < 5; i++) { Console.Beep(880, 200); await Task.Delay(80); } } catch { }
        }

        if (_cfg.GoToCartOnSuccess)
        {
            try
            {
                await GotoAndSettleAsync(page, CartUrl);
                await EnsureThroughQueueAsync(page, "cart");
                await page.BringToFrontAsync();
                Console.WriteLine("[実行] カートページを開きました。決済へお進みください。");
            }
            catch (Exception ex) { Console.WriteLine($"[実行] カートページ遷移に失敗: {ex.Message}"); }
        }
    }

    // ───────────────────────── watch: 再販監視。在庫が出た商品を即カート投入 ─────────────────────────

    private sealed class WatchItem
    {
        public ProductTarget Target { get; }
        public IPage? Tab { get; set; }
        public bool Carted { get; set; }
        public string LastNote { get; set; } = "未確認";
        public WatchItem(ProductTarget t) => Target = t;
    }

    /// <summary>
    /// WatchUntilJst まで対象商品を巡回監視し、カート投入可能になった商品を即投入する。
    /// URL未確定(Keyword指定)の商品は一覧ページから自動でURLを解決する。
    /// 巡回はページ読み込みごとに WatchMinGapMs 以上を空け、1商品あたり約 WatchIntervalSeconds
    /// 間隔(+ジッター)。エラー連続時は自動で間隔を広げる(サーバ配慮とブロック回避)。
    /// 1件でもカート投入できたら true。
    /// </summary>
    public async Task<bool> WatchAsync(TimeSync time)
    {
        var untilUtc = _cfg.WatchUntilUtc;
        var targets = _cfg.EffectiveWatchItems;
        if (targets.Count == 0)
        {
            Console.WriteLine("[監視] 監視対象がありません。appsettings.json の WatchItems を設定してください。");
            return false;
        }
        if (time.CorrectedUtcNow >= untilUtc)
        {
            Console.WriteLine($"[監視] 終了時刻({_cfg.DescribeWatchUntil()})を過ぎています。--until \"HH:mm\" 等で指定し直してください。");
            return false;
        }

        // ログイン確認(未ログインなら手動ログインを待つ)
        await WaitForManualLoginAsync(untilUtc);

        var items = targets.Select(t => new WatchItem(t)).ToList();

        // URL確定済みの商品は先にタブを開く(主タブは一覧チェック用に残す)
        foreach (var it in items.Where(i => !string.IsNullOrWhiteSpace(i.Target.Url)))
        {
            it.Tab = await Context.NewPageAsync();
            await GotoAndSettleAsync(it.Tab, it.Target.Url);
            await EnsureThroughQueueAsync(it.Tab, it.Target.Label);
        }

        Console.WriteLine($"[監視] {_cfg.DescribeWatchUntil()} まで {items.Count}商品を監視します。");
        Console.WriteLine($"[監視] 巡回設定: 1商品あたり約{_cfg.WatchIntervalSeconds}秒間隔 / 読み込み最小間隔 {_cfg.WatchMinGapMs}ms / エラー時自動減速");

        bool canRewrite = !Console.IsOutputRedirected;
        bool anySuccess = false;

        // 再販時刻が既知なら: 直前まで巡回 → 最終リロード → 時刻ちょうどに全タブ同時投入(バースト)
        if (_cfg.WatchBurstUtc is DateTime burstUtc && burstUtc < untilUtc && burstUtc > time.CorrectedUtcNow)
        {
            var jstBurst = burstUtc + JstOffset;
            Console.WriteLine($"[監視] 再販時刻 {jstBurst:HH:mm:ss} JST に時刻発火します(直前{_cfg.FinalReloadSeconds}秒で最終リロード→同時投入→未投入分は監視継続)。");
            var preBurst = burstUtc.AddSeconds(-_cfg.FinalReloadSeconds);
            if (await WatchLoopAsync(items, time, preBurst, canRewrite, $"{jstBurst:HH:mm}発火まで")) anySuccess = true;
            if (items.Any(i => !i.Carted) && await BurstAsync(items, time, burstUtc)) anySuccess = true;
        }

        if (await WatchLoopAsync(items, time, untilUtc, canRewrite, "終了まで")) anySuccess = true;

        if (canRewrite) Console.WriteLine();
        Console.WriteLine();
        Console.WriteLine("──────── 監視結果 ────────");
        foreach (var it in items)
            Console.WriteLine($"  [{it.Target.Label}] {(it.Carted ? "✅ カート投入済み" : $"✖ 投入できず(最終状態: {it.LastNote})")}");
        Console.WriteLine("──────────────────────────");
        return anySuccess;
    }

    /// <summary>untilUtc まで巡回監視する内部ループ。投入成功が1件でもあれば true。</summary>
    private async Task<bool> WatchLoopAsync(List<WatchItem> items, TimeSync time, DateTime untilUtc, bool canRewrite, string phase)
    {
        var rand = new Random();
        int errorStreak = 0;
        bool anySuccess = false;

        while (time.CorrectedUtcNow < untilUtc && items.Any(i => !i.Carted))
        {
            var unresolved = items.Where(i => !i.Carted && i.Tab is null).ToList();
            var active = items.Where(i => !i.Carted && i.Tab is not null).ToList();
            int slots = active.Count + (unresolved.Count > 0 ? 1 : 0);
            if (slots == 0)
            {
                Console.WriteLine("[監視] 監視可能な商品が残っていません。終了します。");
                break;
            }

            // 1巡が約 WatchIntervalSeconds になるよう読み込み間隔を配分(下限 WatchMinGapMs)
            var gapMs = Math.Max(_cfg.WatchMinGapMs, _cfg.WatchIntervalSeconds * 1000 / slots);

            // 未解決キーワードがあれば一覧ページを1回チェック
            if (unresolved.Count > 0)
            {
                try
                {
                    await ResolveWatchUrlsAsync(items);
                    errorStreak = 0;
                }
                catch (Exception ex)
                {
                    errorStreak++;
                    if (canRewrite) Console.WriteLine();
                    Console.WriteLine($"[監視] 一覧チェックで例外(継続): {FirstLine(ex.Message)}");
                }
                PrintWatchStatus(items, time, untilUtc, canRewrite, phase);
                if (!await PacedDelayAsync(gapMs, errorStreak, rand, time, untilUtc)) break;
            }

            // 各商品タブを順番に巡回
            foreach (var it in active)
            {
                if (it.Carted) continue;
                if (time.CorrectedUtcNow >= untilUtc) break;
                try
                {
                    var r = await CheckAndAddOnceAsync(it);
                    errorStreak = 0;
                    if (r == AddResult.Success)
                    {
                        anySuccess = true;
                        if (canRewrite) Console.WriteLine();
                        await OnWatchSuccessAsync(it);
                    }
                }
                catch (Exception ex)
                {
                    errorStreak++;
                    it.LastNote = "例外";
                    if (canRewrite) Console.WriteLine();
                    Console.WriteLine($"[{it.Target.Label}] 監視中に例外(継続): {FirstLine(ex.Message)}");
                }

                PrintWatchStatus(items, time, untilUtc, canRewrite, phase);
                if (!await PacedDelayAsync(gapMs, errorStreak, rand, time, untilUtc)) break;
            }
        }
        return anySuccess;
    }

    /// <summary>
    /// 再販時刻ちょうどの一斉投入。run モードと同じノウハウ:
    /// 最終リロード → ミリ秒精度待機 → 全タブ並列で投入リトライ。
    /// 再販の反映が数秒遅れる場合に備え、売切表示でも粘る(soldOutTolerance)。
    /// </summary>
    private async Task<bool> BurstAsync(List<WatchItem> items, TimeSync time, DateTime burstUtc)
    {
        var active = items.Where(i => !i.Carted && i.Tab is not null).ToList();
        if (active.Count == 0) return false;

        Console.WriteLine();
        Console.WriteLine($"[監視] 最終リロード({active.Count}タブ)...");
        await Task.WhenAll(active.Select(async it =>
        {
            try
            {
                await ReloadAndSettleAsync(it.Tab!);
                await EnsureThroughQueueAsync(it.Tab!, it.Target.Label);
            }
            catch (Exception ex) { Console.WriteLine($"[{it.Target.Label}] 最終リロードで例外(続行): {FirstLine(ex.Message)}"); }
        }));

        Console.WriteLine($"[監視] 再販時刻まで高精度待機(微調整 {_cfg.FireOffsetMs:+0;-0}ms)...");
        await time.WaitUntilAsync(burstUtc, _cfg.FireOffsetMs);
        Console.WriteLine($"[監視] ★発火 {DateTime.Now:HH:mm:ss.fff}(端末時計)。全{active.Count}商品へ同時にカート投入を開始します。");

        var results = new ConcurrentDictionary<string, AddResult>();
        await Task.WhenAll(active.Select(async it =>
        {
            var r = await AddProductLoopAsync(it.Tab!, it.Target, soldOutTolerance: 10);
            results[it.Target.Label] = r;
            if (r == AddResult.Success) { it.Carted = true; it.LastNote = "投入済"; }
            else it.LastNote = DescribeResultShort(r);
        }));

        bool any = false;
        Console.WriteLine("──── バースト結果 ────");
        foreach (var it in active)
        {
            var r = results.TryGetValue(it.Target.Label, out var rr) ? rr : AddResult.Error;
            if (r == AddResult.Success) any = true;
            Console.WriteLine($"  [{it.Target.Label}] {(r == AddResult.Success ? "✅ カート投入成功" : "✖ " + DescribeResult(r) + " → 監視を継続")}");
        }
        Console.WriteLine("──────────────────────");

        if (any)
        {
            Console.WriteLine("🎉 バーストでカート投入に成功した商品があります! 在庫は約60分確保。決済はお早めに。");
            await NotifySuccessAsync();
        }
        return any;
    }

    /// <summary>商品タブを再読込して状態を確認し、投入可能なら即カートに入れる。</summary>
    private async Task<AddResult> CheckAndAddOnceAsync(WatchItem item)
    {
        var page = item.Tab!;
        await ReloadAndSettleAsync(page);
        await EnsureThroughQueueAsync(page, item.Target.Label);
        var r = await AddToCartOnceAsync(page, item.Target);
        if (r == AddResult.Success) item.Carted = true;
        item.LastNote = DescribeResultShort(r);
        return r;
    }

    private static string DescribeResultShort(AddResult r) => r switch
    {
        AddResult.Success => "投入済",
        AddResult.SoldOut => "売切",
        AddResult.NotOpenYet => "受付前",
        AddResult.ButtonNotFound => "ボタン無",
        _ => "?",
    };

    /// <summary>Keyword のみ指定の商品を一覧ページから探し、見つかったらタブを開いて監視に加える。</summary>
    private async Task ResolveWatchUrlsAsync(List<WatchItem> items)
    {
        var unresolved = items.Where(i => !i.Carted && i.Tab is null).ToList();
        if (unresolved.Count == 0) return;

        await GotoAndSettleAsync(Page, _cfg.ListUrl);
        await EnsureThroughQueueAsync(Page, "一覧");
        var found = await ScrapeCandidatesAsync(Page);

        foreach (var it in unresolved)
        {
            var key = NormalizeCode(it.Target.Keyword);
            if (key.Length == 0) { it.LastNote = "Keyword空"; continue; }
            var hit = found.FirstOrDefault(f => NormalizeCode(f.name).Contains(key));
            if (hit is null) { it.LastNote = "未掲載"; continue; }

            it.Target.Url = hit.href;
            Console.WriteLine();
            Console.WriteLine($"[監視] 「{it.Target.Keyword}」を一覧で発見: {hit.name}");
            Console.WriteLine($"        {hit.href}");
            it.Tab = await Context.NewPageAsync();
            await GotoAndSettleAsync(it.Tab, hit.href);
            await EnsureThroughQueueAsync(it.Tab, it.Target.Label);
        }
    }

    /// <summary>型番照合用の正規化。全角英数→半角に直し、英数字以外(ハイフン等)を除去して大文字化。</summary>
    private static string NormalizeCode(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var raw in s.ToUpperInvariant())
        {
            var c = raw;
            if (c >= 'Ａ' && c <= 'Ｚ') c = (char)('A' + (c - 'Ａ'));
            else if (c >= '０' && c <= '９') c = (char)('0' + (c - '０'));
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>巡回間隔ぶん待機する。ジッターとエラー時バックオフ込み。監視終了時刻を過ぎたら false。</summary>
    private static async Task<bool> PacedDelayAsync(int gapMs, int errorStreak, Random rand, TimeSync time, DateTime untilUtc)
    {
        var backoff = 1 + Math.Min(errorStreak, 4);   // エラーが続くほど最大5倍まで減速
        var jitter = 0.8 + rand.NextDouble() * 0.4;   // ±20%: 機械的な等間隔アクセスを避ける
        var delay = TimeSpan.FromMilliseconds(gapMs * jitter * backoff);
        var remaining = untilUtc - time.CorrectedUtcNow;
        if (remaining <= TimeSpan.Zero) return false;
        await Task.Delay(delay < remaining ? delay : remaining);
        return time.CorrectedUtcNow < untilUtc;
    }

    private static void PrintWatchStatus(List<WatchItem> items, TimeSync time, DateTime untilUtc, bool canRewrite, string phase)
    {
        var now = time.CorrectedUtcNow;
        var jst = now + JstOffset;
        var carted = items.Count(i => i.Carted);
        var summary = string.Join(" ", items.Select(i => $"{ShortLabel(i.Target.Label)}:{(i.Carted ? "✅" : i.LastNote)}"));
        var line = $"[監視中] {jst:HH:mm:ss} JST ｜ {phase} {FormatSpan(untilUtc - now)} ｜ 投入済 {carted}/{items.Count} ｜ {summary}";
        if (canRewrite) Console.Write("\r" + line + "   ");
        else Console.WriteLine(line);
    }

    private static string ShortLabel(string label)
    {
        var head = label.Split(' ', '　')[0];
        return head.Length > 10 ? head[..10] : head;
    }

    private async Task OnWatchSuccessAsync(WatchItem item)
    {
        Console.WriteLine($"🎉🎉🎉 [{item.Target.Label}] カート投入に成功しました! 🎉🎉🎉");
        Console.WriteLine("在庫は約60分確保されます。他商品の監視は継続します。決済はお早めに。");
        await NotifySuccessAsync();
    }

    /// <summary>成功通知(ビープ)とカートタブの表示。カートタブは1枚を使い回す。</summary>
    private async Task NotifySuccessAsync()
    {
        if (_cfg.BeepOnSuccess && OperatingSystem.IsWindows())
        {
            try { for (int i = 0; i < 5; i++) { Console.Beep(880, 200); await Task.Delay(80); } } catch { }
        }

        if (_cfg.GoToCartOnSuccess)
        {
            try
            {
                if (_cartTab is null || _cartTab.IsClosed)
                    _cartTab = await Context.NewPageAsync();
                await GotoAndSettleAsync(_cartTab, CartUrl);
                await EnsureThroughQueueAsync(_cartTab, "cart");
                await _cartTab.BringToFrontAsync();
                Console.WriteLine("[監視] カートページをタブで開きました。");
            }
            catch (Exception ex) { Console.WriteLine($"[監視] カートページ表示に失敗(監視は継続): {FirstLine(ex.Message)}"); }
        }
    }

    // ───────────────────────── find: 一覧から商品候補を列挙 ─────────────────────────

    public async Task FindCandidatesAsync()
    {
        Console.WriteLine("=== 商品候補の一覧 ===");
        Console.WriteLine($"[find] 一覧: {_cfg.ListUrl}");
        await GotoAndSettleAsync(Page, _cfg.ListUrl);
        await EnsureThroughQueueAsync(Page, "find");

        var items = await ScrapeCandidatesAsync(Page);

        if (items.Length == 0)
        {
            Console.WriteLine("[find] 商品リンクが見つかりませんでした。ListUrl を確認してください。");
        }
        else
        {
            Console.WriteLine($"[find] {items.Length}件:");
            int i = 1;
            foreach (var it in items)
            {
                Console.WriteLine($"  {i,2}. [{it.status,-8}] {it.name}");
                Console.WriteLine($"      {it.href}");
                i++;
            }
            Console.WriteLine();
            Console.WriteLine("狙う商品の URL を appsettings.json の Products / ProductUrl に設定してください。");
        }

        await CloseCleanlyAsync();
    }

    private sealed class CandidateItem
    {
        public string href { get; set; } = "";
        public string name { get; set; } = "";
        public string status { get; set; } = "";
    }

    /// <summary>表示中の一覧ページから商品リンク(URL/名前/状態)を抽出する。</summary>
    private static async Task<CandidateItem[]> ScrapeCandidatesAsync(IPage page)
    {
        return await page.EvalOnSelectorAllAsync<CandidateItem[]>(
            "a[href*='/item/']",
            @"els => {
                const seen = new Set();
                const out = [];
                for (const a of els) {
                    const href = a.href.split('#')[0];
                    if (seen.has(href)) continue;
                    seen.add(href);
                    let raw = (a.innerText || '').trim().replace(/\s+/g,' ');
                    let status = '販売中/受付中';
                    if (raw.includes('もうすぐ販売')) status = 'もうすぐ販売';
                    else if (raw.includes('在庫なし')) status = '在庫なし';
                    else if (raw.includes('受付期間外')) status = '受付期間外';
                    else if (raw.includes('SOLD')) status = '在庫なし';
                    const name = raw.replace(/^(もうすぐ販売|在庫なし|受付期間外|SOLD ?OUT)\s*/,'').slice(0,60);
                    out.push({ href, name, status });
                }
                return out;
            }");
    }

    // ───────────────────────── smoke: 非対話の自己診断 ─────────────────────────

    public async Task SmokeCheckAsync()
    {
        Console.WriteLine("=== スモークテスト(接続/検知の自己診断) ===");
        var products = _cfg.EffectiveProducts;
        var url = products.Count > 0 ? products[0].Url
                : !string.IsNullOrWhiteSpace(_cfg.ListUrl) ? _cfg.ListUrl
                : TopUrl;
        Console.WriteLine($"[smoke] アクセス先: {url}");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await GotoAndSettleAsync(Page, url);
        await EnsureThroughQueueAsync(Page, "smoke");
        sw.Stop();

        Console.WriteLine($"[smoke] 到達URL: {Page.Url}");
        Console.WriteLine($"[smoke] タイトル: {await Page.TitleAsync()}");
        Console.WriteLine($"[smoke] ロード時間: {sw.ElapsedMilliseconds}ms");
        Console.WriteLine($"[smoke] Akamai/Queue-it通過: {(Page.Url.Contains("shop-shimamura.com") && !Page.Url.Contains("waitroom") ? "OK(本体到達)" : "要確認")}");

        var loggedIn = await IsLoggedInAsync(Page);
        Console.WriteLine($"[smoke] ログイン状態: {(loggedIn ? "ログイン済み" : "未ログイン(setup要)")}");

        await ReportButtonStateAsync(Page, "smoke");

        try
        {
            var countSel = Page.Locator("select[name=\"count\"]");
            var optSel = Page.Locator("form.item-detail-form select");
            Console.WriteLine($"[smoke] 数量select: {(await countSel.CountAsync() > 0 ? "あり" : "なし")} / フォーム内select総数: {await optSel.CountAsync()}");
            var ft = await FormTextAsync(Page);
            Console.WriteLine($"[smoke] 商品本体の状態: {ClassifyFormState(ft)}");
        }
        catch { }

        Console.WriteLine("[smoke] 完了。ウィンドウを閉じます。");
        await CloseCleanlyAsync();
    }

    // ───────────────────────── 商品URL探索(未設定時の保険) ─────────────────────────

    private async Task<string?> ResolveProductUrlFromListAsync()
    {
        await GotoAndSettleAsync(Page, _cfg.ListUrl);
        await EnsureThroughQueueAsync(Page, "list");
        try
        {
            var links = await Page.EvalOnSelectorAllAsync<string[]>("a[href*='/item/']", "els => els.map(a => a.href)");
            return links.Distinct().FirstOrDefault();
        }
        catch { return null; }
    }

    // ───────────────────────── Queue-it 待合室の通過 ─────────────────────────

    private static async Task EnsureThroughQueueAsync(IPage page, string tag)
    {
        if (!page.Url.Contains("waitroom.shop-shimamura.com", StringComparison.OrdinalIgnoreCase))
            return;

        Console.WriteLine($"[{tag}] Queue-it 順番待ちに入りました。通過を待機します(自動)...");
        var deadline = DateTime.UtcNow.AddMinutes(30);
        while (page.Url.Contains("waitroom.shop-shimamura.com", StringComparison.OrdinalIgnoreCase))
        {
            if (DateTime.UtcNow > deadline)
            {
                Console.WriteLine($"[{tag}] Queue-it 待機がタイムアウトしました。");
                return;
            }
            await Task.Delay(1000);
        }
        Console.WriteLine($"[{tag}] Queue-it を通過しました。");
    }

    // ───────────────────────── ログイン判定 ─────────────────────────

    private static async Task<bool> IsLoggedInAsync(IPage page)
    {
        try
        {
            var loginLink = page.GetByText(LoginLinkText, new PageGetByTextOptions { Exact = false });
            if (await loginLink.CountAsync() > 0) return false;

            var mypage = page.GetByText("マイページ", new PageGetByTextOptions { Exact = false });
            var logout = page.GetByText("ログアウト", new PageGetByTextOptions { Exact = false });
            if (await mypage.CountAsync() > 0 || await logout.CountAsync() > 0) return true;

            return true;
        }
        catch { return false; }
    }

    // ───────────────────────── 低レベルヘルパ ─────────────────────────

    private static async Task ReportButtonStateAsync(IPage page, string when)
    {
        try
        {
            var addBtn = page.Locator("button.evt-add-cart").First;
            if (await addBtn.CountAsync() == 0)
            {
                Console.WriteLine($"[状態:{when}] カートボタン未検出。");
                return;
            }
            var disabled = await addBtn.IsDisabledAsync();
            Console.WriteLine($"[状態:{when}] カートボタン {(disabled ? "無効(受付前/売切れ)" : "有効")}。");
        }
        catch { /* 無視 */ }
    }

    /// <summary>
    /// ページ遷移(best-effort)。Queue-it/Akamai/OAuth のリダイレクトや一時的な重さで
    /// 中断/タイムアウトしても例外で落とさず、ショップ内に到達していれば続行する。
    /// </summary>
    private static async Task GotoAndSettleAsync(IPage page, string url)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.Commit, Timeout = 30000 });
                break;
            }
            catch (Exception ex)
            {
                // 既にショップ内(リダイレクト完了)なら成功扱い
                if (page.Url.Contains("shop-shimamura.com", StringComparison.OrdinalIgnoreCase)) break;
                if (attempt == 3)
                {
                    Console.WriteLine($"[遷移] {url} の読み込みに手間取っています(処理は継続): {FirstLine(ex.Message)}");
                    break;
                }
                await Task.Delay(1000);
            }
        }
        await SettleAsync(page);
    }

    private static async Task ReloadAndSettleAsync(IPage page)
    {
        try
        {
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.Commit, Timeout = 30000 });
        }
        catch { /* リロードの中断/タイムアウトは無視して現状のページで続行 */ }
        await SettleAsync(page);
    }

    private static string FirstLine(string s) => s.Split('\n')[0].Trim();

    private static async Task SettleAsync(IPage page)
    {
        // DOMContentLoaded を軽く待ってから NetworkIdle を待つ(どちらも失敗しても続行)
        try { await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new PageWaitForLoadStateOptions { Timeout = 15000 }); }
        catch { }
        try { await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 8000 }); }
        catch { /* NetworkIdleに達しなくても続行 */ }
    }

    private async Task CloseCleanlyAsync()
    {
        try { if (_context != null) await _context.CloseAsync(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseCleanlyAsync();
        _playwright?.Dispose();
    }
}
