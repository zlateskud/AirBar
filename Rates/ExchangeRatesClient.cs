using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace AirBar.Rates;

/// <summary>
/// Reads the two public sources: curs.md's table of banks and exchange offices (the same request its own
/// "Afiseaza" button makes, for any date) and BNM's official rates, published around 16:00 for the next day.
/// </summary>
internal sealed partial class ExchangeRatesClient
{
    private const string CursMdTableUrl = "https://www.curs.md/ro/ajax/block?block_name=bank_valute_table&referer=curs_valutar_banci";
    private const string OfficialRatesUrl = "https://www.bnm.md/en/official_exchange_rates?get_xml=1&date=";

    private static readonly HttpClient RatesHttpClient = CreateHttpClient();

    public async Task<ExchangeDay> FetchExchangeDayAsync(DateOnly day, CancellationToken cancellationToken)
    {
        using var tableRequestForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["CotDate"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["region"] = "all",
            ["ofType"] = "all",
        });
        using HttpResponseMessage tableReply = await RatesHttpClient.PostAsync(CursMdTableUrl, tableRequestForm, cancellationToken);
        tableReply.EnsureSuccessStatusCode();
        string tableHtml = await tableReply.Content.ReadAsStringAsync(cancellationToken);
        return new ExchangeDay(day, ParseOffices(tableHtml));
    }

    /// <summary>BNM's rates for the day, or null when they are not published yet (tomorrow, before ~16:00).</summary>
    public async Task<OfficialRates?> FetchOfficialRatesAsync(DateOnly day, CancellationToken cancellationToken)
    {
        string dayText = day.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        using HttpResponseMessage officialReply = await RatesHttpClient.GetAsync(OfficialRatesUrl + dayText, cancellationToken);
        if (officialReply.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        officialReply.EnsureSuccessStatusCode();
        string officialXml = await officialReply.Content.ReadAsStringAsync(cancellationToken);
        XDocument officialDocument = XDocument.Parse(officialXml);
        XElement? rateListElement = officialDocument.Root;
        if (rateListElement is null || (string?)rateListElement.Attribute("Date") != dayText)
        {
            return null;
        }

        var rateByCurrency = new Dictionary<string, decimal>();
        foreach (XElement currencyElement in rateListElement.Elements("Valute"))
        {
            string? currencyCode = (string?)currencyElement.Element("CharCode");
            bool hasNominal = decimal.TryParse((string?)currencyElement.Element("Nominal"), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal nominalUnits);
            bool hasValue = decimal.TryParse((string?)currencyElement.Element("Value"), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal leiForNominal);
            if (currencyCode is not null && hasNominal && hasValue && nominalUnits > 0)
            {
                rateByCurrency[currencyCode] = leiForNominal / nominalUnits;
            }
        }

        return rateByCurrency.Count > 0 ? new OfficialRates(day, rateByCurrency) : null;
    }

    private static List<ExchangeOffice> ParseOffices(string tableHtml)
    {
        var exchangeOffices = new List<ExchangeOffice>();
        foreach (Match rowMatch in RowPattern().Matches(tableHtml))
        {
            string rowHtml = rowMatch.Groups["row"].Value;
            Match officeNameMatch = OfficeNamePattern().Match(rowHtml);
            // The first row is BNM itself; its official rate comes from bnm.md instead.
            if (!officeNameMatch.Success || rowHtml.Contains("BNM", StringComparison.Ordinal))
            {
                continue;
            }

            string officeName = WebUtility.HtmlDecode(MarkupPattern().Replace(officeNameMatch.Groups["name"].Value, " "));
            officeName = WhitespacePattern().Replace(officeName, " ").Trim();
            var cellTextsByCurrency = new Dictionary<string, List<string>>();
            foreach (Match rateCellMatch in RateCellPattern().Matches(rowHtml))
            {
                string currencyCode = rateCellMatch.Groups["currency"].Value;
                if (!cellTextsByCurrency.TryGetValue(currencyCode, out List<string>? currencyCellTexts))
                {
                    currencyCellTexts = [];
                    cellTextsByCurrency[currencyCode] = currencyCellTexts;
                }

                currencyCellTexts.Add(rateCellMatch.Groups["cell"].Value.Trim());
            }

            var buySellByCurrency = new Dictionary<string, decimal[]>();
            foreach ((string currencyCode, List<string> currencyCellTexts) in cellTextsByCurrency)
            {
                // Two cells per currency, buy then sell; an office that does not trade it leaves them empty.
                if (currencyCellTexts.Count >= 2 && TryParseRate(currencyCellTexts[0], out decimal buyRate) && TryParseRate(currencyCellTexts[1], out decimal sellRate))
                {
                    buySellByCurrency[currencyCode] = [buyRate, sellRate];
                }
            }

            if (officeName.Length > 0 && buySellByCurrency.Count > 0)
            {
                exchangeOffices.Add(new ExchangeOffice(officeName, rowHtml.Contains("badge-bank", StringComparison.Ordinal), buySellByCurrency));
            }
        }

        return exchangeOffices.DistinctBy(exchangeOffice => exchangeOffice.Name).ToList();
    }

    private static bool TryParseRate(string cellText, out decimal rate) =>
        decimal.TryParse(cellText.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out rate) && rate > 0;

    private static HttpClient CreateHttpClient()
    {
        var socketsHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var httpClient = new HttpClient(socketsHandler) { Timeout = TimeSpan.FromSeconds(20) };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AirBar/1.0");
        return httpClient;
    }

    [GeneratedRegex("<tr[^>]*>(?<row>.*?)</tr>", RegexOptions.Singleline)]
    private static partial Regex RowPattern();

    [GeneratedRegex("class=\"bank_name\">(?<name>.*?)</td>", RegexOptions.Singleline)]
    private static partial Regex OfficeNamePattern();

    [GeneratedRegex("class=\"column-(?<currency>[A-Z]{3})[^\"]*\">(?<cell>[^<]*)<")]
    private static partial Regex RateCellPattern();

    // Footnote numbers (<sup>) and the "Bancă" / "CSV" badge are not part of the name.
    [GeneratedRegex("<sup>.*?</sup>|<span[^>]*>.*?</span>|<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex MarkupPattern();

    [GeneratedRegex("\\s+")]
    private static partial Regex WhitespacePattern();
}
