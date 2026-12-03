'use strict';

/* The rates popup. Everything it shows arrives from the host as a snapshot (see RatesService.cs);
   the page only draws it and sends back the viewer's choices: currency, banks only, refresh, hide. */

const hostBridge = window.chrome && window.chrome.webview ? window.chrome.webview : null;

const ICON_PATHS = {
  trendUp: 'M2.5 11.5l4-4 2.5 2.5 4.5-4.5M9.5 5.5h4v4',
  trendDown: 'M2.5 4.5l4 4 2.5-2.5 4.5 4.5M9.5 10.5h4v-4',
  trendFlat: 'M2.5 8h11',
  arrowUp: 'M8 12.5v-9M4 7.5l4-4 4 4',
  arrowDown: 'M8 3.5v9M4 8.5l4 4 4-4',
  dash: 'M4.5 8h7',
};

const ratesUi = {
  currencySwitch: document.getElementById('currencySwitch'),
  dayLabel: document.getElementById('dayLabel'),
  stateNote: document.getElementById('stateNote'),
  payLabel: document.getElementById('payLabel'),
  payRate: document.getElementById('payRate'),
  payChange: document.getElementById('payChange'),
  payOffice: document.getElementById('payOffice'),
  payMore: document.getElementById('payMore'),
  getLabel: document.getElementById('getLabel'),
  getRate: document.getElementById('getRate'),
  getChange: document.getElementById('getChange'),
  getOffice: document.getElementById('getOffice'),
  getMore: document.getElementById('getMore'),
  typicalValue: document.getElementById('typicalValue'),
  officialValue: document.getElementById('officialValue'),
  forecastCard: document.getElementById('forecastCard'),
  forecastBadge: document.getElementById('forecastBadge'),
  forecastDay: document.getElementById('forecastDay'),
  forecastTitle: document.getElementById('forecastTitle'),
  forecastPercentBlock: document.getElementById('forecastPercentBlock'),
  forecastPercent: document.getElementById('forecastPercent'),
  forecastMeter: document.getElementById('forecastMeter'),
  forecastMeterFill: document.getElementById('forecastMeterFill'),
  officialTomorrow: document.getElementById('officialTomorrow'),
  officialTomorrowValue: document.getElementById('officialTomorrowValue'),
  forecastReason: document.getElementById('forecastReason'),
  forecastScore: document.getElementById('forecastScore'),
  historyChart: document.getElementById('historyChart'),
  buyColumnTitle: document.getElementById('buyColumnTitle'),
  sellColumnTitle: document.getElementById('sellColumnTitle'),
  sellerRows: document.getElementById('sellerRows'),
  buyerRows: document.getElementById('buyerRows'),
  banksOnlyToggle: document.getElementById('banksOnlyToggle'),
  sources: document.getElementById('sources'),
  refreshButton: document.getElementById('refreshButton'),
};

let latestSnapshot = null;

function postToHost(hostMessage) {
  if (hostBridge) hostBridge.postMessage(hostMessage);
}

function escapeHtml(text) {
  return String(text).replace(/[&<>"']/g, (character) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[character]));
}

function iconSvg(pathName, strokeWidth = 2.2) {
  return `<svg viewBox="0 0 16 16" aria-hidden="true"><path d="${ICON_PATHS[pathName]}" fill="none" stroke="currentColor" stroke-width="${strokeWidth}" stroke-linecap="round" stroke-linejoin="round"/></svg>`;
}

function formatRate(rate, decimals) {
  return Number(rate).toFixed(decimals);
}

/** A trend arrow and the size of the move; empty when there is nothing to compare with. */
function changeHtml(rateChange, decimals) {
  if (rateChange === null || rateChange === undefined) return '';
  const changeDirection = Math.sign(rateChange);
  const directionName = changeDirection > 0 ? 'up' : changeDirection < 0 ? 'down' : 'flat';
  const iconName = changeDirection > 0 ? 'trendUp' : changeDirection < 0 ? 'trendDown' : 'trendFlat';
  const spokenChange = changeDirection > 0 ? 'up' : changeDirection < 0 ? 'down' : 'unchanged';
  return `<span class="change is-${directionName}" title="${spokenChange} since yesterday">${iconSvg(iconName)}${formatRate(Math.abs(rateChange), decimals)}</span>`;
}

function othersText(bestOffer) {
  if (bestOffer.otherOfficesAtSameRate === 1) return 'and 1 more at this rate';
  if (bestOffer.otherOfficesAtSameRate > 1) return `and ${bestOffer.otherOfficesAtSameRate} more at this rate`;
  return bestOffer.nextBestRate !== null ? `next best ${formatRate(bestOffer.nextBestRate, latestSnapshot.decimals)}` : '';
}

function renderSnapshot(ratesSnapshot) {
  latestSnapshot = ratesSnapshot;
  const decimals = ratesSnapshot.decimals;
  const currency = ratesSnapshot.currency;

  ratesUi.currencySwitch.innerHTML = ratesSnapshot.currencies.map((currencyCode) =>
    `<button type="button" role="tab" data-currency="${escapeHtml(currencyCode)}" class="${currencyCode === currency ? 'is-active' : ''}" aria-selected="${currencyCode === currency}">${escapeHtml(currencyCode)}</button>`).join('');
  const updatedTime = ratesSnapshot.updatedAt ? new Date(ratesSnapshot.updatedAt).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' }) : '';
  ratesUi.dayLabel.innerHTML = `${escapeHtml(ratesSnapshot.todayLabel)}${updatedTime ? `<br>${escapeHtml(updatedTime)}` : ''}`;
  ratesUi.banksOnlyToggle.checked = ratesSnapshot.isBanksOnly;
  ratesUi.refreshButton.disabled = false;

  const hasRates = Boolean(ratesSnapshot.pay && ratesSnapshot.get);
  document.body.classList.toggle('is-empty', !hasRates);
  const stateText = ratesSnapshot.problemText || (ratesSnapshot.isLoading ? 'Loading today’s rates from curs.md…' : '');
  ratesUi.stateNote.textContent = stateText;
  ratesUi.stateNote.classList.toggle('is-visible', Boolean(stateText));
  if (!hasRates) return;

  ratesUi.payLabel.textContent = `You pay for 1 ${currency}`;
  ratesUi.payRate.textContent = formatRate(ratesSnapshot.pay.rate, decimals);
  ratesUi.payChange.innerHTML = changeHtml(ratesSnapshot.payChange, decimals);
  ratesUi.payOffice.textContent = ratesSnapshot.pay.officeName;
  ratesUi.payOffice.title = ratesSnapshot.pay.officeName;
  ratesUi.payMore.textContent = othersText(ratesSnapshot.pay);
  ratesUi.getLabel.textContent = `You get for 1 ${currency}`;
  ratesUi.getRate.textContent = formatRate(ratesSnapshot.get.rate, decimals);
  ratesUi.getChange.innerHTML = changeHtml(ratesSnapshot.getChange, decimals);
  ratesUi.getOffice.textContent = ratesSnapshot.get.officeName;
  ratesUi.getOffice.title = ratesSnapshot.get.officeName;
  ratesUi.getMore.textContent = othersText(ratesSnapshot.get);

  ratesUi.typicalValue.innerHTML = ratesSnapshot.typicalBankSell === null
    ? '–'
    : `${formatRate(ratesSnapshot.typicalBankSell, decimals)} ${changeHtml(ratesSnapshot.typicalBankSellChange, decimals)}`;
  ratesUi.officialValue.innerHTML = ratesSnapshot.officialToday === null
    ? '–'
    : `${formatRate(ratesSnapshot.officialToday, 4)} ${changeHtml(ratesSnapshot.officialTodayChange, 4)}`;

  renderForecast(ratesSnapshot);
  renderHistory(ratesSnapshot);
  renderOffices();

  const sourceNote = `${ratesSnapshot.officeCount} ${ratesSnapshot.isBanksOnly ? 'banks' : 'offices'}`;
  ratesUi.sources.innerHTML = `<a href="https://www.curs.md/ro/curs_valutar_banci" target="_blank" rel="noopener">curs.md</a> · <a href="https://www.bnm.md/en/official_exchange_rates" target="_blank" rel="noopener">bnm.md</a> · ${escapeHtml(sourceNote)}`;
}

function renderForecast(ratesSnapshot) {
  const ratesForecast = ratesSnapshot.forecast;
  const direction = ratesForecast.direction;
  const directionName = direction > 0 ? 'up' : direction < 0 ? 'down' : 'flat';
  const kind = ratesForecast.kind;

  ratesUi.forecastCard.className = `forecast-card glass-card${kind === 'likely' ? ` is-likely-${directionName}` : ''}`;
  ratesUi.forecastBadge.className = `forecast-badge is-${kind} is-${directionName}`;
  const badgeIconName = direction > 0 ? 'arrowUp' : direction < 0 ? 'arrowDown' : 'dash';
  ratesUi.forecastBadge.innerHTML = iconSvg(badgeIconName, 2.4);
  ratesUi.forecastDay.textContent = `Tomorrow, ${ratesSnapshot.tomorrowLabel}`;
  const directionWord = direction > 0 ? 'up' : 'down';
  ratesUi.forecastTitle.textContent = kind === 'likely' ? `Likely ${directionWord}` : kind === 'lean' ? `Leaning ${directionWord}` : 'No clear lean';

  const hasPercent = kind !== 'none';
  ratesUi.forecastPercentBlock.hidden = !hasPercent;
  ratesUi.forecastMeter.hidden = !hasPercent;
  ratesUi.forecastPercent.textContent = `${ratesForecast.rightPercent}%`;
  ratesUi.forecastMeterFill.style.width = `${ratesForecast.rightPercent}%`;
  ratesUi.forecastMeterFill.className = `forecast-meter-fill is-${directionName}${kind === 'lean' ? ' is-lean' : ''}`;

  const hasOfficialTomorrow = ratesSnapshot.officialTomorrow !== null;
  ratesUi.officialTomorrow.classList.toggle('is-visible', hasOfficialTomorrow);
  if (hasOfficialTomorrow) {
    ratesUi.officialTomorrowValue.innerHTML = `${formatRate(ratesSnapshot.officialTomorrow, 4)} ${changeHtml(ratesSnapshot.officialTomorrowChange, 4)}`;
  }

  const testedNote = ratesSnapshot.currency === 'EUR' ? '' : ' (tested on the euro)';
  ratesUi.forecastReason.textContent = ratesForecast.reason + (hasPercent ? testedNote : '');
  const forecastScore = ratesSnapshot.score;
  ratesUi.forecastScore.textContent = forecastScore.judgedCount >= 5
    ? `AirBar’s own record for ${ratesSnapshot.currency}: right ${forecastScore.rightCount} of the last ${forecastScore.judgedCount}.`
    : 'AirBar keeps score of its own forecasts; the record shows here after a few days.';
}

/** Three lines over 30 days: banks' typical rate, the cheapest office and BNM, on a shared scale. */
function renderHistory(ratesSnapshot) {
  const historyPoints = ratesSnapshot.history;
  const decimals = ratesSnapshot.decimals;
  const chartedRates = historyPoints.flatMap((historyPoint) => [historyPoint.cheapestSell, historyPoint.typicalBankSell, historyPoint.official]).filter((rate) => rate !== null);
  if (chartedRates.length < 2) {
    ratesUi.historyChart.innerHTML = '<p class="forecast-score">The chart fills in as past days load.</p>';
    return;
  }

  const chartWidth = 360;
  const chartHeight = 86;
  const axisWidth = 34;
  const plotWidth = chartWidth - axisWidth;
  const lowestRate = Math.min(...chartedRates);
  const highestRate = Math.max(...chartedRates);
  const ratePadding = Math.max((highestRate - lowestRate) * 0.12, lowestRate * 0.0005);
  const scaleBottom = lowestRate - ratePadding;
  const scaleTop = highestRate + ratePadding;
  const xFor = (pointIndex) => axisWidth + (pointIndex * plotWidth) / Math.max(1, historyPoints.length - 1);
  const yFor = (rate) => ((scaleTop - rate) / (scaleTop - scaleBottom)) * chartHeight;

  const linePath = (rateOf) => {
    let pathText = '';
    let isPenDown = false;
    historyPoints.forEach((historyPoint, pointIndex) => {
      const rate = rateOf(historyPoint);
      if (rate === null) {
        isPenDown = false;
        return;
      }
      pathText += `${isPenDown ? 'L' : 'M'}${xFor(pointIndex).toFixed(1)} ${yFor(rate).toFixed(1)} `;
      isPenDown = true;
    });
    return pathText;
  };

  const gridRates = [0, 1, 2, 3].map((gridIndex) => scaleTop - ((scaleTop - scaleBottom) * (gridIndex + 0.5)) / 4);
  const gridMarkup = gridRates.map((gridRate) =>
    `<line x1="${axisWidth}" x2="${chartWidth}" y1="${yFor(gridRate).toFixed(1)}" y2="${yFor(gridRate).toFixed(1)}" stroke="#2c2c34"/>`
    + `<text x="0" y="${(yFor(gridRate) + 3).toFixed(1)}">${formatRate(gridRate, decimals)}</text>`).join('');
  const lastIndex = historyPoints.length - 1;
  const lastPoint = historyPoints[lastIndex];
  const endDots = [[lastPoint.typicalBankSell, '#ffb44d'], [lastPoint.cheapestSell, '#6cb6ff']]
    .filter(([rate]) => rate !== null)
    .map(([rate, dotColor]) => `<circle cx="${xFor(lastIndex).toFixed(1)}" cy="${yFor(rate).toFixed(1)}" r="3.2" fill="${dotColor}"/>`).join('');
  const middleIndex = Math.floor(lastIndex / 2);
  const dayLabels = `<text x="${axisWidth}" y="${chartHeight + 16}">${escapeHtml(historyPoints[0].date)}</text>`
    + `<text x="${xFor(middleIndex).toFixed(1)}" y="${chartHeight + 16}" text-anchor="middle">${escapeHtml(historyPoints[middleIndex].date)}</text>`
    + `<text x="${chartWidth}" y="${chartHeight + 16}" text-anchor="end">today</text>`;

  const spokenSummary = `${ratesSnapshot.currency} over the last 30 days, between ${formatRate(lowestRate, decimals)} and ${formatRate(highestRate, decimals)} lei.`;
  ratesUi.historyChart.innerHTML = `<svg viewBox="0 0 ${chartWidth} ${chartHeight + 20}" role="img" aria-label="${escapeHtml(spokenSummary)}">
    ${gridMarkup}
    <path d="${linePath((historyPoint) => historyPoint.official)}" fill="none" stroke="#9d9ba8" stroke-width="1.5" stroke-dasharray="4 3"/>
    <path d="${linePath((historyPoint) => historyPoint.typicalBankSell)}" fill="none" stroke="#ffb44d" stroke-width="2" stroke-linejoin="round"/>
    <path d="${linePath((historyPoint) => historyPoint.cheapestSell)}" fill="none" stroke="#6cb6ff" stroke-width="2" stroke-linejoin="round"/>
    ${endDots}
    ${dayLabels}
  </svg>`;
}

/** Both sides at once: where to buy (lowest vânzare) and where to sell (highest cumpărare). */
function renderOffices() {
  const ratesSnapshot = latestSnapshot;
  if (!ratesSnapshot || !ratesSnapshot.pay) return;
  ratesUi.buyColumnTitle.textContent = `Buy ${ratesSnapshot.currency}`;
  ratesUi.sellColumnTitle.textContent = `Sell ${ratesSnapshot.currency}`;
  const officeRowsHtml = (shownOffers) => shownOffers.map((officeOffer) => `<li class="office-row">
      <span class="office-name" title="${escapeHtml(`${officeOffer.name} · ${officeOffer.isBank ? 'bank' : 'exchange office'}`)}">${escapeHtml(officeOffer.name)}</span>
      <span class="office-rate">${formatRate(officeOffer.rate, ratesSnapshot.decimals)}</span>
    </li>`).join('');
  ratesUi.sellerRows.innerHTML = officeRowsHtml(ratesSnapshot.cheapestSellers);
  ratesUi.buyerRows.innerHTML = officeRowsHtml(ratesSnapshot.bestBuyers);
}

ratesUi.currencySwitch.addEventListener('click', (clickEvent) => {
  const currencyButton = clickEvent.target.closest('[data-currency]');
  if (currencyButton) postToHost({ type: 'currency', currency: currencyButton.dataset.currency });
});

ratesUi.banksOnlyToggle.addEventListener('change', () => postToHost({ type: 'banksOnly', value: ratesUi.banksOnlyToggle.checked }));

ratesUi.refreshButton.addEventListener('click', () => {
  ratesUi.refreshButton.disabled = true;
  postToHost({ type: 'refresh' });
});

document.addEventListener('keydown', (keyEvent) => {
  if (keyEvent.key === 'Escape') {
    postToHost({ type: 'hide' });
  } else if ((keyEvent.key === 'ArrowLeft' || keyEvent.key === 'ArrowRight') && latestSnapshot) {
    const currencies = latestSnapshot.currencies;
    const currentIndex = currencies.indexOf(latestSnapshot.currency);
    const stepDirection = keyEvent.key === 'ArrowRight' ? 1 : -1;
    postToHost({ type: 'currency', currency: currencies[(currentIndex + stepDirection + currencies.length) % currencies.length] });
  }
});

if (hostBridge) {
  hostBridge.addEventListener('message', (messageEvent) => {
    const hostMessage = messageEvent.data;
    if (!hostMessage) return;
    if (hostMessage.type === 'state') renderSnapshot(hostMessage.state);
    else if (hostMessage.type === 'shown') replayEntrance();
  });
}

postToHost({ type: 'ready' });
