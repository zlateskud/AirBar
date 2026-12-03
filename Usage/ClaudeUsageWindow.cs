using System.Text.Json;
using System.Threading.Tasks;

namespace AirBar.Usage;

/// <summary>The Claude usage popup (<c>wwwroot/claude.html</c>): both limits as gauges, the pace, the session chart.</summary>
internal sealed class ClaudeUsageWindow : PopupWindow
{
    private readonly ClaudeUsageService claudeUsageService;

    public ClaudeUsageWindow(ClaudeUsageService claudeUsageService, TaskbarHost taskbarHost, ClaudeUsageTile claudeUsageTile)
        : base(taskbarHost, claudeUsageTile, "claude.html", "AirBar · Claude usage", popupWidthDips: 392, popupHeightDips: 620)
    {
        this.claudeUsageService = claudeUsageService;
        claudeUsageService.SnapshotChanged += _ => PushState();
    }

    protected override object? BuildPageState()
    {
        ClaudeUsageSnapshot usageSnapshot = claudeUsageService.CurrentSnapshot;
        ClaudeUsageReading? usageReading = usageSnapshot.Reading;
        return new
        {
            session = usageReading?.Session,
            weekly = usageReading?.Weekly,
            modelLimits = usageReading?.ModelWeeklyLimits ?? [],
            planName = usageReading?.PlanName,
            readAt = usageSnapshot.ReadAt,
            isStale = usageSnapshot.IsStale,
            problemText = usageSnapshot.ProblemText,
            projectedLimitAt = usageSnapshot.SessionLimitProjectedAt,
            percentPerHour = usageSnapshot.SessionPercentPerHour,
            history = usageSnapshot.SessionHistory,
            warningPercent = ClaudeUsageService.WarningPercent,
            criticalPercent = ClaudeUsageService.CriticalPercent,
            isRefreshing = claudeUsageService.IsPolling,
        };
    }

    protected override async Task HandlePageMessageAsync(string messageType, JsonElement messageRoot)
    {
        if (messageType == "refresh")
        {
            await claudeUsageService.RefreshNowAsync();
            PushState();
        }
    }
}
