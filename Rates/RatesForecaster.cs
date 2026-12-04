using System;
using System.Collections.Generic;
using System.Linq;

namespace AirBar.Rates;

/// <summary>One currency on one day: the best offers on each side and banks' typical (median) selling rate.</summary>
internal sealed record CurrencyDay(
    IReadOnlyList<OfficeOffer> CheapestSellers,
    IReadOnlyList<OfficeOffer> BestBuyers,
    decimal? TypicalBankSell,
    int OfficeCount)
{
    public decimal? CheapestSell => CheapestSellers.Count > 0 ? CheapestSellers[0].Rate : null;

    public decimal? BestBuy => BestBuyers.Count > 0 ? BestBuyers[0].Rate : null;
}

/// <summary>
/// The rules behind the rates tile, measured on 90 days of curs.md and BNM data (4 Sep – 3 Dec 2026, EUR):
/// once BNM has published tomorrow's rate, banks' typical rate moved the same way the next day 75% of the time
/// (79% when BNM moved by 0.1% or more); before that, yesterday's direction carried on only 57% of the time.
/// </summary>
internal static class RatesForecaster
{
    public const int LikelyRightPercent = 75;
    public const int StrongLikelyRightPercent = 79;
    public const int LeanRightPercent = 57;

    // Relative thresholds, so the same rules work for 20-lei euros and 0.2-lei roubles.
    private const decimal OfficialStillShare = 0.00025m;
    private const decimal OfficialStrongShare = 0.001m;
    private const decimal TypicalStillShare = 0.0002m;

    public static CurrencyDay SummarizeDay(ExchangeDay exchangeDay, string currency, bool isBanksOnly)
    {
        List<OfficeOffer> currencyOffers = [];
        List<OfficeOffer> currencyBids = [];
        List<decimal> bankSellRates = [];
        foreach (ExchangeOffice exchangeOffice in exchangeDay.Offices)
        {
            if (!exchangeOffice.BuySellByCurrency.TryGetValue(currency, out decimal[]? buySell))
            {
                continue;
            }

            if (exchangeOffice.IsBank)
            {
                bankSellRates.Add(buySell[1]);
            }

            if (isBanksOnly && !exchangeOffice.IsBank)
            {
                continue;
            }

            currencyBids.Add(new OfficeOffer(exchangeOffice.Name, exchangeOffice.IsBank, buySell[0]));
            currencyOffers.Add(new OfficeOffer(exchangeOffice.Name, exchangeOffice.IsBank, buySell[1]));
        }

        return new CurrencyDay(
            currencyOffers.OrderBy(sellerOffer => sellerOffer.Rate).ThenByDescending(sellerOffer => sellerOffer.IsBank).ToList(),
            currencyBids.OrderByDescending(buyerOffer => buyerOffer.Rate).ThenByDescending(buyerOffer => buyerOffer.IsBank).ToList(),
            Median(bankSellRates),
            currencyOffers.Count);
    }

    /// <summary>The best rate on one side plus how many others match it, or what the next best rate is.</summary>
    public static BestOffer? DescribeBest(IReadOnlyList<OfficeOffer> rankedOffers)
    {
        if (rankedOffers.Count == 0)
        {
            return null;
        }

        decimal bestRate = rankedOffers[0].Rate;
        int otherOfficesAtSameRate = rankedOffers.Skip(1).Count(rankedOffer => rankedOffer.Rate == bestRate);
        decimal? nextBestRate = rankedOffers.Skip(1).Select(rankedOffer => (decimal?)rankedOffer.Rate).FirstOrDefault(rankedRate => rankedRate != bestRate);
        return new BestOffer(bestRate, rankedOffers[0].Name, otherOfficesAtSameRate, nextBestRate);
    }

    public static RatesForecast Forecast(
        decimal? officialToday,
        decimal? officialTomorrow,
        decimal? typicalToday,
        decimal? typicalYesterday,
        string tomorrowLabel,
        string nextDayName)
    {
        if (officialToday is > 0 && officialTomorrow is not null)
        {
            decimal officialMove = officialTomorrow.Value - officialToday.Value;
            decimal officialMoveShare = Math.Abs(officialMove) / officialToday.Value;
            if (officialMoveShare < OfficialStillShare)
            {
                return new RatesForecast(0, ForecastKind.None, 0,
                    $"BNM kept {tomorrowLabel}’s official rate almost unchanged, so there is no clear lean.");
            }

            bool isStrongMove = officialMoveShare >= OfficialStrongShare;
            int rightPercent = isStrongMove ? StrongLikelyRightPercent : LikelyRightPercent;
            string moveWord = officialMove > 0 ? "higher" : "lower";
            string reason = isStrongMove
                ? $"BNM set {tomorrowLabel}’s official rate clearly {moveWord}. After moves this size, banks’ typical rate followed the next day {rightPercent} times in 100."
                : $"BNM set {tomorrowLabel}’s official rate {moveWord}. Banks’ typical rate followed it the next day {rightPercent} times in 100.";
            return new RatesForecast(Math.Sign(officialMove), ForecastKind.Likely, rightPercent, reason);
        }

        if (typicalToday is > 0 && typicalYesterday is not null)
        {
            decimal typicalMove = typicalToday.Value - typicalYesterday.Value;
            if (Math.Abs(typicalMove) / typicalToday.Value >= TypicalStillShare)
            {
                string moveWord = typicalMove > 0 ? "rose" : "fell";
                return new RatesForecast(Math.Sign(typicalMove), ForecastKind.Lean, LeanRightPercent,
                    $"A weak hint: banks’ typical rate {moveWord} today, and the next day goes the same way {LeanRightPercent} times in 100. "
                    + $"BNM sets {nextDayName}’s official rate around 16:00; from then this is right about 3 times in 4.");
            }
        }

        return new RatesForecast(0, ForecastKind.None, 0,
            $"No clear lean yet. BNM sets {nextDayName}’s official rate around 16:00; from then the forecast is right about 3 times in 4.");
    }

    public static decimal? Median(IReadOnlyCollection<decimal> rates)
    {
        if (rates.Count == 0)
        {
            return null;
        }

        decimal[] sortedRates = rates.OrderBy(rate => rate).ToArray();
        int middleIndex = sortedRates.Length / 2;
        return sortedRates.Length % 2 == 1 ? sortedRates[middleIndex] : (sortedRates[middleIndex - 1] + sortedRates[middleIndex]) / 2;
    }

    /// <summary>Two decimals for the lei-sized currencies, four for the small ones (roubles, hryvnias).</summary>
    public static int DecimalsFor(decimal? typicalRate) => typicalRate is < 1 ? 4 : 2;
}

/// <summary>A forecast AirBar made, kept so it can be judged once the day it was about is over.</summary>
internal sealed record RecordedForecast(string Currency, DateOnly TargetDate, int Direction, ForecastKind Kind);
