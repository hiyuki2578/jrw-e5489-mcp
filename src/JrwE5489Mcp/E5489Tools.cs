using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace JrwE5489Mcp;

[McpServerToolType]
public sealed class E5489Tools(E5489Client client)
{
    [McpServerTool(Name = "search_stations", ReadOnly = true, Idempotent = true)]
    [Description("""
        e5489（JR西日本のネット予約）の駅名の入力補完で、JR の駅名を調べる。かな・ローマ字でも引ける（例: はかた, hakata）。
        search_trains は「博多」→「博多（福岡県）」のように一意に決まる駅名なら自動で直すので、
        候補が複数ある（大分 → 大分 / 大分大学前 / 筑前大分 は完全一致の「大分」になる）など、駅名が決まらないと言われたときに使う。
        """)]
    public async Task<object> SearchStations(
        [Description("駅名の一部（例: 博多, くまもと, shin-osaka）")] string query,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new McpException("query を指定してください。");
        var stations = await client.SuggestStationsAsync(query.Trim(), ct);
        return new
        {
            stations,
            note = stations.Count == 0
                ? "一致する駅がありません。表記を変えて検索してください。"
                : "返した駅名はそのまま search_trains の from / to に使える。",
        };
    }

    [McpServerTool(Name = "search_trains", ReadOnly = true, Idempotent = true)]
    [Description("""
        e5489（JR西日本のネット予約）で、新幹線・特急を使う経路と、経路ごと・設備（普通車指定席 / グリーン車指定席 / 自由席など）ごと・
        きっぷの種類ごとのおとな 1 人の価格と空席（あり / わずか / なし）を検索する（ログイン不要。予約・購入はしない）。
        山陽・九州・西九州・北陸新幹線と、JR西日本・JR九州・JR四国などの在来線特急（ソニック、かもめ、ハウステンボス、やくも、サンダーバードなど）が対象。
        価格は乗車券込み（「通常のきっぷ」は乗車券＋特急券の合計で割引なし）。きっぷの種類は e5489 で買えるものだけで、
        区間によって「65+割」「U22割」「WESTERポイント特典きっぷ」「株主等優待割引」などの列が増える。

        JR九州のネット限定割引（九州ネットきっぷ・九州ネット早特3/7・かもめネットきっぷなど）は JR九州のネット予約でしか買えず、ここには出ない。
        九州内の区間は、それらの割引があり得ることを利用者に添えて伝える（JR九州ネット予約: https://train.yoyaku.jrkyushu.co.jp/ ）。
        エクスプレス予約・スマートEX の価格も出ない。

        1 ページは 3 経路なので、もっと後の列車まで見たいときは pages を増やすか time をずらす。
        例: 「12/10 9 時ごろ博多から熊本」→ from="博多", to="熊本", date="2026-12-10", time="09:00"
        結果を利用者に示すときは、予約は e5489（url）など公式のサイトで行うよう案内すること。
        """)]
    public async Task<object> SearchTrains(
        [Description("乗車駅（例: 博多, 新大阪）")] string from,
        [Description("降車駅（例: 熊本, 大分）")] string to,
        [Description("日付 (YYYY-MM-DD)。今日から 1 か月先まで。省略時は今日（日本時間）")] string? date = null,
        [Description("時刻 (HH:MM, 24 時間制)。5 分単位に切り捨てる。省略時は現在時刻（日本時間）")] string? time = null,
        [Description("時刻の意味: departure=出発（既定）, arrival=到着")] string time_type = "departure",
        [Description("新幹線を使う")] bool use_shinkansen = true,
        [Description("特急・急行／快速を使う（在来線の特急）")] bool use_limited_express = true,
        [Description("新幹線の列車の絞り込み: any=指定しない（既定）, no_nozomi_mizuho=さくら・ひかり・こだま, hikari_kodama=ひかり・こだま, kodama=こだま, hakutaka_tsurugi=はくたか・つるぎ")]
        string shinkansen_train = "any",
        [Description("乗り換えなし（直通列車のみ）で検索する")] bool direct_only = false,
        [Description("こどもの価格も返す")] bool include_child_fare = false,
        [Description("取得するページ数（「後の列車を検索」をたどる回数 + 1）。1〜3")] int pages = 1,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(from)) throw new McpException("from（乗車駅）を指定してください。");
        if (string.IsNullOrWhiteSpace(to)) throw new McpException("to（降車駅）を指定してください。");
        if (pages is < 1 or > 3) throw new McpException("pages は 1〜3 で指定してください。");
        if (!use_shinkansen && !use_limited_express) throw new McpException("use_shinkansen と use_limited_express の少なくとも一方を true にしてください。");

        var now = E5489Client.NowJst();
        var d = DateOnly.FromDateTime(now);
        if (!string.IsNullOrWhiteSpace(date) &&
            !DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
            throw new McpException("date は YYYY-MM-DD 形式で指定してください。");
        var t = new TimeOnly(now.Hour, now.Minute);
        if (!string.IsNullOrWhiteSpace(time) &&
            !TimeOnly.TryParseExact(time.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
            throw new McpException("time は HH:MM 形式（24 時間制）で指定してください。");

        var query = new SearchQuery(
            from.Trim(), to.Trim(), d.ToDateTime(t),
            ParseOption(time_type, "time_type", new Dictionary<string, TimeType>
            {
                ["departure"] = TimeType.Departure,
                ["arrival"] = TimeType.Arrival,
            }),
            use_shinkansen, use_limited_express, direct_only,
            ParseOption(shinkansen_train, "shinkansen_train", new Dictionary<string, string>
            {
                ["any"] = "0001",
                ["no_nozomi_mizuho"] = "0002",
                ["hikari_kodama"] = "0003",
                ["kodama"] = "0004",
                ["hakutaka_tsurugi"] = "0005",
            }));

        var (fromName, toName, results) = await client.SearchAsync(query, pages, ct);
        // ページ送りすると前のページの最後の経路がもう一度出ることがある
        var routes = results.SelectMany(p => p.Routes)
            .DistinctBy(r => (r.Departure, r.Arrival, string.Join("/", r.Legs.Select(l => l.Train))))
            .ToList();
        var tickets = results.SelectMany(p => p.Tickets).DistinctBy(k => k.Name).ToList();

        return new
        {
            from = fromName,
            to = toName,
            date = results[0].DateText,
            notices = results[0].Notices.Count > 0 ? results[0].Notices : null,
            tickets = tickets.Select(k => new { name = E5489Client.ToHalfWidth(k.Name), tags = k.Tags.Count > 0 ? k.Tags : null }),
            routes = routes.Select(r => new
            {
                departure = r.Departure,
                arrival = r.Arrival,
                arrival_next_day = string.CompareOrdinal(r.Arrival, r.Departure) < 0 && r.Arrival.Length > 0 ? true : (bool?)null,
                duration = r.Duration,
                transfers = Math.Max(0, r.Legs.Count - 1),
                route = string.Join(" → ", r.Legs.Select(l => $"{l.From} [{E5489Client.ToHalfWidth(l.Train)}]").Append(r.Legs.LastOrDefault()?.To ?? "")),
                legs = r.Legs.Select(l => new
                {
                    train = E5489Client.ToHalfWidth(l.Train),
                    from = l.From,
                    departure = l.Departure,
                    to = l.To,
                    arrival = l.Arrival,
                }),
                fares = r.Seats.ToDictionary(
                    s => s.Seat,
                    s => s.Fares.Select(f => new
                    {
                        ticket = E5489Client.ToHalfWidth(f.Ticket),
                        adult = f.Adult,
                        child = include_child_fare ? f.Child : null,
                        availability = f.Availability,
                    })),
                notes = r.Notes.Count > 0 ? r.Notes : null,
            }),
            url = E5489Client.TopUrl,
            note = routes.Count == 0
                ? "経路が見つかりませんでした。日時や条件を変えて検索してください。"
                : "時刻は日本時間。fares は設備ごとの、きっぷの種類別のおとな 1 人の価格（円、乗車券込み）と空席（あり / わずか / なし）。"
                  + "設定のない設備・きっぷは載せていない。tickets の tags が「ポイント」のきっぷは、表示の価格に加えて WESTER ポイントが要る"
                  + "（価格 0 円はポイントだけで買える特典きっぷ）。「本人確認必須」「年齢条件あり」のきっぷは WESTER 会員の条件を満たす人だけが買える。"
                  + "JR九州のネット限定割引（九州ネットきっぷ・ネット早特など）、エクスプレス予約・スマートEX の価格は含まない。",
        };
    }

    private static T ParseOption<T>(string value, string name, Dictionary<string, T> options)
    {
        if (options.TryGetValue(value.Trim().ToLowerInvariant(), out var v)) return v;
        throw new McpException($"{name} は {string.Join(" / ", options.Keys)} のいずれかで指定してください。");
    }
}
