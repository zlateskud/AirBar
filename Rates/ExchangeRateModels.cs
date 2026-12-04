using System;
using System.Collections.Generic;

namespace AirBar.Rates;

/// <summary>One bank or exchange office on curs.md, with its [buy, sell] rate per currency code.</summary>
internal sealed record ExchangeOffice(string Name, bool IsBank, Dictionary<string, decimal[]> BuySellByCurrency);

/// <summary>Every office's rates on one day, as curs.md lists them.</summary>
internal sealed record ExchangeDay(DateOnly Date, List<ExchangeOffice> Offices);

/// <summary>BNM's official rate per currency code (lei for one unit) for one day.</summary>
internal sealed record OfficialRates(DateOnly Date, Dictionary<string, decimal> RateByCurrency);

/// <summary>One office's offer for the chosen currency, as the popup lists it.</summary>
internal sealed record OfficeOffer(string Name, bool IsBank, decimal Rate);

/// <summary>
/// One office's two rates for the chosen currency, as on its exchange board, with its own change since yesterday
/// (never one office compared with another, so the smaller-is-cumpărare, bigger-is-vânzare rule always holds).
/// </summary>
internal sealed record OfficeRates(string Name, bool IsBank, decimal Buy, decimal Sell, decimal? BuyChange, decimal? SellChange);

/// <summary>The best rate of the day on one side (what you pay, or what you get), and who offers it.</summary>
internal sealed record BestOffer(decimal Rate, string OfficeName, int OtherOfficesAtSameRate, decimal? NextBestRate);

internal enum ForecastKind
{
    /// <summary>No signal worth showing.</summary>
    None,

    /// <summary>Morning: banks' typical rate tends to keep yesterday's direction (a weak hint).</summary>
    Lean,

    /// <summary>BNM has published tomorrow's official rate.</summary>
    Likely,
}

/// <summary>Which way banks' typical rate is expected to go tomorrow, and how often that signal was right in testing.</summary>
internal sealed record RatesForecast(int Direction, ForecastKind Kind, int RightPercent, string Reason);

/// <summary>How AirBar's own past forecasts turned out.</summary>
internal sealed record ForecastScore(int RightCount, int JudgedCount);

/// <summary>One day on the popup's chart.</summary>
internal sealed record RatesHistoryPoint(string Date, decimal? CheapestSell, decimal? TypicalBankSell, decimal? Official);

/// <summary>Everything the rates tile and its popup show for the chosen currency.</summary>
internal sealed record RatesSnapshot(
    string Currency,
    IReadOnlyList<string> Currencies,
    bool IsBanksOnly,
    bool IsLoading,
    string? ProblemText,
    DateTimeOffset? UpdatedAt,
    string TodayLabel,
    string TomorrowLabel,
    string NextDayName,
    int Decimals,
    BestOffer? Pay,
    BestOffer? Get,
    decimal? PayChange,
    decimal? GetChange,
    decimal? TypicalBankSell,
    decimal? TypicalBankSellChange,
    decimal? OfficialToday,
    decimal? OfficialTodayChange,
    decimal? OfficialTomorrow,
    decimal? OfficialTomorrowChange,
    RatesForecast Forecast,
    ForecastScore Score,
    IReadOnlyList<RatesHistoryPoint> History,
    IReadOnlyList<OfficeOffer> CheapestSellers,
    IReadOnlyList<OfficeOffer> BestBuyers,
    int OfficeCount,
    OfficeRates? ShownOffice,
    bool IsMyOfficeShown,
    string? MyOfficeName,
    string? BestOfficeName,
    IReadOnlyList<OfficeRates> BoardOffices,
    IReadOnlyList<OfficeRates> AllOffices);
