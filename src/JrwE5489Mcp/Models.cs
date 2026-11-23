namespace JrwE5489Mcp;

public enum TimeType { Departure, Arrival }

/// <summary>
/// 列車の検索条件。DateTime は日本時間で、分は 5 分単位に切り捨てて送る。
/// ShinkansenTrain は「新幹線を利用」の列車の絞り込み（フォームの inputSinkansenTrain）。
/// </summary>
public sealed record SearchQuery(
    string From,
    string To,
    DateTime DateTime,
    TimeType TimeType = TimeType.Departure,
    bool UseShinkansen = true,
    bool UseLimitedExpress = true,
    bool DirectOnly = false,
    string ShinkansenTrain = "0001")
{
    /// <summary>キャッシュのキー。</summary>
    public string Key => string.Join("|", From, To, DateTime.ToString("yyyyMMddHHmm"), TimeType,
        UseShinkansen, UseLimitedExpress, DirectOnly, ShinkansenTrain);
}

/// <summary>「経路・設備・きっぷの選択」ページ 1 枚分。Tickets は表の列（きっぷの種類）。</summary>
public sealed record GoodsPage(
    string? DateText,
    IReadOnlyList<TicketKind> Tickets,
    IReadOnlyList<Route> Routes,
    IReadOnlyList<string> Notices);

/// <summary>きっぷの種類。Tags は「本人確認必須」「年齢条件あり」「ポイント」「限定商品」など。</summary>
public sealed record TicketKind(string Name, IReadOnlyList<string> Tags);

public sealed record Route(
    int Number,
    string Departure,
    string Arrival,
    string? Duration,
    IReadOnlyList<Leg> Legs,
    IReadOnlyList<SeatFares> Seats,
    IReadOnlyList<string> Notes);

/// <summary>乗る列車 1 本分。時刻は "HH:mm"。</summary>
public sealed record Leg(string Train, string From, string? Departure, string To, string? Arrival);

/// <summary>設備（普通車指定席・グリーン車指定席・自由席など）ごとの、きっぷの種類別の価格。</summary>
public sealed record SeatFares(string Seat, IReadOnlyList<Fare> Fares);

/// <summary>Availability は「あり」「わずか」「なし」など。案内できないときは null。</summary>
public sealed record Fare(string Ticket, int? Adult, int? Child, string? Availability);
