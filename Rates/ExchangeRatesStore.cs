using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace AirBar.Rates;

/// <summary>The rates tile's choices, kept between runs.</summary>
internal sealed class RatesSettings
{
    public string Currency { get; set; } = "EUR";

    public bool IsBanksOnly { get; set; }

    public bool IsTileShown { get; set; } = true;

    /// <summary>The office the user picked as theirs (its name on curs.md), or null.</summary>
    public string? MyOfficeName { get; set; }

    /// <summary>Whether the tile shows the user's office instead of the best office of the day.</summary>
    public bool IsMyOfficeShown { get; set; }
}

/// <summary>
/// Keeps downloaded days on disk (%LOCALAPPDATA%\AirBar\rates): a past day never changes, so the 30-day chart
/// is fetched only once, and today's table shows straight away on the next start while a fresh copy loads.
/// </summary>
internal sealed class ExchangeRatesStore
{
    private static readonly JsonSerializerOptions StoreJson = new(JsonSerializerDefaults.Web);

    private readonly string ratesFolder;

    public ExchangeRatesStore(string appDataFolder)
    {
        ratesFolder = Path.Combine(appDataFolder, "rates");
        Directory.CreateDirectory(ratesFolder);
    }

    public (ExchangeDay ExchangeDay, DateTime SavedAtUtc)? ReadExchangeDay(DateOnly day)
    {
        string dayFilePath = ExchangeDayPath(day);
        ExchangeDay? exchangeDay = ReadJson<ExchangeDay>(dayFilePath);
        return exchangeDay is null ? null : (exchangeDay, File.GetLastWriteTimeUtc(dayFilePath));
    }

    public void SaveExchangeDay(ExchangeDay exchangeDay) => WriteJson(ExchangeDayPath(exchangeDay.Date), exchangeDay);

    public OfficialRates? ReadOfficialRates(DateOnly day) => ReadJson<OfficialRates>(OfficialRatesPath(day));

    public void SaveOfficialRates(OfficialRates officialRates) => WriteJson(OfficialRatesPath(officialRates.Date), officialRates);

    public List<RecordedForecast> ReadForecasts() => ReadJson<List<RecordedForecast>>(Path.Combine(ratesFolder, "forecasts.json")) ?? [];

    public void SaveForecasts(List<RecordedForecast> recordedForecasts) => WriteJson(Path.Combine(ratesFolder, "forecasts.json"), recordedForecasts);

    public RatesSettings ReadSettings() => ReadJson<RatesSettings>(Path.Combine(ratesFolder, "settings.json")) ?? new RatesSettings();

    public void SaveSettings(RatesSettings ratesSettings) => WriteJson(Path.Combine(ratesFolder, "settings.json"), ratesSettings);

    /// <summary>Drops day files older than the chart needs.</summary>
    public void DeleteDaysBefore(DateOnly oldestKeptDay)
    {
        foreach (string dayFilePath in Directory.EnumerateFiles(ratesFolder, "*-????-??-??.json"))
        {
            string dayText = Path.GetFileNameWithoutExtension(dayFilePath)[^10..];
            if (DateOnly.TryParseExact(dayText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly fileDay) && fileDay < oldestKeptDay)
            {
                TryDelete(dayFilePath);
            }
        }
    }

    private string ExchangeDayPath(DateOnly day) => Path.Combine(ratesFolder, $"offices-{day:yyyy-MM-dd}.json");

    private string OfficialRatesPath(DateOnly day) => Path.Combine(ratesFolder, $"bnm-{day:yyyy-MM-dd}.json");

    private static TStored? ReadJson<TStored>(string filePath) where TStored : class
    {
        try
        {
            return File.Exists(filePath) ? JsonSerializer.Deserialize<TStored>(File.ReadAllText(filePath), StoreJson) : null;
        }
        catch (Exception readException) when (readException is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void WriteJson<TStored>(string filePath, TStored storedValue)
    {
        try
        {
            string temporaryPath = filePath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(storedValue, StoreJson));
            File.Move(temporaryPath, filePath, overwrite: true);
        }
        catch (Exception writeException) when (writeException is IOException or UnauthorizedAccessException)
        {
            // A missed cache write only costs a download next time.
        }
    }

    private static void TryDelete(string filePath)
    {
        try
        {
            File.Delete(filePath);
        }
        catch (Exception deleteException) when (deleteException is IOException or UnauthorizedAccessException)
        {
            // Left for the next clean-up.
        }
    }
}
