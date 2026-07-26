using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PurchaseBB;

/// <summary>
/// appsettings.json + コマンドライン引数から読み込む実行設定。
/// CLI は --Key value / --Key=value 形式で任意のプロパティを上書きできる。
/// </summary>
/// <summary>狙う1商品分の設定。Products 配列で複数を同時に狙える(配列順=優先度)。</summary>
public sealed class ProductTarget
{
    public string Url { get; set; } = "";
    /// <summary>URL不明時、一覧ページの商品名にこの文字列(型番など)が含まれる商品を自動で探す。ハイフン/全半角は無視して照合。</summary>
    public string Keyword { get; set; } = "";
    public string Label { get; set; } = "";
    public int Quantity { get; set; } = 1;
    public List<string> OptionPreferences { get; set; } = new();
}

public sealed class AppConfig
{
    /// <summary>複数商品を同時に(3タブ並列で)狙う場合はこちらを使う。配列順が優先度。</summary>
    public List<ProductTarget> Products { get; set; } = new();

    /// <summary>watch(再販監視)モードで見張る商品。空なら Products/ProductUrl を使う。</summary>
    public List<ProductTarget> WatchItems { get; set; } = new();

    /// <summary>watch モードの監視終了時刻(JST)。</summary>
    public string WatchUntilJst { get; set; } = "2026-07-08 15:00:00";

    /// <summary>再販の開始時刻が分かっている場合に指定(JST)。watch がこの時刻ちょうどに全商品へ同時カート投入(バースト)する。空なら無効。</summary>
    public string WatchBurstAtJst { get; set; } = "";

    /// <summary>1商品あたりの巡回間隔(秒)。全商品の巡回はこの間隔内でずらして実行される。</summary>
    public int WatchIntervalSeconds { get; set; } = 15;

    /// <summary>連続するページ読み込みの最小間隔(ms)。サーバ負荷とブロック回避のための下限。</summary>
    public int WatchMinGapMs { get; set; } = 2000;

    // 単一商品指定(後方互換)。Products が空のときに使われる。
    public string ProductUrl { get; set; } = "";
    public string ListUrl { get; set; } = "https://www.shop-shimamura.com/disp/itemlist/?q=ベイブレード&b=birthday";
    public string TargetTimeJst { get; set; } = "2026-07-08 12:00:00";
    public int Quantity { get; set; } = 1;
    public List<string> OptionPreferences { get; set; } = new();
    public string BrowserChannel { get; set; } = "msedge";
    public bool Headless { get; set; } = false;
    public bool AutoInstallBrowser { get; set; } = true; // Edge/Chrome不在時にChromiumを自動DL
    public string UserDataDir { get; set; } = "";
    public int PreOpenLeadSeconds { get; set; } = 300;
    public int KeepWarmReloadSeconds { get; set; } = 300; // 常駐中にタブを再読込する間隔(秒)。0で無効
    public int FinalReloadSeconds { get; set; } = 20;
    public int FireOffsetMs { get; set; } = 0;
    public int RetryIntervalMs { get; set; } = 700;
    public int MaxAttempts { get; set; } = 20;
    public string NtpServer { get; set; } = "ntp.nict.jp";
    public bool UseServerTimeCheck { get; set; } = true;
    public bool GoToCartOnSuccess { get; set; } = true;
    public bool BeepOnSuccess { get; set; } = true;

    /// <summary>JST の発売時刻を UTC の絶対時刻に変換したもの。</summary>
    [JsonIgnore]
    public DateTime TargetUtc { get; private set; }

    /// <summary>watch モードの監視終了時刻(UTC)。</summary>
    [JsonIgnore]
    public DateTime WatchUntilUtc { get; private set; }

    /// <summary>再販バースト時刻(UTC)。未指定なら null。</summary>
    [JsonIgnore]
    public DateTime? WatchBurstUtc { get; private set; }

    /// <summary>実際に使用するブラウザプロファイルの保存先。</summary>
    [JsonIgnore]
    public string ResolvedUserDataDir { get; private set; } = "";

    /// <summary>
    /// 実際に狙う商品リスト。Products があればそれを、無ければ ProductUrl から1件を合成して返す。
    /// URL が空のものは除外。配列順=優先度。
    /// </summary>
    [JsonIgnore]
    public List<ProductTarget> EffectiveProducts
    {
        get
        {
            var list = Products
                .Where(p => !string.IsNullOrWhiteSpace(p.Url))
                .ToList();
            if (list.Count == 0 && !string.IsNullOrWhiteSpace(ProductUrl))
            {
                list.Add(new ProductTarget
                {
                    Url = ProductUrl,
                    Quantity = Quantity,
                    OptionPreferences = OptionPreferences,
                });
            }
            // ラベル未設定なら item 番号から補完
            foreach (var p in list)
                if (string.IsNullOrWhiteSpace(p.Label))
                    p.Label = ExtractItemId(p.Url);
            return list;
        }
    }

    /// <summary>
    /// watch モードで監視する商品リスト。WatchItems があればそれを、無ければ EffectiveProducts を使う。
    /// URL/Keyword とも空のものは除外。ラベル未設定なら Keyword か item 番号から補完。
    /// </summary>
    [JsonIgnore]
    public List<ProductTarget> EffectiveWatchItems
    {
        get
        {
            var list = WatchItems
                .Where(p => !string.IsNullOrWhiteSpace(p.Url) || !string.IsNullOrWhiteSpace(p.Keyword))
                .ToList();
            if (list.Count == 0) list = EffectiveProducts;
            foreach (var p in list)
                if (string.IsNullOrWhiteSpace(p.Label))
                    p.Label = !string.IsNullOrWhiteSpace(p.Keyword) ? p.Keyword : ExtractItemId(p.Url);
            return list;
        }
    }

    public static string ExtractItemId(string url)
    {
        var m = System.Text.RegularExpressions.Regex.Match(url, @"/item/(\d+)");
        return m.Success ? m.Groups[1].Value : url;
    }

    private static readonly TimeSpan JstOffset = TimeSpan.FromHours(9); // JSTは常にUTC+9(サマータイム無し)

    public static AppConfig Load(string[] cliArgs)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        AppConfig cfg;
        if (File.Exists(path))
        {
            var json = File.ReadAllText(path);
            var opts = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            };
            cfg = JsonSerializer.Deserialize<AppConfig>(json, opts) ?? new AppConfig();
        }
        else
        {
            cfg = new AppConfig();
            Console.WriteLine($"[設定] appsettings.json が見つかりません({path})。既定値で続行します。");
        }

        cfg.ApplyCliOverrides(cliArgs);
        cfg.ComputeDerived();
        return cfg;
    }

    private void ApplyCliOverrides(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--")) continue;

            string key;
            string? value;
            var eq = a.IndexOf('=');
            if (eq >= 0)
            {
                key = a.Substring(2, eq - 2);
                value = a[(eq + 1)..];
            }
            else
            {
                key = a[2..];
                // 次のトークンが値（次が --xxx でなければ）
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                {
                    value = args[++i];
                }
                else
                {
                    value = "true"; // フラグ指定
                }
            }

            SetByName(key, value);
        }
    }

    private void SetByName(string key, string? value)
    {
        if (value is null) return;
        switch (key.ToLowerInvariant())
        {
            case "producturl": ProductUrl = value; Products = new(); break; // 単一指定はProductsを上書き
            case "listurl": ListUrl = value; break;
            case "targettimejst":
            case "at": TargetTimeJst = value; break;
            case "watchuntiljst":
            case "until": WatchUntilJst = value; break;
            case "watchburstatjst":
            case "burst": WatchBurstAtJst = value; break;
            case "watchintervalseconds":
            case "interval": if (int.TryParse(value, out var wi)) WatchIntervalSeconds = wi; break;
            case "watchmingapms": if (int.TryParse(value, out var wg)) WatchMinGapMs = wg; break;
            case "quantity": if (int.TryParse(value, out var q)) Quantity = q; break;
            case "optionpreferences": OptionPreferences = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(); break;
            case "browserchannel":
            case "channel": BrowserChannel = value; break;
            case "headless": Headless = ParseBool(value); break;
            case "autoinstallbrowser": AutoInstallBrowser = ParseBool(value); break;
            case "userdatadir": UserDataDir = value; break;
            case "preopenleadseconds": if (int.TryParse(value, out var p)) PreOpenLeadSeconds = p; break;
            case "keepwarmreloadseconds": if (int.TryParse(value, out var kw)) KeepWarmReloadSeconds = kw; break;
            case "finalreloadseconds": if (int.TryParse(value, out var fr)) FinalReloadSeconds = fr; break;
            case "fireoffsetms": if (int.TryParse(value, out var fo)) FireOffsetMs = fo; break;
            case "retryintervalms": if (int.TryParse(value, out var ri)) RetryIntervalMs = ri; break;
            case "maxattempts": if (int.TryParse(value, out var ma)) MaxAttempts = ma; break;
            case "ntpserver": NtpServer = value; break;
            case "useservertimecheck": UseServerTimeCheck = ParseBool(value); break;
            case "gotocartonsuccess": GoToCartOnSuccess = ParseBool(value); break;
            case "beeponsuccess": BeepOnSuccess = ParseBool(value); break;
            default:
                Console.WriteLine($"[設定] 不明な引数 --{key} は無視しました。");
                break;
        }
    }

    private static bool ParseBool(string v) =>
        v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("yes", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] JstFormats = { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy/MM/dd HH:mm:ss", "yyyy/MM/dd HH:mm" };

    private void ComputeDerived()
    {
        // JST文字列 -> UTC
        if (DateTime.TryParseExact(TargetTimeJst, JstFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var jst))
        {
            TargetUtc = DateTime.SpecifyKind(jst - JstOffset, DateTimeKind.Utc);
        }
        else
        {
            throw new FormatException($"TargetTimeJst の形式が不正です: '{TargetTimeJst}' (期待: yyyy-MM-dd HH:mm:ss)");
        }

        // 監視終了時刻。"HH:mm" だけの指定は当日(JST)として解釈する。
        if (DateTime.TryParseExact(WatchUntilJst, JstFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wu))
        {
            WatchUntilUtc = DateTime.SpecifyKind(wu - JstOffset, DateTimeKind.Utc);
        }
        else if (TimeSpan.TryParseExact(WatchUntilJst, new[] { @"h\:mm", @"h\:mm\:ss" }, CultureInfo.InvariantCulture, out var tod))
        {
            var todayJst = (DateTime.UtcNow + JstOffset).Date;
            WatchUntilUtc = DateTime.SpecifyKind(todayJst + tod - JstOffset, DateTimeKind.Utc);
        }
        else
        {
            throw new FormatException($"WatchUntilJst の形式が不正です: '{WatchUntilJst}' (期待: yyyy-MM-dd HH:mm:ss または HH:mm)");
        }

        // 再販バースト時刻(任意)。同じく "HH:mm" は当日(JST)扱い。
        if (string.IsNullOrWhiteSpace(WatchBurstAtJst))
        {
            WatchBurstUtc = null;
        }
        else if (DateTime.TryParseExact(WatchBurstAtJst, JstFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wb))
        {
            WatchBurstUtc = DateTime.SpecifyKind(wb - JstOffset, DateTimeKind.Utc);
        }
        else if (TimeSpan.TryParseExact(WatchBurstAtJst, new[] { @"h\:mm", @"h\:mm\:ss" }, CultureInfo.InvariantCulture, out var bt))
        {
            var todayJst = (DateTime.UtcNow + JstOffset).Date;
            WatchBurstUtc = DateTime.SpecifyKind(todayJst + bt - JstOffset, DateTimeKind.Utc);
        }
        else
        {
            throw new FormatException($"WatchBurstAtJst の形式が不正です: '{WatchBurstAtJst}' (期待: yyyy-MM-dd HH:mm:ss または HH:mm)");
        }

        ResolvedUserDataDir = string.IsNullOrWhiteSpace(UserDataDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PurchaseBB", "profile")
            : UserDataDir;
        Directory.CreateDirectory(ResolvedUserDataDir);
    }

    public string DescribeTarget()
    {
        var jst = TargetUtc + JstOffset;
        return $"{jst:yyyy-MM-dd HH:mm:ss} JST (= {TargetUtc:yyyy-MM-dd HH:mm:ss} UTC)";
    }

    public string DescribeWatchUntil()
    {
        var jst = WatchUntilUtc + JstOffset;
        return $"{jst:yyyy-MM-dd HH:mm:ss} JST";
    }
}
