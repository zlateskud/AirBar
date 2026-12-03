'use strict';

/* The Claude usage popup. The host sends the latest reading (see ClaudeUsageWindow.cs);
   the page draws the two gauges, the pace, the session chart and the model limits. */

const usageBridge = window.chrome && window.chrome.webview ? window.chrome.webview : null;
const SESSION_HOURS = 5;
const GAUGE_RADIUS = 44;
const GAUGE_CIRCUMFERENCE = 2 * Math.PI * GAUGE_RADIUS;

const PACE_ICONS = {
  warning: '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M8 2.5l6 10.5H2zM8 6.5v3M8 11.3v.2" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/></svg>',
  calm: '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M3 8.5l3 3 7-7" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>',
  waiting: '<svg viewBox="0 0 16 16" aria-hidden="true"><circle cx="8" cy="8" r="5.5" fill="none" stroke="currentColor" stroke-width="1.6"/><path d="M8 5v3l2 1.5" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/></svg>',
};

const usageUi = {
  planBadge: document.getElementById('planBadge'),
  readTime: document.getElementById('readTime'),
  refreshButton: document.getElementById('refreshButton'),
  stateNote: document.getElementById('stateNote'),
  sessionGauge: document.getElementById('sessionGauge'),
  weeklyGauge: document.getElementById('weeklyGauge'),
  paceCard: document.getElementById('paceCard'),
  paceIcon: document.getElementById('paceIcon'),
  paceTitle: document.getElementById('paceTitle'),
  paceDetail: document.getElementById('paceDetail'),
  sessionChart: document.getElementById('sessionChart'),
  modelCard: document.getElementById('modelCard'),
  modelRows: document.getElementById('modelRows'),
};

function postToUsageHost(hostMessage) {
  if (usageBridge) usageBridge.postMessage(hostMessage);
}

function escapeText(text) {
  return String(text).replace(/[&<>"']/g, (character) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[character]));
}

function formatClock(isoTime) {
  return new Date(isoTime).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' });
}

/** "14:09" today, "Mon 12:00" another day. */
function formatReset(isoTime) {
  const resetDate = new Date(isoTime);
  const isToday = resetDate.toDateString() === new Date().toDateString();
  return isToday ? formatClock(isoTime) : `${resetDate.toLocaleDateString('en-GB', { weekday: 'short' })} ${formatClock(isoTime)}`;
}

function formatTimeLeft(isoTime) {
  const minutesLeft = (new Date(isoTime) - Date.now()) / 60000;
  if (minutesLeft <= 0) return 'now';
  if (minutesLeft < 60) return `${Math.max(1, Math.ceil(minutesLeft))} min`;
  const hoursLeft = minutesLeft / 60;
  if (hoursLeft < 10) return `${(Math.round(hoursLeft * 2) / 2).toString()} h`;
  if (hoursLeft < 24) return `${Math.round(hoursLeft)} h`;
  return `${Math.round(hoursLeft / 24)} days`;
}

function usageColor(usagePercent, usageState) {
  if (usagePercent >= usageState.criticalPercent) return 'var(--usage-critical)';
  if (usagePercent >= usageState.warningPercent) return 'var(--usage-warning)';
  return 'var(--usage-normal)';
}

function renderGauge(gaugeCard, usageLimit, gaugeName, windowLabel, usageState, isHeadingForLimit) {
  gaugeCard.classList.toggle('is-stale', usageState.isStale);
  if (!usageLimit) {
    gaugeCard.innerHTML = `<div class="gauge-name">${escapeText(gaugeName)}</div><div class="gauge-reset">No reading yet</div>`;
    return;
  }

  const usagePercent = Math.round(usageLimit.percent);
  const ringColor = isHeadingForLimit && usageLimit.percent < usageState.warningPercent ? 'var(--usage-warning)' : usageColor(usageLimit.percent, usageState);
  const filledLength = GAUGE_CIRCUMFERENCE * Math.min(1, usageLimit.percent / 100);
  const resetLine = usageLimit.resetsAt
    ? `Resets <b>${escapeText(formatReset(usageLimit.resetsAt))}</b><br>in ${escapeText(formatTimeLeft(usageLimit.resetsAt))}`
    : '';
  gaugeCard.innerHTML = `
    <div class="gauge" role="img" aria-label="${escapeText(`${gaugeName}: ${usagePercent}% used`)}">
      <svg viewBox="0 0 104 104" aria-hidden="true">
        <circle class="gauge-track" cx="52" cy="52" r="${GAUGE_RADIUS}" fill="none" stroke-width="8"/>
        <circle class="gauge-value" cx="52" cy="52" r="${GAUGE_RADIUS}" fill="none" stroke-width="8" stroke-linecap="round"
          stroke="${ringColor}" stroke-dasharray="${GAUGE_CIRCUMFERENCE.toFixed(2)}" stroke-dashoffset="${(GAUGE_CIRCUMFERENCE - filledLength).toFixed(2)}"
          style="filter: drop-shadow(0 0 6px ${ringColor})"/>
      </svg>
      <div class="gauge-center">
        <div class="gauge-percent display-figure">${usagePercent}<small>%</small></div>
        <div class="gauge-label">${escapeText(windowLabel)}</div>
      </div>
    </div>
    <div class="gauge-name">${escapeText(gaugeName)}</div>
    <div class="gauge-reset">${resetLine}</div>`;
}

function renderPace(usageState) {
  const sessionLimit = usageState.session;
  const percentPerHour = usageState.percentPerHour;
  let paceKind = 'waiting';
  let paceTitle = 'Pace appears after a few readings';
  let paceDetail = 'AirBar reads usage every 3 minutes; the pace needs about 10 minutes of readings in this session.';

  if (sessionLimit && usageState.projectedLimitAt) {
    const isCritical = sessionLimit.percent >= usageState.criticalPercent;
    paceKind = isCritical ? 'critical' : 'warning';
    paceTitle = `Runs out around ${formatClock(usageState.projectedLimitAt)}`;
    paceDetail = `At about ${Math.round(percentPerHour)}% an hour, the session reaches 100% before it resets at ${formatReset(sessionLimit.resetsAt)}.`;
  } else if (sessionLimit && percentPerHour !== null && percentPerHour !== undefined) {
    paceKind = 'calm';
    const hoursLeft = sessionLimit.resetsAt ? Math.max(0, (new Date(sessionLimit.resetsAt) - Date.now()) / 3600000) : 0;
    const percentAtReset = Math.min(100, Math.round(sessionLimit.percent + percentPerHour * hoursLeft));
    paceTitle = percentPerHour < 0.5 ? 'Quiet session' : 'On pace';
    paceDetail = percentPerHour < 0.5
      ? 'Hardly any use in the last hour.'
      : `About ${Math.round(percentPerHour)}% an hour, so roughly ${percentAtReset}% by the ${formatReset(sessionLimit.resetsAt)} reset.`;
  }

  usageUi.paceCard.className = `pace-card glass-card is-${paceKind === 'critical' ? 'critical' : paceKind}`;
  usageUi.paceIcon.innerHTML = PACE_ICONS[paceKind === 'critical' ? 'warning' : paceKind];
  usageUi.paceTitle.textContent = paceTitle;
  usageUi.paceDetail.textContent = paceDetail;
}

/** Usage over the 5-hour window: what was used so far, and a dashed line on to the reset at the current pace. */
function renderSessionChart(usageState) {
  const sessionLimit = usageState.session;
  const historyPoints = usageState.history || [];
  if (!sessionLimit || !sessionLimit.resetsAt || historyPoints.length === 0) {
    usageUi.sessionChart.innerHTML = '<p class="chart-empty">The chart fills in as AirBar reads this session.</p>';
    return;
  }

  const chartWidth = 356;
  const chartHeight = 92;
  const resetTime = new Date(sessionLimit.resetsAt).getTime();
  const windowStart = resetTime - SESSION_HOURS * 3600000;
  const nowTime = Date.now();
  const xFor = (pointTime) => ((Math.min(Math.max(pointTime, windowStart), resetTime) - windowStart) / (resetTime - windowStart)) * chartWidth;
  const yFor = (usagePercent) => chartHeight - (Math.min(100, Math.max(0, usagePercent)) / 100) * chartHeight;
  const lineColor = usageColor(sessionLimit.percent, usageState);

  const usedPoints = historyPoints.map((historyPoint) => [xFor(new Date(historyPoint.readAt).getTime()), yFor(historyPoint.percent)]);
  const lastUsedPoint = usedPoints[usedPoints.length - 1];
  const usedLine = usedPoints.map(([pointX, pointY], pointIndex) => `${pointIndex === 0 ? 'M' : 'L'}${pointX.toFixed(1)} ${pointY.toFixed(1)}`).join(' ');
  const usedArea = `${usedLine} L${lastUsedPoint[0].toFixed(1)} ${chartHeight} L${usedPoints[0][0].toFixed(1)} ${chartHeight} Z`;

  let paceLine = '';
  if (usageState.percentPerHour > 0) {
    const paceEndTime = usageState.projectedLimitAt ? new Date(usageState.projectedLimitAt).getTime() : resetTime;
    const paceEndPercent = usageState.projectedLimitAt ? 100 : sessionLimit.percent + usageState.percentPerHour * ((resetTime - nowTime) / 3600000);
    paceLine = `<path d="M${lastUsedPoint[0].toFixed(1)} ${lastUsedPoint[1].toFixed(1)} L${xFor(paceEndTime).toFixed(1)} ${yFor(paceEndPercent).toFixed(1)}"
      fill="none" stroke="var(--text-muted)" stroke-width="1.5" stroke-dasharray="4 3"/>`;
  }

  const nowX = xFor(nowTime);
  const spokenSummary = `This session: ${Math.round(sessionLimit.percent)}% used, resets at ${formatReset(sessionLimit.resetsAt)}.`;
  usageUi.sessionChart.innerHTML = `<svg viewBox="0 0 ${chartWidth} ${chartHeight + 18}" role="img" aria-label="${escapeText(spokenSummary)}">
    <defs>
      <linearGradient id="usedFill" x1="0" y1="0" x2="0" y2="1">
        <stop offset="0" stop-color="${lineColor}" stop-opacity="0.35"/>
        <stop offset="1" stop-color="${lineColor}" stop-opacity="0"/>
      </linearGradient>
    </defs>
    <line x1="0" x2="${chartWidth}" y1="0.5" y2="0.5" stroke="var(--usage-critical)" stroke-opacity="0.35" stroke-dasharray="2 3"/>
    <text x="${chartWidth}" y="-3" text-anchor="end">100%</text>
    <line x1="0" x2="${chartWidth}" y1="${chartHeight}" y2="${chartHeight}" stroke="rgba(255,255,255,0.1)"/>
    <line x1="${nowX.toFixed(1)}" x2="${nowX.toFixed(1)}" y1="0" y2="${chartHeight}" stroke="rgba(255,255,255,0.14)"/>
    <path d="${usedArea}" fill="url(#usedFill)"/>
    <path d="${usedLine}" fill="none" stroke="${lineColor}" stroke-width="2" stroke-linejoin="round" stroke-linecap="round"/>
    ${paceLine}
    <circle cx="${lastUsedPoint[0].toFixed(1)}" cy="${lastUsedPoint[1].toFixed(1)}" r="3.5" fill="${lineColor}"/>
    <text x="0" y="${chartHeight + 14}">${escapeText(formatClock(new Date(windowStart).toISOString()))}</text>
    <text x="${Math.min(Math.max(nowX, 40), chartWidth - 40).toFixed(1)}" y="${chartHeight + 14}" text-anchor="middle">now</text>
    <text x="${chartWidth}" y="${chartHeight + 14}" text-anchor="end">reset ${escapeText(formatClock(sessionLimit.resetsAt))}</text>
  </svg>`;
}

function renderModelLimits(usageState) {
  const modelLimits = usageState.modelLimits || [];
  usageUi.modelCard.classList.toggle('is-hidden', modelLimits.length === 0);
  usageUi.modelRows.innerHTML = modelLimits.map((modelLimit) => `<li class="model-row">
      <span class="model-name" title="${escapeText(modelLimit.label)}">${escapeText(modelLimit.label)}</span>
      <span class="model-bar"><span class="model-bar-fill" style="width: ${Math.min(100, modelLimit.percent).toFixed(1)}%; background: ${modelLimit.percent >= usageState.warningPercent ? usageColor(modelLimit.percent, usageState) : 'var(--usage-model)'}"></span></span>
      <span class="model-percent">${Math.round(modelLimit.percent)}%</span>
      ${modelLimit.resetsAt ? `<span class="model-reset">resets ${escapeText(formatReset(modelLimit.resetsAt))}</span>` : ''}
    </li>`).join('');
}

function renderUsage(usageState) {
  usageUi.planBadge.textContent = usageState.planName || '';
  usageUi.planBadge.classList.toggle('is-visible', Boolean(usageState.planName));
  usageUi.readTime.textContent = usageState.readAt ? `${usageState.isStale ? 'Last read' : 'Read'} ${formatClock(usageState.readAt)}` : '';
  usageUi.readTime.classList.toggle('is-stale', usageState.isStale);
  usageUi.refreshButton.classList.toggle('is-busy', Boolean(usageState.isRefreshing));
  usageUi.stateNote.textContent = usageState.problemText || '';
  usageUi.stateNote.classList.toggle('is-visible', Boolean(usageState.problemText));

  renderGauge(usageUi.sessionGauge, usageState.session, 'Session', '5 hours', usageState, Boolean(usageState.projectedLimitAt));
  renderGauge(usageUi.weeklyGauge, usageState.weekly, 'Week', '7 days', usageState, false);
  renderPace(usageState);
  renderSessionChart(usageState);
  renderModelLimits(usageState);
}

usageUi.refreshButton.addEventListener('click', () => {
  usageUi.refreshButton.classList.add('is-busy');
  postToUsageHost({ type: 'refresh' });
});

document.addEventListener('keydown', (keyEvent) => {
  if (keyEvent.key === 'Escape') postToUsageHost({ type: 'hide' });
});

if (usageBridge) {
  usageBridge.addEventListener('message', (messageEvent) => {
    const hostMessage = messageEvent.data;
    if (!hostMessage) return;
    if (hostMessage.type === 'state') renderUsage(hostMessage.state);
    else if (hostMessage.type === 'shown') replayEntrance();
  });
}

postToUsageHost({ type: 'ready' });
