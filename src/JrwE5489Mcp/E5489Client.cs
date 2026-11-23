using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace JrwE5489Mcp;

/// <summary>
/// JR西日本のネット予約 e5489（e5489.jr-odekake.net）の「新規予約」をログインせずにたどって、
/// 「経路・設備・きっぷの選択」ページ（経路ごと・設備ごと・きっぷの種類ごとの価格と空席）を読むクライアント。
/// 検索の状態はサーバー側のセッション（Cookie）にあり、途中の画面の URL を直接開くとエラーになるので、
/// 問い合わせごとに新しいセッションでトップページから順に画面をたどる。予約の手前（人数・座席の選択）には進まない。
/// </summary>
public sealed partial class E5489Client(ILogger<E5489Client> logger)
{
    public const string BaseUrl = "https://e5489.jr-odekake.net/";
    public const string TopUrl = BaseUrl + "e5489/cspc/CBTopMenuPC";

    private const string UserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";

    // 1 回の問い合わせで 5〜7 ページをたどるので、セッションは 1 つずつ順に流す。
    // 前のセッションから間をあけずに検索を送ると「混雑中です」のエラー画面になりやすいので、最低 3 秒あける
    private static readonly SemaphoreSlim Throttle = new(1);
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(3);
    private static DateTime _lastSessionAt = DateTime.MinValue;
    private const string BusyCode = "【20100801】";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);
    private static readonly HtmlParser Parser = new();
    private static readonly TimeZoneInfo Jst = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    private readonly ConcurrentDictionary<string, (DateTime FetchedAt, object Value)> _cache = new();

    public static DateTime NowJst() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Jst).DateTime;

    // ---- 駅名の候補 ----

    /// <summary>「駅名を入力」欄の入力補完。かな・ローマ字でも引ける（博多 → 博多（福岡県））。</summary>
    public Task<IReadOnlyList<string>> SuggestStationsAsync(string value, CancellationToken ct) =>
        CachedAsync("suggest|" + value, async () =>
        {
            await WaitIntervalAsync(ct);
            using var s = new Session(logger);
            await OpenEntryAsync(s, ct);
            return await SuggestAsync(s, value, ct);
        }, ct);

    private static async Task<IReadOnlyList<string>> SuggestAsync(Session s, string value, CancellationToken ct)
    {
        var qs = string.Join("&", new Dictionary<string, string>
        {
            ["situationCode"] = "01",
            ["screenId"] = "CP0120",
            ["businessType"] = "99",
            ["q"] = value,
            ["limit"] = "20",
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        }.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        var body = await s.XhrAsync("e5489/cspc/CBAjax?" + qs, ct);
        // jquery.autocomplete の形式: 1 行 1 件、列は | 区切り
        return body.Split('\n').Select(l => l.Split('|')[0].Trim()).Where(l => l.Length > 0).Distinct().ToList();
    }

    /// <summary>
    /// 入力された駅名を e5489 の駅名に確定する。候補に完全一致があればそれ、「博多」→「博多（福岡県）」のように
    /// 括弧の前が一致する候補が 1 つならそれ、候補が 1 つだけならそれを使う。決まらなければ候補を添えてエラーにする。
    /// </summary>
    private static async Task<string> ResolveStationAsync(Session s, string name, CancellationToken ct)
    {
        var candidates = await SuggestAsync(s, name, ct);
        if (candidates.Contains(name)) return name;
        var prefixed = candidates.Where(c => c.StartsWith(name + "（", StringComparison.Ordinal)).ToList();
        if (prefixed.Count == 1) return prefixed[0];
        if (candidates.Count == 1) return candidates[0];
        throw new McpException(candidates.Count == 0
            ? $"「{name}」に該当する駅が e5489 にありません。JR の駅名を日本語で指定してください。"
            : $"「{name}」は駅名が決まりません。候補: {string.Join("、", candidates.Take(15))}");
    }

    // ---- 経路・設備・きっぷの選択 ----

    /// <summary>条件を送って「経路・設備・きっぷの選択」ページを pages ページ分（「後の列車を検索」をたどって）取得する。</summary>
    public Task<(string From, string To, IReadOnlyList<GoodsPage> Pages)> SearchAsync(SearchQuery q, int pages, CancellationToken ct) =>
        CachedAsync($"search|{q.Key}|{pages}", () => RetryIfBusyAsync(() => SearchOnceAsync(q, pages, ct), ct), ct);

    private async Task<(string From, string To, IReadOnlyList<GoodsPage> Pages)> SearchOnceAsync(SearchQuery q, int pages, CancellationToken ct)
    {
        await WaitIntervalAsync(ct);
        using var s = new Session(logger);
        var entry = await OpenEntryAsync(s, ct);

        // 日付の選択肢（今日から 1 か月先まで）にない日は検索できない
        var dateSelect = entry.Doc.QuerySelector("select[name=inputDate]");
        var date = q.DateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var dates = dateSelect?.QuerySelectorAll("option").Select(o => o.GetAttribute("value")).OfType<string>().ToList() ?? [];
        if (dates.Count > 0 && !dates.Contains(date))
            throw new McpException($"e5489 で検索できる日付は {FormatDate(dates[0])} から {FormatDate(dates[^1])} までです。");

        var from = await ResolveStationAsync(s, q.From, ct);
        var to = await ResolveStationAsync(s, q.To, ct);

        var routePage = await s.SubmitFormAsync(entry, "formMain", new()
        {
            ["inputDepartStName"] = from,
            ["inputUniqueDepartSt"] = "1",
            ["inputArriveStName"] = to,
            ["inputUniqueArriveSt"] = "1",
            ["inputDate"] = date,
            ["inputHour"] = q.DateTime.Hour.ToString("00", CultureInfo.InvariantCulture),
            ["inputMinute"] = (q.DateTime.Minute / 5 * 5).ToString("00", CultureInfo.InvariantCulture),
            ["inputType"] = q.TimeType == TimeType.Arrival ? "1" : "0",
            ["inputSearchType"] = q.DirectOnly ? "1" : "0",
            // ブラウザでは送信時に JS が「新幹線を利用」「特急・急行／快速を利用」のチェックをこの 2 つに写す
            ["inputSinkansen"] = q.UseShinkansen ? "1" : "0",
            ["inputNotSinkansen"] = q.UseLimitedExpress ? "1" : "0",
            ["inputSinkansenTrain"] = q.ShinkansenTrain,
        }, ct);

        // 「経路・設備選択」ページ（空席だけ）から、きっぷの種類ごとの価格が並ぶ表に切り替える
        Page page;
        if (routePage.Doc.QuerySelector("form[name=formRouteGoods]") is not null)
            page = await s.SubmitFormAsync(routePage, "formRouteGoods", null, ct);
        else if (routePage.Doc.QuerySelector("table.select-ticket-table") is not null)
            page = routePage;
        else
            throw new McpException("e5489 の経路検索結果を読み取れませんでした（ページ構成が変わった可能性があります）。"
                                   + (Clean(routePage.Doc.QuerySelector("main")?.TextContent) is { } t ? $"\n{Truncate(t, 300)}" : ""));

        var results = new List<GoodsPage> { ParseGoodsPage(page.Doc) };
        for (var i = 1; i < pages && results[^1].Routes.Count > 0; i++)
        {
            page = await s.SubmitFormAsync(page, "formAfterReSearch", null, ct);
            results.Add(ParseGoodsPage(page.Doc));
        }
        return (from, to, (IReadOnlyList<GoodsPage>)results);
    }

    /// <summary>「混雑中です」（【20100801】）なら、少し待って新しいセッションで 1 回だけやり直す。</summary>
    private async Task<T> RetryIfBusyAsync<T>(Func<Task<T>> run, CancellationToken ct)
    {
        try
        {
            return await run();
        }
        catch (McpException e) when (e.Message.Contains(BusyCode, StringComparison.Ordinal))
        {
            logger.LogInformation("e5489 が混雑中を返したのでやり直します");
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return await run();
        }
    }

    /// <summary>前のセッションの開始から MinInterval たつまで待つ（Throttle の中で呼ぶ）。</summary>
    private static async Task WaitIntervalAsync(CancellationToken ct)
    {
        var wait = _lastSessionAt + MinInterval - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        _lastSessionAt = DateTime.UtcNow;
    }

    /// <summary>トップ → 新幹線かんたん予約 → 「駅名を入力」タブ（日時・発着駅選択）まで進む。</summary>
    private static async Task<Page> OpenEntryAsync(Session s, CancellationToken ct)
    {
        var top = await s.NavigateAsync(HttpMethod.Get, TopUrl, null, ct);
        var simple = await s.SubmitFormAsync(top, "formTrainSimpleEntry", null, ct);
        var entry = await s.SubmitFormAsync(simple, "formTrainEntry", null, ct);
        if (entry.Doc.QuerySelector("form[name=formMain] input[name=inputDepartStName]") is null)
            throw new McpException("e5489 の「日時・発着駅選択」ページを読み取れませんでした（ページ構成が変わった可能性があります）。");
        return entry;
    }

    private static string FormatDate(string yyyymmdd) =>
        DateOnly.ParseExact(yyyymmdd, "yyyyMMdd", CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ---- ページの解析 ----

    internal static GoodsPage ParseGoodsPage(IDocument doc)
    {
        var table = doc.QuerySelector("table.select-ticket-table");
        if (table is null) return new GoodsPage(null, [], [], Notices(doc));

        // 列見出し: 「設備」の後ろに、きっぷの種類が並ぶ（右端の td は空の詰め物）
        var tickets = table.QuerySelectorAll("thead th[scope=col]")
            .Where(th => th.QuerySelector(".select-ticket-table__ticket-name") is not null)
            .Select(th => new TicketKind(
                Clean(th.QuerySelector(".select-ticket-table__ticket-name")?.TextContent) ?? "",
                th.QuerySelectorAll(".plan-icon-list-2 li").Select(li => Clean(li.TextContent)).OfType<string>().ToList()))
            .ToList();

        var routes = new List<Route>();
        foreach (var body in table.QuerySelectorAll("tbody"))
        {
            var head = body.QuerySelector("th.select-ticket-table__cell-route");
            if (head is null) continue;
            var heading = head.QuerySelector(".select-ticket-table__route-heading");
            var number = ParseInt(ToHalfWidth(Clean(heading?.QuerySelector(".select-ticket-table__route-heading-num")?.TextContent) ?? "")) ?? routes.Count + 1;
            var times = HhmmRegex().Matches(heading?.TextContent ?? "");

            var legs = ParseLegs(head);
            // 経路見出しと列車名以外の文言（「選択不可」など）
            var notes = head.QuerySelectorAll("p, .select-ticket-table__route-note, .route-note")
                .Select(e => Clean(e.TextContent)).OfType<string>().Distinct().ToList();

            var seats = new List<SeatFares>();
            foreach (var row in body.QuerySelectorAll("tr"))
            {
                var seatCell = row.QuerySelector("th.select-ticket-table__cell-car-type");
                var seat = Clean(seatCell?.QuerySelector("img[alt]")?.GetAttribute("alt")) ?? Clean(seatCell?.TextContent);
                if (seat is null) continue;
                var cells = row.Children.Where(c => c.LocalName == "td").ToList();
                var fares = new List<Fare>();
                for (var i = 0; i < cells.Count && i < tickets.Count; i++)
                {
                    if (ParseCell(cells[i]) is not { } cell) continue;
                    fares.Add(cell with { Ticket = tickets[i].Name });
                }
                if (fares.Count > 0) seats.Add(new SeatFares(seat, fares));
            }

            routes.Add(new Route(
                number,
                times.Count > 0 ? times[0].Value : legs.FirstOrDefault()?.Departure ?? "",
                times.Count > 1 ? times[1].Value : legs.LastOrDefault()?.Arrival ?? "",
                Clean(heading?.QuerySelector(".select-ticket-table__route-heading-time")?.TextContent)?.Trim('（', '）', '(', ')'),
                legs, seats, notes));
        }

        var date = Clean(doc.QuerySelector(".select-ticket-table-header__heading")?.TextContent);
        return new GoodsPage(date?.Replace(" ", ""), tickets, routes, Notices(doc));
    }

    /// <summary>
    /// 経路欄の駅と列車。li ごとに「駅名 (HH:MM発)」「駅名 (HH:MM着・HH:MM発)」「駅名 (HH:MM着)」と、
    /// その駅から乗る列車名（div.route-train-list-2__train-name）が並ぶ。
    /// </summary>
    private static List<Leg> ParseLegs(IElement head)
    {
        var stops = head.QuerySelectorAll("ol.route-train-list-2 > li").Select(li =>
        {
            var own = Clean(string.Concat(li.ChildNodes.Where(n => n.NodeType == NodeType.Text).Select(n => n.TextContent))) ?? "";
            var m = StopRegex().Match(own);
            var name = m.Success ? m.Groups[1].Value.Trim() : own;
            var info = m.Success ? m.Groups[2].Value : "";
            var train = li.QuerySelector(".route-train-list-2__train-name") is { } t
                ? Clean(string.Concat(t.ChildNodes.Where(n => n.NodeType == NodeType.Text).Select(n => n.TextContent)))
                : null;
            return (Name: name,
                Arr: ArrRegex().Match(info) is { Success: true } a ? a.Groups[1].Value : null,
                Dep: DepRegex().Match(info) is { Success: true } d ? d.Groups[1].Value : null,
                Train: train);
        }).ToList();

        var legs = new List<Leg>();
        for (var i = 0; i + 1 < stops.Count; i++)
        {
            if (stops[i].Train is not { } train) continue;
            legs.Add(new Leg(train, stops[i].Name, Hhmm(stops[i].Dep), stops[i + 1].Name, Hhmm(stops[i + 1].Arr)));
        }
        return legs;
    }

    /// <summary>
    /// 価格の欄。空席はアイコンの alt（「空席あり」「空席残りわずか」「残席なし」）か、自由席なら文字（「あり」）。
    /// 価格はおとな、括弧内がこども（「-」は設定なし）。「座席の設定なし」や空の欄は null。
    /// </summary>
    private static Fare? ParseCell(IElement td)
    {
        if (td.QuerySelector(".select-ticket-button, a") is not { } button) return null;
        var inner = button.QuerySelector("span") ?? button;
        var status = Clean(inner.QuerySelector("img[alt]")?.GetAttribute("alt"))
                     ?? Clean(inner.QuerySelector(".select-ticket-button__state-text")?.TextContent);
        var adultText = string.Concat(inner.ChildNodes.Where(n => n.NodeType == NodeType.Text).Select(n => n.TextContent));
        var adult = ParseYen(adultText);
        var child = ParseYen(inner.QuerySelector(".select-ticket-button__child-fare")?.TextContent?.Trim('(', ')', ' ', '\n'));
        if (adult is null && status is null) return null;
        return new Fare("", adult, child, NormalizeStatus(status));
    }

    private static string? NormalizeStatus(string? s) => s switch
    {
        null => null,
        "空席あり" => "あり",
        "空席残りわずか" or "残席わずか" => "わずか",
        "残席なし" or "空席なし" => "なし",
        _ => s,
    };

    /// <summary>ページ上部・下部の注意書き（エラーではないお知らせ）。</summary>
    private static List<string> Notices(IDocument doc) =>
        doc.QuerySelectorAll("main ul.info-list > li, main .error-message p:not([class])")
            .Select(e => Clean(e.TextContent)).OfType<string>().Distinct().ToList();

    private static string? Hhmm(string? s) =>
        s is not null && HhmmRegex().Match(s) is { Success: true } m
            ? $"{int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture):00}:{m.Groups[2].Value}"
            : null;

    private static int? ParseYen(string? s)
    {
        var t = s?.Replace(",", "").Replace("円", "").Trim();
        return int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static int? ParseInt(string s) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>全角の英数字・記号を半角に（「のぞみ５号」→「のぞみ5号」、「６５＋割」→「65+割」、「（ＢＯＸ）」→「(BOX)」）。</summary>
    internal static string ToHalfWidth(string s) =>
        new(s.Select(c => c is >= '！' and <= '～' ? (char)(c - '！' + '!') : c == '　' ? ' ' : c).ToArray());

    internal static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = SpacesRegex().Replace(s.Replace(' ', ' '), " ").Trim();
        return t.Length == 0 ? null : t;
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    [GeneratedRegex(@"(\d{1,2}):(\d{2})")]
    private static partial Regex HhmmRegex();

    [GeneratedRegex(@"^(.*?)\s*\(([^)]*)\)\s*$")]
    private static partial Regex StopRegex();

    [GeneratedRegex(@"(\d{1,2}:\d{2})着")]
    private static partial Regex ArrRegex();

    [GeneratedRegex(@"(\d{1,2}:\d{2})発")]
    private static partial Regex DepRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacesRegex();

    // ---- キャッシュと順番待ち ----

    private async Task<T> CachedAsync<T>(string key, Func<Task<T>> fetch, CancellationToken ct)
    {
        if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.FetchedAt < CacheTtl) return (T)hit.Value;
        await Throttle.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out hit) && DateTime.UtcNow - hit.FetchedAt < CacheTtl) return (T)hit.Value;
            var value = await fetch();
            _cache[key] = (DateTime.UtcNow, value!);
            foreach (var old in _cache.Where(kv => DateTime.UtcNow - kv.Value.FetchedAt >= CacheTtl).Select(kv => kv.Key).ToList())
                _cache.TryRemove(old, out _);
            return value;
        }
        finally
        {
            Throttle.Release();
        }
    }

    // ---- HTTP ----

    private sealed record Page(string Url, IDocument Doc);

    private sealed class Session : IDisposable
    {
        private readonly HttpClient _http;
        private readonly ILogger _logger;
        private string? _referer;

        public Session(ILogger logger)
        {
            _logger = logger;
            _http = new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                CookieContainer = new CookieContainer(),
                UseCookies = true,
                AllowAutoRedirect = true,
            })
            {
                BaseAddress = new Uri(BaseUrl),
                Timeout = TimeSpan.FromSeconds(30),
            };
            var h = _http.DefaultRequestHeaders;
            h.TryAddWithoutValidation("User-Agent", UserAgent);
            h.TryAddWithoutValidation("Accept-Language", "ja,en-US;q=0.9,en;q=0.8");
        }

        public void Dispose() => _http.Dispose();

        /// <summary>ページの遷移（リンク・フォーム送信）。エラー画面（「ご案内」）なら、その文言で例外にする。</summary>
        public async Task<Page> NavigateAsync(HttpMethod method, string url, IEnumerable<KeyValuePair<string, string>>? form, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(method, url);
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            if (_referer is not null) req.Headers.TryAddWithoutValidation("Referer", _referer);
            if (form is not null)
            {
                // Origin がない POST は「混雑中です」のエラー画面になる
                req.Headers.TryAddWithoutValidation("Origin", BaseUrl.TrimEnd('/'));
                req.Content = new FormUrlEncodedContent(form);
            }

            using var res = await _http.SendAsync(req, ct);
            var finalUrl = res.RequestMessage?.RequestUri?.AbsoluteUri ?? url;
            EnsureSuccess(res, finalUrl);
            var html = await res.Content.ReadAsStringAsync(ct);
            _referer = finalUrl;
            var doc = await Parser.ParseDocumentAsync(html, ct);
            ThrowIfErrorPage(doc);
            return new Page(finalUrl, doc);
        }

        /// <summary>入力補完（jQuery の $.ajax と同じヘッダで送る）。</summary>
        public async Task<string> XhrAsync(string pathAndQuery, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
            req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            if (_referer is not null) req.Headers.TryAddWithoutValidation("Referer", _referer);
            using var res = await _http.SendAsync(req, ct);
            EnsureSuccess(res, pathAndQuery);
            return await res.Content.ReadAsStringAsync(ct);
        }

        /// <summary>ページ上のフォームを、ブラウザが送るのと同じ内容（hidden・選択中の項目）で送る。</summary>
        public Task<Page> SubmitFormAsync(Page page, string name, Dictionary<string, string>? overrides, CancellationToken ct)
        {
            var form = page.Doc.QuerySelector($"form[name=\"{name}\"]") as IHtmlFormElement
                ?? throw new McpException($"e5489 のページにフォーム {name} がありません（ページ構成が変わった可能性があります）。");
            var values = new List<KeyValuePair<string, string>>();
            foreach (var el in form.QuerySelectorAll("input[name], select[name]"))
            {
                switch (el)
                {
                    case IHtmlInputElement input:
                        if (input.Type is "radio" or "checkbox" && !input.IsChecked) continue;
                        if (input.IsDisabled) continue;
                        values.Add(new(input.Name!, input.Value));
                        break;
                    case IHtmlSelectElement select:
                        var selected = select.Options.FirstOrDefault(o => o.IsSelected) ?? select.Options.FirstOrDefault();
                        values.Add(new(select.Name!, selected?.Value ?? ""));
                        break;
                }
            }
            if (overrides is not null)
            {
                values.RemoveAll(kv => overrides.ContainsKey(kv.Key));
                values.AddRange(overrides);
            }
            var action = new Uri(new Uri(page.Url), form.GetAttribute("action") ?? "").AbsoluteUri;
            return NavigateAsync(HttpMethod.Post, action, values, ct);
        }

        private static void ThrowIfErrorPage(IDocument doc)
        {
            if (doc.QuerySelector("main .error-message") is not { } error) return;
            // 1 段落目は「下記内容をご確認のうえ…」の前置き
            var lines = error.QuerySelectorAll("p").Where(p => p.ClassList.Length == 0)
                .Select(p => Clean(p.TextContent)).OfType<string>().ToList();
            if (lines.Count == 0 && Clean(error.TextContent) is { } all) lines.Add(all);
            throw new McpException("e5489 でエラーになりました: " + string.Join(" ", lines));
        }

        private void EnsureSuccess(HttpResponseMessage res, string url)
        {
            if (res.IsSuccessStatusCode) return;
            _logger.LogWarning("{Url} が {Status} を返しました", url, (int)res.StatusCode);
            throw new McpException(res.StatusCode == HttpStatusCode.Forbidden
                ? "e5489 にアクセスを拒否されました（HTTP 403）。時間をおいて試してください。"
                : $"e5489 への問い合わせに失敗しました（HTTP {(int)res.StatusCode}）。");
        }
    }
}
