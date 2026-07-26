using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PurchaseBB;

/// <summary>
/// 端末時計は数秒ずれ得るため、NTP と対象サーバの Date ヘッダで補正オフセットを求め、
/// ミリ秒精度で発売時刻まで待機する。
/// </summary>
public sealed class TimeSync
{
    /// <summary>correctedUtc = DateTime.UtcNow + Offset</summary>
    public TimeSpan Offset { get; private set; } = TimeSpan.Zero;
    public string Source { get; private set; } = "local-clock";

    public DateTime CorrectedUtcNow => DateTime.UtcNow + Offset;

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uMilliseconds);

    /// <summary>NTP を第一候補、失敗時はサーバ Date にフォールバックしてオフセットを確定する。</summary>
    public async Task SyncAsync(string ntpServer, bool useServerCheck, string? probeUrl)
    {
        try
        {
            var (off, rtt) = await QueryNtpAsync(ntpServer);
            Offset = off;
            Source = $"NTP {ntpServer} (往復{rtt.TotalMilliseconds:F0}ms)";
            Console.WriteLine($"[時刻] NTP同期: オフセット {off.TotalMilliseconds:+0;-0}ms / {Source}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[時刻] NTP同期に失敗({ex.Message})。サーバDateまたは端末時計にフォールバックします。");
        }

        if (useServerCheck && !string.IsNullOrWhiteSpace(probeUrl))
        {
            try
            {
                var serverOffset = await QueryServerDateOffsetAsync(probeUrl!);
                // NTPが取れていない場合のみ採用。取れている場合は突き合わせログのみ。
                if (Source == "local-clock")
                {
                    Offset = serverOffset;
                    Source = "server Date header";
                    Console.WriteLine($"[時刻] サーバDateで同期: オフセット {serverOffset.TotalMilliseconds:+0;-0}ms");
                }
                else
                {
                    var diff = (serverOffset - Offset).TotalMilliseconds;
                    Console.WriteLine($"[時刻] サーバDate突き合わせ: サーバは端末比 {serverOffset.TotalMilliseconds:+0;-0}ms、NTPとの差 {diff:+0;-0}ms(Date精度は約1秒)");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[時刻] サーバDate取得に失敗({ex.Message})。");
            }
        }

        if (Source == "local-clock")
            Console.WriteLine("[時刻] 警告: 外部同期に失敗。端末時計をそのまま使用します(数秒ずれる可能性)。");
    }

    private static async Task<(TimeSpan offset, TimeSpan rtt)> QueryNtpAsync(string server)
    {
        var request = new byte[48];
        request[0] = 0x1B; // LI=0, VN=3, Mode=3 (client)

        using var udp = new UdpClient();
        udp.Client.ReceiveTimeout = 3000;
        udp.Client.SendTimeout = 3000;

        var addresses = await Dns.GetHostAddressesAsync(server);
        var endpoint = new IPEndPoint(addresses[0], 123);
        udp.Connect(endpoint);

        var sw = Stopwatch.StartNew();
        var t1 = DateTime.UtcNow;
        await udp.SendAsync(request, request.Length);

        var receiveTask = udp.ReceiveAsync();
        if (await Task.WhenAny(receiveTask, Task.Delay(3000)) != receiveTask)
            throw new TimeoutException("NTP応答タイムアウト");

        var response = receiveTask.Result.Buffer;
        var t4 = DateTime.UtcNow;
        sw.Stop();

        if (response.Length < 48) throw new InvalidOperationException("NTP応答が不正");

        // Receive Timestamp = offset 32, Transmit Timestamp = offset 40
        var t2 = ParseNtpTimestamp(response, 32);
        var t3 = ParseNtpTimestamp(response, 40);

        // 標準的なNTPオフセット式: ((T2 - T1) + (T3 - T4)) / 2
        var offset = ((t2 - t1) + (t3 - t4)) / 2;
        var rtt = (t4 - t1) - (t3 - t2);
        return (offset, rtt);
    }

    private static DateTime ParseNtpTimestamp(byte[] buf, int offset)
    {
        ulong intPart = ((ulong)buf[offset] << 24) | ((ulong)buf[offset + 1] << 16) | ((ulong)buf[offset + 2] << 8) | buf[offset + 3];
        ulong fracPart = ((ulong)buf[offset + 4] << 24) | ((ulong)buf[offset + 5] << 16) | ((ulong)buf[offset + 6] << 8) | buf[offset + 7];
        double milliseconds = intPart * 1000.0 + (fracPart * 1000.0 / 0x100000000L);
        // NTPエポックは1900-01-01
        var ntpEpoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return ntpEpoch.AddMilliseconds(milliseconds);
    }

    private static async Task<TimeSpan> QueryServerDateOffsetAsync(string url)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        // 実ブラウザ風ヘッダ(素のリクエストはAkamaiに403されるが、403でもDateヘッダは返る)
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/125.0.0.0 Safari/537.36 Edg/125.0.0.0");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br");

        var before = DateTime.UtcNow;
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        var after = DateTime.UtcNow;

        if (resp.Headers.Date is not DateTimeOffset date)
            throw new InvalidOperationException("Dateヘッダなし");

        // 応答受信の中間時点を端末側の対応時刻とみなす
        var localMid = before + (after - before) / 2;
        return date.UtcDateTime - localMid;
    }

    /// <summary>
    /// 補正時刻が targetUtc(+fireOffset) に達するまで待機。
    /// 直前 200ms は Stopwatch でスピン待ちし、winmm のタイマ分解能を 1ms に上げて精度を確保する。
    /// </summary>
    public async Task WaitUntilAsync(DateTime targetUtc, int fireOffsetMs, CancellationToken ct = default)
    {
        var effectiveTarget = targetUtc.AddMilliseconds(fireOffsetMs);

        // アンカー: 現時点の補正時刻とStopwatchを固定し、以後はStopwatch経過で補正時刻を算出(UtcNowの粒度に依存しない)
        var anchorCorrected = CorrectedUtcNow;
        var sw = Stopwatch.StartNew();

        DateTime Now() => anchorCorrected + sw.Elapsed;

        // 粗い待機
        while (true)
        {
            var remaining = effectiveTarget - Now();
            if (remaining <= TimeSpan.FromMilliseconds(250)) break;

            if (remaining > TimeSpan.FromSeconds(2))
            {
                var chunk = remaining - TimeSpan.FromSeconds(1);
                await Task.Delay(chunk > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : chunk, ct);
            }
            else
            {
                await Task.Delay(20, ct);
            }
        }

        // 直前はスピン待ち(1msタイマ分解能を要求)
        TimeBeginPeriod(1);
        try
        {
            var spin = new SpinWait();
            while (Now() < effectiveTarget)
            {
                ct.ThrowIfCancellationRequested();
                spin.SpinOnce();
                if (spin.NextSpinWillYield) spin = new SpinWait();
            }
        }
        finally
        {
            TimeEndPeriod(1);
        }
    }
}
