using System.Text.Json;
using System.Threading.Tasks;

namespace AirBar.Rates;

/// <summary>
/// The rates popup (<c>wwwroot/rates.html</c>). Currency, "banks only" and refresh go back to the <see cref="RatesService"/>.
/// </summary>
internal sealed class RatesWindow : PopupWindow
{
    private readonly RatesService ratesService;

    public RatesWindow(RatesService ratesService, TaskbarHost taskbarHost, RatesTile ratesTile)
        : base(taskbarHost, ratesTile, "rates.html", "AirBar · Exchange rates", popupWidthDips: 392, popupHeightDips: 840)
    {
        this.ratesService = ratesService;
        ratesService.SnapshotChanged += _ => PushState();
    }

    protected override object? BuildPageState() => ratesService.CurrentSnapshot;

    protected override async Task HandlePageMessageAsync(string messageType, JsonElement messageRoot)
    {
        switch (messageType)
        {
            case "currency":
                ratesService.SelectCurrency(messageRoot.GetProperty("currency").GetString() ?? ratesService.Currency);
                break;
            case "banksOnly":
                ratesService.SetBanksOnly(messageRoot.GetProperty("value").GetBoolean());
                break;
            case "myOffice":
                ratesService.SetMyOffice(messageRoot.GetProperty("name").ValueKind == JsonValueKind.String
                    ? messageRoot.GetProperty("name").GetString()
                    : null);
                break;
            case "officeMode":
                ratesService.SetMyOfficeShown(messageRoot.GetProperty("mine").GetBoolean());
                break;
            case "refresh":
                await ratesService.RefreshNowAsync();
                break;
        }
    }
}
