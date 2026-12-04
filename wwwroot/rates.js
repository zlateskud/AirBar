'use strict';

/* The rates popup. Everything it shows arrives from the host as a snapshot (see RatesService.cs); the page draws it
   and sends back the viewer's choices: currency, best office or my office, which office is mine, banks only,
   refresh, hide. Rates are always one office's own pair, smaller first, as on an exchange board. */

const hostBridge = window.chrome && window.chrome.webview ? window.chrome.webview : null;
const CHOOSER_ROW_LIMIT = 60;

const ICON_PATHS = {
  arrowUp: 'M8 12.5v-9M4 7.5l4-4 4 4',
  arrowDown: 'M8 3.5v9M4 8.5l4 4 4-4',
  equals: 'M4.5 6h7M4.5 10h7',
};
const STAR_PATH = 'M8 2.2l1.8 3.7 4 .6-2.9 2.8.7 4-3.6-1.9-3.6 1.9.7-4L2.2 6.5l4-.6z';

const ratesUi = {
  currencySwitch: document.getElementById('currencySwitch'),
  dayLabel: document.getElementById('dayLabel'),
  stateNote: document.getElementById('stateNote'),
  officeMode: document.getElementById('officeMode'),
  officeCurrency: document.getElementById('officeCurrency'),
  officeTitle: document.getElementById('officeTitle'),
  officeKindLine: document.getElementById('officeKindLine'),
  officeBuy: document.getElementById('officeBuy'),
  officeSell: document.getElementById('officeSell'),
  officeBuyChange: document.getElementById('officeBuyChange'),
  officeSellChange: document.getElementById('officeSellChange'),
  officeExplain: document.getElementById('officeExplain'),
  officeBetter: document.getElementById('officeBetter'),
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
  officialTomorrowLabel: document.getElementById('officialTomorrowLabel'),
  forecastReason: document.getElementById('forecastReason'),
  forecastScore: document.getElementById('forecastScore'),
  boardRows: document.getElementById('boardRows'),
  boardNote: document.getElementById('boardNote'),
  chooserToggle: document.getElementById('chooserToggle'),
  chooser: document.getElementById('chooser'),
  chooserSearch: document.getElementById('chooserSearch'),
  chooserRows: document.getElementById('chooserRows'),
  historyChart: document.getElementById('historyChart'),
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

function currencySymbol(currency) {
  return { EUR: '€', USD: '$', GBP: '£' }[currency] || currency;
}

const TRIANGLE_UP_PATH = 'M8 3l5.5 9.5h-11z';
const TRIANGLE_DOWN_PATH = 'M2.5 3.5h11L8 13z';

/** The change since yesterday as a chip: ▲.02 red, ▼.02 green, = grey; empty when there is nothing to compare with. */
function changeHtml(rateChange, decimals) {
  if (rateChange === null || rateChange === undefined) return '';
  const changeDirection = Math.sign(Number(rateChange.toFixed(decimals)));
  if (changeDirection === 0) return '<span class="change is-flat" title="the same as yesterday">= same</span>';
  const directionName = changeDirection > 0 ? 'up' : 'down';
  const trianglePath = changeDirection > 0 ? TRIANGLE_UP_PATH : TRIANGLE_DOWN_PATH;
  return `<span class="change is-${directionName}" title="${directionName} since yesterday"><svg viewBox="0 0 16 16" aria-hidden="true"><path d="${trianglePath}" fill="currentColor"/></svg>${formatRate(Math.abs(rateChange), decimals)}</span>`;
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

  const hasRates = Boolean(ratesSnapshot.shownOffice);
  document.body.classList.toggle('is-empty', !hasRates);
  const stateText = ratesSnapshot.problemText || (ratesSnapshot.isLoading ? 'Loading today’s rates from curs.md…' : '');
  ratesUi.stateNote.textContent = stateText;
  ratesUi.stateNote.classList.toggle('is-visible', Boolean(stateText));
  if (!hasRates) return;

  renderOfficeCard(ratesSnapshot);
  ratesUi.typicalValue.innerHTML = ratesSnapshot.typicalBankSell === null
    ? '–'
    : `${formatRate(ratesSnapshot.typicalBankSell, decimals)} ${changeHtml(ratesSnapshot.typicalBankSellChange, decimals)}`;
  ratesUi.officialValue.innerHTML = ratesSnapshot.officialToday === null
    ? '–'
    : `${formatRate(ratesSnapshot.officialToday, 4)} ${changeHtml(ratesSnapshot.officialTodayChange, 4)}`;

  renderForecast(ratesSnapshot);
  renderBoard(ratesSnapshot);
  renderChooser();
  renderHistory(ratesSnapshot);

  const sourceNote = `${ratesSnapshot.officeCount} ${ratesSnapshot.isBanksOnly ? 'banks' : 'offices'}`;
  ratesUi.sources.innerHTML = `<a href="https://www.curs.md/ro/curs_valutar_banci" target="_blank" rel="noopener">curs.md</a> · <a href="https://www.bnm.md/en/official_exchange_rates" target="_blank" rel="noopener">bnm.md</a> · ${escapeHtml(sourceNote)}`;
}

/** The shown office: its two rates as on its board, its own changes, and a plain-words reading of them. */
function renderOfficeCard(ratesSnapshot) {
  const decimals = ratesSnapshot.decimals;
  const shownOffice = ratesSnapshot.shownOffice;
  const symbol = currencySymbol(ratesSnapshot.currency);
  const hasMyOffice = Boolean(ratesSnapshot.myOfficeName);

  for (const modeButton of ratesUi.officeMode.querySelectorAll('button')) {
    const isMineButton = modeButton.dataset.mode === 'mine';
    modeButton.classList.toggle('is-active', isMineButton === ratesSnapshot.isMyOfficeShown);
    modeButton.title = isMineButton && !hasMyOffice ? 'Pick your office with ☆ on the board below' : '';
  }

  ratesUi.officeCurrency.textContent = ratesSnapshot.currency;
  ratesUi.officeTitle.innerHTML = `${ratesSnapshot.isMyOfficeShown ? `<svg class="title-star" viewBox="0 0 16 16" aria-hidden="true"><path d="${STAR_PATH}"/></svg>` : ''}<span class="office-title-name">${escapeHtml(shownOffice.name)}</span>`;
  ratesUi.officeTitle.title = shownOffice.name;
  ratesUi.officeKindLine.textContent = `${shownOffice.isBank ? 'Bank' : 'Exchange office'} · ${ratesSnapshot.isMyOfficeShown ? 'my office' : 'best today'}`;
  ratesUi.officeBuy.textContent = formatRate(shownOffice.buy, decimals);
  ratesUi.officeSell.textContent = formatRate(shownOffice.sell, decimals);
  ratesUi.officeBuyChange.innerHTML = changeHtml(shownOffice.buyChange, decimals);
  ratesUi.officeSellChange.innerHTML = changeHtml(shownOffice.sellChange, decimals);
  ratesUi.officeExplain.textContent =
    `You give ${formatRate(shownOffice.sell, decimals)} lei for 1 ${symbol}, or get ${formatRate(shownOffice.buy, decimals)} lei for 1 ${symbol}. The bigger number is always what a ${symbol} costs you.`;

  const bestOffice = ratesSnapshot.boardOffices.length > 0 ? ratesSnapshot.boardOffices[0] : null;
  const betterText = ratesSnapshot.isMyOfficeShown && bestOffice && bestOffice.name !== shownOffice.name && bestOffice.sell < shownOffice.sell
    ? `${bestOffice.name} sells ${formatRate(shownOffice.sell - bestOffice.sell, decimals)} cheaper today.`
    : '';
  ratesUi.officeBetter.textContent = betterText;
  ratesUi.officeBetter.classList.toggle('is-visible', Boolean(betterText));
}

function starButtonHtml(officeRates, myOfficeName) {
  const isMine = officeRates.name === myOfficeName;
  const actionText = isMine ? 'Not my office any more' : 'Make this my office';
  return `<button type="button" class="star-button${isMine ? ' is-mine' : ''}" data-office="${escapeHtml(officeRates.name)}" aria-label="${escapeHtml(`${actionText}: ${officeRates.name}`)}" title="${escapeHtml(actionText)}">
      <svg viewBox="0 0 16 16" aria-hidden="true"><path d="${STAR_PATH}"/></svg>
    </button>`;
}

function boardRowHtml(officeRates, ratesSnapshot) {
  const decimals = ratesSnapshot.decimals;
  const isBest = officeRates.name === ratesSnapshot.bestOfficeName;
  const isMine = officeRates.name === ratesSnapshot.myOfficeName;
  const chips = `${isBest ? '<span class="board-chip is-best">best</span>' : ''}${isMine ? '<span class="board-chip is-mine">mine</span>' : ''}`;
  return `<li class="board-row${isMine ? ' is-mine' : ''}">
      <span class="board-office" title="${escapeHtml(`${officeRates.name} · ${officeRates.isBank ? 'bank' : 'exchange office'}`)}"><span class="board-office-name">${escapeHtml(officeRates.name)}</span>${chips}</span>
      <span class="board-number is-buy">${formatRate(officeRates.buy, decimals)}</span>
      <span class="board-number">${formatRate(officeRates.sell, decimals)}</span>
      ${starButtonHtml(officeRates, ratesSnapshot.myOfficeName)}
    </li>`;
}

/** The best offices as on a street board (office · cump. · vânz.), with mine added when it is not among them. */
function renderBoard(ratesSnapshot) {
  ratesUi.boardRows.innerHTML = ratesSnapshot.boardOffices.map((officeRates) => boardRowHtml(officeRates, ratesSnapshot)).join('');
  ratesUi.boardNote.textContent = ratesSnapshot.myOfficeName ? 'cheapest vânzare first' : 'tap ☆ to make an office yours';
}

/** Every office for the currency, filtered by the search box, so any office can become "my office". */
function renderChooser() {
  const ratesSnapshot = latestSnapshot;
  if (!ratesSnapshot || !ratesUi.chooser.classList.contains('is-open')) return;
  const searchText = ratesUi.chooserSearch.value.trim().toLocaleLowerCase();
  const matchingOffices = ratesSnapshot.allOffices
    .filter((officeRates) => !searchText || officeRates.name.toLocaleLowerCase().includes(searchText))
    .slice(0, CHOOSER_ROW_LIMIT);
  ratesUi.chooserRows.innerHTML = matchingOffices.length
    ? matchingOffices.map((officeRates) => boardRowHtml(officeRates, ratesSnapshot)).join('')
    : '<li class="chooser-empty">No office matches.</li>';
}

function renderForecast(ratesSnapshot) {
  const ratesForecast = ratesSnapshot.forecast;
  const direction = ratesForecast.direction;
  const directionName = direction > 0 ? 'up' : direction < 0 ? 'down' : 'flat';
  const kind = ratesForecast.kind;

  ratesUi.forecastCard.className = `forecast-card glass-card${kind === 'likely' ? ` is-likely-${directionName}` : ''}`;
  ratesUi.forecastBadge.className = `forecast-badge is-${kind} is-${directionName}`;
  const badgeIconName = direction > 0 ? 'arrowUp' : direction < 0 ? 'arrowDown' : 'equals';
  ratesUi.forecastBadge.innerHTML = iconSvg(badgeIconName, 2.4);
  ratesUi.forecastDay.textContent = ratesSnapshot.nextDayName === 'Tomorrow'
    ? `Tomorrow, ${ratesSnapshot.tomorrowLabel}`
    : `Next working day, ${ratesSnapshot.tomorrowLabel}`;
  ratesUi.officialTomorrowLabel.textContent = `BNM set ${ratesSnapshot.nextDayName.toLowerCase()} at`;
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

ratesUi.currencySwitch.addEventListener('click', (clickEvent) => {
  const currencyButton = clickEvent.target.closest('[data-currency]');
  if (currencyButton) postToHost({ type: 'currency', currency: currencyButton.dataset.currency });
});

ratesUi.officeMode.addEventListener('click', (clickEvent) => {
  const modeButton = clickEvent.target.closest('[data-mode]');
  if (!modeButton || !latestSnapshot) return;
  const wantsMine = modeButton.dataset.mode === 'mine';
  if (wantsMine && !latestSnapshot.myOfficeName) {
    // No office picked yet: open the full list so one can be starred.
    ratesUi.chooser.classList.add('is-open');
    ratesUi.chooserToggle.textContent = 'Hide the list';
    renderChooser();
    ratesUi.chooserSearch.focus();
    return;
  }
  postToHost({ type: 'officeMode', mine: wantsMine });
});

/** A star on any board row makes that office mine, or, on my own office, lets it go. */
function handleStarClick(clickEvent) {
  const starButton = clickEvent.target.closest('[data-office]');
  if (!starButton || !latestSnapshot) return;
  const officeName = starButton.dataset.office;
  postToHost({ type: 'myOffice', name: officeName === latestSnapshot.myOfficeName ? null : officeName });
}

ratesUi.boardRows.addEventListener('click', handleStarClick);
ratesUi.chooserRows.addEventListener('click', handleStarClick);

ratesUi.chooserToggle.addEventListener('click', () => {
  const isOpen = ratesUi.chooser.classList.toggle('is-open');
  ratesUi.chooserToggle.textContent = isOpen ? 'Hide the list' : 'All offices…';
  renderChooser();
  if (isOpen) ratesUi.chooserSearch.focus();
});

ratesUi.chooserSearch.addEventListener('input', renderChooser);

ratesUi.banksOnlyToggle.addEventListener('change', () => postToHost({ type: 'banksOnly', value: ratesUi.banksOnlyToggle.checked }));

ratesUi.refreshButton.addEventListener('click', () => {
  ratesUi.refreshButton.disabled = true;
  postToHost({ type: 'refresh' });
});

document.addEventListener('keydown', (keyEvent) => {
  const isTyping = document.activeElement === ratesUi.chooserSearch;
  if (keyEvent.key === 'Escape') {
    if (isTyping && ratesUi.chooserSearch.value) {
      ratesUi.chooserSearch.value = '';
      renderChooser();
      return;
    }
    postToHost({ type: 'hide' });
  } else if (!isTyping && (keyEvent.key === 'ArrowLeft' || keyEvent.key === 'ArrowRight') && latestSnapshot) {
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
