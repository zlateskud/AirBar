using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace AirBar.Rates;

/// <summary>
/// Keeps the rates current and turns them into a <see cref="RatesSnapshot"/> for the chosen currency.
/// Today's table is refetched every 30 minutes; from 15:30 BNM is asked every 15 minutes whether tomorrow's
/// official rate is out; the last 30 days are filled in once in the background for the chart.
/// Runs on the UI thread: the awaits come back to it, so the day dictionaries need no locking.
/// </summary>
internal sealed class RatesService
{
    public static readonly IReadOnlyList<string> Currencies = ["EUR", "USD", "RON", "GBP"];

    private const int HistoryDayCount = 30;
    private const int ForecastScoreWindow = 30;
    private static readonly TimeSpan TodayRefreshInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan OfficialTomorrowCheckInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RetryAfterProblemInterval = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan OfficialTomorrowFirstCheck = new(15, 30, 0);
    private static readonly TimeSpan BackfillPause = TimeSpan.FromMilliseconds(400);
    private static readonly CultureInfo LabelCulture = CultureInfo.GetCultureInfo("en-GB");

    private readonly ExchangeRatesClient ratesClient = new();
    private readonly ExchangeRatesStore ratesStore;
    private readonly Dictionary<DateOnly, ExchangeDay> exchangeDays = [];
    private readonly Dictionary<DateOnly, OfficialRates> officialRatesByDay = [];
    private readonly HashSet<DateOnly> officialDaysMissing = [];
    private readonly List<RecordedForecast> recordedForecasts;
    private readonly DispatcherTimer refreshTimer;
    private readonly RatesSettings ratesSettings;

    private DateTime todayFetchedAtUtc = DateTime.MinValue;
    private DateTime officialTomorrowCheckedAtUtc = DateTime.MinValue;
    private DateTime lastProblemAtUtc = DateTime.MinValue;
    private DateOnly backfilledThroughDay;
    private bool isRefreshing;
    private bool isBackfilling;
    private string? problemText;

    public RatesService(string appDataFolder)
    {
        ratesStore = new ExchangeRatesStore(appDataFolder);
        ratesSettings = ratesStore.ReadSettings();
        if (!Currencies.Contains(ratesSettings.Currency))
        {
            ratesSettings.Currency = Currencies[0];
        }

        recordedForecasts = ratesStore.ReadForecasts();
        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        refreshTimer.Tick += async (_, _) => await RefreshDueAsync();
    }

    public event Action<RatesSnapshot>? SnapshotChanged;

    public RatesSnapshot? CurrentSnapshot { get; private set; }

    public string Currency => ratesSettings.Currency;

    public bool IsBanksOnly => ratesSettings.IsBanksOnly;

    public bool IsTileShown => ratesSettings.IsTileShown;

    public void Start()
    {
        LoadStoredDays();
        PublishSnapshot();
        refreshTimer.Start();
        _ = RefreshDueAsync();
    }

    public void SelectCurrency(string currency)
    {
        if (!Currencies.Contains(currency) || currency == ratesSettings.Currency)
        {
            return;
        }

        ratesSettings.Currency = currency;
        ratesStore.SaveSettings(ratesSettings);
        PublishSnapshot();
    }

    /// <summary>Mouse wheel over the tile: EUR → USD → RON → GBP and round again.</summary>
    public void StepCurrency(int direction)
    {
        int currentIndex = Math.Max(0, Currencies.ToList().IndexOf(ratesSettings.Currency));
        SelectCurrency(Currencies[(currentIndex + direction + Currencies.Count) % Currencies.Count]);
    }

    public void SetBanksOnly(bool isBanksOnly)
    {
        ratesSettings.IsBanksOnly = isBanksOnly;
        ratesStore.SaveSettings(ratesSettings);
        PublishSnapshot();
    }

    public string? MyOfficeName => ratesSettings.MyOfficeName;

    public bool IsMyOfficeShown => ratesSettings.IsMyOfficeShown && ratesSettings.MyOfficeName is not null;

    /// <summary>Picks (or, with null, clears) the user's office; picking one also switches the tile to it.</summary>
    public void SetMyOffice(string? officeName)
    {
        ratesSettings.MyOfficeName = string.IsNullOrWhiteSpace(officeName) ? null : officeName;
        ratesSettings.IsMyOfficeShown = ratesSettings.MyOfficeName is not null;
        ratesStore.SaveSettings(ratesSettings);
        PublishSnapshot();
    }

    /// <summary>The Best · My office switch.</summary>
    public void SetMyOfficeShown(bool isMyOfficeShown)
    {
        ratesSettings.IsMyOfficeShown = isMyOfficeShown && ratesSettings.MyOfficeName is not null;
        ratesStore.SaveSettings(ratesSettings);
        PublishSnapshot();
    }

    public void SetTileShown(bool isTileShown)
    {
        ratesSettings.IsTileShown = isTileShown;
        ratesStore.SaveSettings(ratesSettings);
    }

    public Task RefreshNowAsync()
    {
        todayFetchedAtUtc = DateTime.MinValue;
        officialTomorrowCheckedAtUtc = DateTime.MinValue;
        lastProblemAtUtc = DateTime.MinValue;
        return RefreshDueAsync();
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    private void LoadStoredDays()
    {
        DateOnly today = Today;
        ratesStore.DeleteDaysBefore(today.AddDays(-HistoryDayCount - 2));
        for (int dayOffset = -HistoryDayCount - 1; dayOffset <= 3; dayOffset++)
        {
            DateOnly day = today.AddDays(dayOffset);
            if (ratesStore.ReadExchangeDay(day) is { } storedDay)
            {
                exchangeDays[day] = storedDay.ExchangeDay;
                if (day == today)
                {
                    todayFetchedAtUtc = storedDay.SavedAtUtc;
                }
            }

            if (ratesStore.ReadOfficialRates(day) is { } storedOfficialRates)
            {
                officialRatesByDay[day] = storedOfficialRates;
            }
        }
    }

    private async Task RefreshDueAsync()
    {
        if (isRefreshing)
        {
            return;
        }

        isRefreshing = true;
        DateTime nowUtc = DateTime.UtcNow;
        DateOnly today = Today;
        bool hasChanged = false;
        try
        {
            if (nowUtc - lastProblemAtUtc < RetryAfterProblemInterval)
            {
                return;
            }

            bool isTodayStale = !exchangeDays.ContainsKey(today) || nowUtc - todayFetchedAtUtc >= TodayRefreshInterval;
            if (isTodayStale)
            {
                ExchangeDay todayTable = await ratesClient.FetchExchangeDayAsync(today, CancellationToken.None);
                if (todayTable.Offices.Count > 0)
                {
                    exchangeDays[today] = todayTable;
                    ratesStore.SaveExchangeDay(todayTable);
                }

                todayFetchedAtUtc = nowUtc;
                hasChanged = true;
            }

            hasChanged |= await EnsureExchangeDayAsync(today.AddDays(-1));
            hasChanged |= await EnsureOfficialRatesAsync(today);
            hasChanged |= await EnsureOfficialRatesAsync(today.AddDays(-1));

            // On a Friday BNM sets Monday's rate; Saturday and Sunday only carry Friday's over.
            DateOnly nextRateDay = NextRateDay(today);
            bool isNextRatePublished = officialRatesByDay.ContainsKey(nextRateDay);
            bool isNextRateCheckDue = (DateTime.Now.TimeOfDay >= OfficialTomorrowFirstCheck || !IsWorkingDay(today))
                && nowUtc - officialTomorrowCheckedAtUtc >= OfficialTomorrowCheckInterval;
            if (!isNextRatePublished && isNextRateCheckDue)
            {
                officialTomorrowCheckedAtUtc = nowUtc;
                officialDaysMissing.Remove(nextRateDay);
                hasChanged |= await EnsureOfficialRatesAsync(nextRateDay);
            }

            problemText = null;
        }
        catch (Exception refreshException) when (refreshException is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            lastProblemAtUtc = nowUtc;
            problemText = "Couldn’t reach curs.md or bnm.md. Trying again in a few minutes.";
            hasChanged = true;
        }
        finally
        {
            isRefreshing = false;
        }

        if (hasChanged)
        {
            PublishSnapshot();
        }

        if (backfilledThroughDay != today && !isBackfilling && problemText is null)
        {
            _ = BackfillHistoryAsync(today);
        }
    }

    /// <summary>Fills in the chart's past days once, gently, oldest last so the recent part appears first.</summary>
    private async Task BackfillHistoryAsync(DateOnly today)
    {
        isBackfilling = true;
        try
        {
            int daysLoaded = 0;
            for (int dayOffset = 2; dayOffset <= HistoryDayCount; dayOffset++)
            {
                DateOnly day = today.AddDays(-dayOffset);
                bool wasExchangeDayFetched = await EnsureExchangeDayAsync(day);
                bool wasOfficialFetched = await EnsureOfficialRatesAsync(day);
                if (wasExchangeDayFetched || wasOfficialFetched)
                {
                    daysLoaded++;
                    await Task.Delay(BackfillPause);
                    if (daysLoaded % 5 == 0)
                    {
                        PublishSnapshot();
                    }
                }
            }

            backfilledThroughDay = today;
            if (daysLoaded > 0)
            {
                PublishSnapshot();
            }
        }
        catch (Exception backfillException) when (backfillException is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            // The chart stays partial; the next refresh tries again.
        }
        finally
        {
            isBackfilling = false;
        }
    }

    private async Task<bool> EnsureExchangeDayAsync(DateOnly day)
    {
        if (exchangeDays.ContainsKey(day))
        {
            return false;
        }

        ExchangeDay fetchedDay = await ratesClient.FetchExchangeDayAsync(day, CancellationToken.None);
        if (fetchedDay.Offices.Count == 0)
        {
            return false;
        }

        exchangeDays[day] = fetchedDay;
        ratesStore.SaveExchangeDay(fetchedDay);
        return true;
    }

    private async Task<bool> EnsureOfficialRatesAsync(DateOnly day)
    {
        if (officialRatesByDay.ContainsKey(day) || officialDaysMissing.Contains(day))
        {
            return false;
        }

        OfficialRates? fetchedOfficialRates = await ratesClient.FetchOfficialRatesAsync(day, CancellationToken.None);
        if (fetchedOfficialRates is null)
        {
            officialDaysMissing.Add(day);
            return false;
        }

        officialRatesByDay[day] = fetchedOfficialRates;
        ratesStore.SaveOfficialRates(fetchedOfficialRates);
        return true;
    }

    private void PublishSnapshot()
    {
        RecordForecasts();
        CurrentSnapshot = BuildSnapshot(ratesSettings.Currency);
        SnapshotChanged?.Invoke(CurrentSnapshot);
    }

    private RatesSnapshot BuildSnapshot(string currency)
    {
        DateOnly today = Today;
        DateOnly yesterday = today.AddDays(-1);
        DateOnly nextRateDay = NextRateDay(today);
        bool isBanksOnly = ratesSettings.IsBanksOnly;
        CurrencyDay? todaySummary = SummarizeDay(today, currency, isBanksOnly);
        CurrencyDay? yesterdaySummary = SummarizeDay(yesterday, currency, isBanksOnly);
        decimal? officialToday = OfficialRate(today, currency);
        decimal? officialYesterday = OfficialRate(yesterday, currency);
        decimal? officialTomorrow = OfficialRate(nextRateDay, currency);
        string tomorrowLabel = DayLabel(nextRateDay);
        RatesForecast ratesForecast = ForecastFor(currency, today);

        var historyPoints = new List<RatesHistoryPoint>();
        for (int dayOffset = HistoryDayCount - 1; dayOffset >= 0; dayOffset--)
        {
            DateOnly historyDay = today.AddDays(-dayOffset);
            CurrencyDay? historySummary = SummarizeDay(historyDay, currency, isBanksOnly);
            historyPoints.Add(new RatesHistoryPoint(
                historyDay.ToString("d MMM", LabelCulture),
                historySummary?.CheapestSell,
                historySummary?.TypicalBankSell,
                OfficialRate(historyDay, currency)));
        }

        DateTimeOffset? updatedAt = exchangeDays.ContainsKey(today) && todayFetchedAtUtc > DateTime.MinValue
            ? new DateTimeOffset(todayFetchedAtUtc, TimeSpan.Zero).ToLocalTime()
            : null;
        // Offices as on their boards, best first: the cheapest vânzare, then the highest cumpărare.
        List<OfficeRates> rankedOffices = RankOffices(today, currency, isBanksOnly);
        OfficeRates? bestOffice = rankedOffices.FirstOrDefault();
        string? myOfficeName = ratesSettings.MyOfficeName;
        OfficeRates? myOffice = myOfficeName is null
            ? null
            : RankOffices(today, currency, isBanksOnly: false).FirstOrDefault(officeRates => officeRates.Name == myOfficeName);
        bool isMyOfficeShown = ratesSettings.IsMyOfficeShown && myOffice is not null;
        List<OfficeRates> boardOffices = rankedOffices.Take(5).ToList();
        if (myOffice is not null && !boardOffices.Any(officeRates => officeRates.Name == myOffice.Name))
        {
            boardOffices.Add(myOffice);
        }

        return new RatesSnapshot(
            currency,
            Currencies,
            isBanksOnly,
            IsLoading: todaySummary is null && problemText is null,
            problemText,
            updatedAt,
            DayLabel(today),
            tomorrowLabel,
            NextRateDayName(today),
            RatesForecaster.DecimalsFor(todaySummary?.TypicalBankSell ?? officialToday),
            todaySummary is null ? null : RatesForecaster.DescribeBest(todaySummary.CheapestSellers),
            todaySummary is null ? null : RatesForecaster.DescribeBest(todaySummary.BestBuyers),
            Difference(todaySummary?.CheapestSell, yesterdaySummary?.CheapestSell),
            Difference(todaySummary?.BestBuy, yesterdaySummary?.BestBuy),
            todaySummary?.TypicalBankSell,
            Difference(todaySummary?.TypicalBankSell, yesterdaySummary?.TypicalBankSell),
            officialToday,
            Difference(officialToday, officialYesterday),
            officialTomorrow,
            Difference(officialTomorrow, officialToday),
            ratesForecast,
            ScoreFor(currency, today),
            historyPoints,
            todaySummary?.CheapestSellers.Take(4).ToList() ?? [],
            todaySummary?.BestBuyers.Take(4).ToList() ?? [],
            todaySummary?.OfficeCount ?? 0,
            isMyOfficeShown ? myOffice : bestOffice,
            isMyOfficeShown,
            myOfficeName,
            bestOffice?.Name,
            boardOffices,
            RankOffices(today, currency, isBanksOnly: false));
    }

    /// <summary>The forecast is about banks' typical rate, so it never depends on the "banks only" choice.</summary>
    private RatesForecast ForecastFor(string currency, DateOnly today) => RatesForecaster.Forecast(
        OfficialRate(today, currency),
        OfficialRate(NextRateDay(today), currency),
        SummarizeDay(today, currency, isBanksOnly: false)?.TypicalBankSell,
        SummarizeDay(today.AddDays(-1), currency, isBanksOnly: false)?.TypicalBankSell,
        DayLabel(NextRateDay(today)),
        NextRateDayName(today).ToLowerInvariant());

    /// <summary>
    /// The next day BNM sets a new rate for: tomorrow on Monday to Thursday, Monday from Friday to Sunday.
    /// BNM works on weekdays only, so a weekend keeps Friday's rate.
    /// </summary>
    private static DateOnly NextRateDay(DateOnly day)
    {
        DateOnly nextDay = day.AddDays(1);
        while (!IsWorkingDay(nextDay))
        {
            nextDay = nextDay.AddDays(1);
        }

        return nextDay;
    }

    /// <summary>The working day before, which the next rate day's moves are measured against.</summary>
    private static DateOnly PreviousRateDay(DateOnly day)
    {
        DateOnly previousDay = day.AddDays(-1);
        while (!IsWorkingDay(previousDay))
        {
            previousDay = previousDay.AddDays(-1);
        }

        return previousDay;
    }

    private static bool IsWorkingDay(DateOnly day) => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    /// <summary>"Tomorrow", or the weekday's name when the next rate is for after the weekend.</summary>
    private static string NextRateDayName(DateOnly today)
    {
        DateOnly nextRateDay = NextRateDay(today);
        return nextRateDay == today.AddDays(1) ? "Tomorrow" : nextRateDay.ToString("dddd", LabelCulture);
    }

    /// <summary>Writes down today's forecast for the next rate day (the latest one of the day wins) so it can be judged later.</summary>
    private void RecordForecasts()
    {
        DateOnly today = Today;
        if (!exchangeDays.ContainsKey(today))
        {
            return;
        }

        DateOnly nextRateDay = NextRateDay(today);
        bool hasChanged = false;
        foreach (string currency in Currencies)
        {
            RatesForecast currencyForecast = ForecastFor(currency, today);
            var recordedForecast = new RecordedForecast(currency, nextRateDay, currencyForecast.Direction, currencyForecast.Kind);
            int recordedIndex = recordedForecasts.FindIndex(earlierForecast => earlierForecast.Currency == currency && earlierForecast.TargetDate == nextRateDay);
            if (recordedIndex < 0)
            {
                recordedForecasts.Add(recordedForecast);
                hasChanged = true;
            }
            else if (recordedForecasts[recordedIndex] != recordedForecast)
            {
                recordedForecasts[recordedIndex] = recordedForecast;
                hasChanged = true;
            }
        }

        int removedCount = recordedForecasts.RemoveAll(earlierForecast => earlierForecast.TargetDate < today.AddDays(-HistoryDayCount - 15));
        if (hasChanged || removedCount > 0)
        {
            ratesStore.SaveForecasts(recordedForecasts);
        }
    }

    /// <summary>Of AirBar's recent forecasts that pointed a way, how many banks' typical rate actually followed.</summary>
    private ForecastScore ScoreFor(string currency, DateOnly today)
    {
        int rightCount = 0;
        int judgedCount = 0;
        IEnumerable<RecordedForecast> judgeableForecasts = recordedForecasts
            .Where(recordedForecast => recordedForecast.Currency == currency && recordedForecast.Direction != 0 && recordedForecast.TargetDate < today)
            .OrderByDescending(recordedForecast => recordedForecast.TargetDate);
        foreach (RecordedForecast recordedForecast in judgeableForecasts)
        {
            decimal? targetDayTypical = SummarizeDay(recordedForecast.TargetDate, currency, isBanksOnly: false)?.TypicalBankSell;
            decimal? dayBeforeTypical = SummarizeDay(PreviousRateDay(recordedForecast.TargetDate), currency, isBanksOnly: false)?.TypicalBankSell;
            if (targetDayTypical is null || dayBeforeTypical is null || targetDayTypical == dayBeforeTypical)
            {
                continue;
            }

            judgedCount++;
            if (Math.Sign(targetDayTypical.Value - dayBeforeTypical.Value) == recordedForecast.Direction)
            {
                rightCount++;
            }

            if (judgedCount == ForecastScoreWindow)
            {
                break;
            }
        }

        return new ForecastScore(rightCount, judgedCount);
    }

    /// <summary>Every office's two rates for the currency, best first, each with its own change since yesterday.</summary>
    private List<OfficeRates> RankOffices(DateOnly day, string currency, bool isBanksOnly)
    {
        if (!exchangeDays.TryGetValue(day, out ExchangeDay? exchangeDay))
        {
            return [];
        }

        Dictionary<string, decimal[]> yesterdayRatesByOffice = [];
        if (exchangeDays.TryGetValue(day.AddDays(-1), out ExchangeDay? yesterdayDay))
        {
            foreach (ExchangeOffice yesterdayOffice in yesterdayDay.Offices)
            {
                if (yesterdayOffice.BuySellByCurrency.TryGetValue(currency, out decimal[]? yesterdayBuySell))
                {
                    yesterdayRatesByOffice[yesterdayOffice.Name] = yesterdayBuySell;
                }
            }
        }

        return exchangeDay.Offices
            .Where(exchangeOffice => exchangeOffice.BuySellByCurrency.ContainsKey(currency) && (!isBanksOnly || exchangeOffice.IsBank))
            .Select(exchangeOffice =>
            {
                decimal[] buySell = exchangeOffice.BuySellByCurrency[currency];
                bool hasYesterday = yesterdayRatesByOffice.TryGetValue(exchangeOffice.Name, out decimal[]? yesterdayBuySell);
                return new OfficeRates(
                    exchangeOffice.Name,
                    exchangeOffice.IsBank,
                    buySell[0],
                    buySell[1],
                    hasYesterday ? buySell[0] - yesterdayBuySell![0] : null,
                    hasYesterday ? buySell[1] - yesterdayBuySell![1] : null);
            })
            .OrderBy(officeRates => officeRates.Sell)
            .ThenByDescending(officeRates => officeRates.Buy)
            .ThenByDescending(officeRates => officeRates.IsBank)
            .ThenBy(officeRates => officeRates.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    private CurrencyDay? SummarizeDay(DateOnly day, string currency, bool isBanksOnly)
    {
        if (!exchangeDays.TryGetValue(day, out ExchangeDay? exchangeDay))
        {
            return null;
        }

        CurrencyDay currencyDay = RatesForecaster.SummarizeDay(exchangeDay, currency, isBanksOnly);
        return currencyDay.OfficeCount > 0 ? currencyDay : null;
    }

    private decimal? OfficialRate(DateOnly day, string currency) =>
        officialRatesByDay.TryGetValue(day, out OfficialRates? officialRates) && officialRates.RateByCurrency.TryGetValue(currency, out decimal officialRate)
            ? officialRate
            : null;

    private static decimal? Difference(decimal? laterRate, decimal? earlierRate) =>
        laterRate is not null && earlierRate is not null ? laterRate - earlierRate : null;

    private static string DayLabel(DateOnly day) => day.ToString("ddd d MMM", LabelCulture);
}
