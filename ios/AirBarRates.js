// AirBar Rates: the exchange rate widget of AirBar, for iPhone, made with the free Scriptable app.
//
// Home screen, small:   EUR, yesterday's two rates small above today's (the best office of the day),
//                       each rate's change since yesterday, the office and BNM's next working day.
// Home screen, medium:  the same for EUR and USD side by side.
// Lock screen:          a box under the clock (rectangular) or a line above it (inline).
//
// Widget "Parameter" (optional, long-press the widget → Edit Widget):
//   USD                  another currency (EUR, USD, RON, GBP)
//   EUR; Trust Exchange  another office of your own (any part of its name on curs.md)
//   best                 the best office of the day instead of your own
// Without a parameter it shows EUR at MY_OFFICE, marked ★ as on the taskbar.
//
// Reads curs.md and bnm.md straight from the phone; nothing else is sent anywhere.

const MY_OFFICE = "Deghest Filiala 3";
const CURS_MD_TABLE_URL = "https://www.curs.md/ro/ajax/block?block_name=bank_valute_table&referer=curs_valutar_banci";
const CURS_MD_PAGE_URL = "https://www.curs.md/ro/curs_valutar_banci";
const BNM_RATES_URL = "https://www.bnm.md/en/official_exchange_rates?get_xml=1&date=";

const TEAL = new Color("#5FD3B5");
const UP_RED = new Color("#FF6B6B");
const DOWN_GREEN = new Color("#4ADE80");
const SECONDARY_GREY = new Color("#93A09C");
const BUY_GREY = new Color("#C3CCC9");
const WHITE = Color.white();

const CURRENCY_SYMBOLS = { EUR: "€", USD: "$", GBP: "£", RON: "lei" };
const WEEKDAY_NAMES = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

const cacheFileManager = FileManager.local();
const cacheFolderPath = cacheFileManager.joinPath(cacheFileManager.documentsDirectory(), "airbar-rates");
if (!cacheFileManager.fileExists(cacheFolderPath)) {
  cacheFileManager.createDirectory(cacheFolderPath, true);
}

const widgetSettings = parseWidgetParameter(args.widgetParameter);
const widgetFamily = config.widgetFamily || "small";
const shownCurrencies = widgetFamily === "medium" || widgetFamily === "large"
  ? [widgetSettings.currency, widgetSettings.currency === "USD" ? "EUR" : "USD"]
  : [widgetSettings.currency];

const ratesWidget = await buildWidget();
if (config.runsInWidget) {
  Script.setWidget(ratesWidget);
} else if (widgetFamily === "medium") {
  await ratesWidget.presentMedium();
} else {
  await ratesWidget.presentSmall();
}
Script.complete();

// ---------- settings ----------

function parseWidgetParameter(widgetParameter) {
  const parameterParts = (widgetParameter || "").split(";").map((parameterPart) => parameterPart.trim()).filter(Boolean);
  let currency = "EUR";
  let officeNamePart = MY_OFFICE;
  for (const parameterPart of parameterParts) {
    if (parameterPart.toLowerCase() === "best") {
      officeNamePart = "";
    } else if (/^[A-Za-z]{3}$/.test(parameterPart)) {
      currency = parameterPart.toUpperCase();
    } else {
      officeNamePart = parameterPart;
    }
  }
  return { currency, officeNamePart };
}

// ---------- days ----------

function addDays(day, dayCount) {
  const shiftedDay = new Date(day.getFullYear(), day.getMonth(), day.getDate());
  shiftedDay.setDate(shiftedDay.getDate() + dayCount);
  return shiftedDay;
}

function twoDigits(dayPart) {
  return String(dayPart).padStart(2, "0");
}

function isoDayText(day) {
  return `${day.getFullYear()}-${twoDigits(day.getMonth() + 1)}-${twoDigits(day.getDate())}`;
}

function bnmDayText(day) {
  return `${twoDigits(day.getDate())}.${twoDigits(day.getMonth() + 1)}.${day.getFullYear()}`;
}

function isWorkingDay(day) {
  return day.getDay() !== 0 && day.getDay() !== 6;
}

// BNM sets the next working day's rate: from Friday on, that is Monday's.
function nextRateDay(today) {
  let candidateDay = addDays(today, 1);
  while (!isWorkingDay(candidateDay)) {
    candidateDay = addDays(candidateDay, 1);
  }
  return candidateDay;
}

function nextRateDayName(today, rateDay) {
  return isoDayText(rateDay) === isoDayText(addDays(today, 1)) ? "tomorrow" : WEEKDAY_NAMES[rateDay.getDay()];
}

// ---------- cache ----------

function cachePath(cacheName) {
  return cacheFileManager.joinPath(cacheFolderPath, cacheName + ".json");
}

function readCache(cacheName) {
  const cacheFilePath = cachePath(cacheName);
  if (!cacheFileManager.fileExists(cacheFilePath)) {
    return null;
  }
  try {
    return JSON.parse(cacheFileManager.readString(cacheFilePath));
  } catch (cacheReadError) {
    return null;
  }
}

function writeCache(cacheName, cachedValue) {
  cacheFileManager.writeString(cachePath(cacheName), JSON.stringify(cachedValue));
}

function removeOldCache(today) {
  const oldestKeptDayText = isoDayText(addDays(today, -7));
  for (const cacheFileName of cacheFileManager.listContents(cacheFolderPath)) {
    const cacheDayMatch = /(\d{4}-\d{2}-\d{2})/.exec(cacheFileName);
    if (cacheDayMatch && cacheDayMatch[1] < oldestKeptDayText) {
      cacheFileManager.remove(cacheFileManager.joinPath(cacheFolderPath, cacheFileName));
    }
  }
}

// ---------- curs.md ----------

// Every office's buy and sell per currency for the day: { "Comerțbank": { "EUR": [20.00, 20.06] }, ... }.
// Past days never change, so they are read once and kept; today's table is read on every refresh.
async function loadOfficeRates(day, isToday) {
  const cacheName = "curs-" + isoDayText(day);
  const cachedOfficeRates = readCache(cacheName);
  if (cachedOfficeRates && !isToday) {
    return cachedOfficeRates;
  }
  try {
    const tableRequest = new Request(CURS_MD_TABLE_URL);
    tableRequest.method = "POST";
    tableRequest.timeoutInterval = 25;
    tableRequest.headers = {
      "Content-Type": "application/x-www-form-urlencoded; charset=UTF-8",
      "X-Requested-With": "XMLHttpRequest",
    };
    tableRequest.body = `CotDate=${isoDayText(day)}&region=all&ofType=all`;
    const tableHtml = await tableRequest.loadString();
    const officeRates = parseOfficeRates(tableHtml);
    if (Object.keys(officeRates).length > 0) {
      writeCache(cacheName, officeRates);
      return officeRates;
    }
  } catch (tableLoadError) {
    // No internet or curs.md is down: fall back to what was read last.
  }
  return cachedOfficeRates;
}

function parseOfficeRates(tableHtml) {
  const officeRates = {};
  const rowPattern = /<tr[^>]*>([\s\S]*?)<\/tr>/g;
  let rowMatch;
  while ((rowMatch = rowPattern.exec(tableHtml)) !== null) {
    const rowHtml = rowMatch[1];
    const officeNameMatch = /class="bank_name">([\s\S]*?)<\/td>/.exec(rowHtml);
    // The first row is BNM itself; its official rate comes from bnm.md instead.
    if (!officeNameMatch || rowHtml.includes("BNM")) {
      continue;
    }
    const officeName = decodeHtml(officeNameMatch[1]
      .replace(/<sup>[\s\S]*?<\/sup>|<span[^>]*>[\s\S]*?<\/span>|<[^>]+>/g, " "))
      .replace(/\s+/g, " ")
      .trim();
    if (officeName.length === 0 || officeRates[officeName]) {
      continue;
    }
    const cellTextsByCurrency = {};
    const rateCellPattern = /class="column-([A-Z]{3})[^"]*">([^<]*)</g;
    let rateCellMatch;
    while ((rateCellMatch = rateCellPattern.exec(rowHtml)) !== null) {
      (cellTextsByCurrency[rateCellMatch[1]] = cellTextsByCurrency[rateCellMatch[1]] || []).push(rateCellMatch[2].trim());
    }
    const buySellByCurrency = {};
    for (const currencyCode of Object.keys(cellTextsByCurrency)) {
      // Two cells per currency, buy then sell; an office that does not trade it leaves them empty or "-".
      const currencyCellTexts = cellTextsByCurrency[currencyCode];
      const buyRate = parseRate(currencyCellTexts[0]);
      const sellRate = parseRate(currencyCellTexts[1]);
      if (buyRate !== null && sellRate !== null) {
        buySellByCurrency[currencyCode] = [buyRate, sellRate];
      }
    }
    if (Object.keys(buySellByCurrency).length > 0) {
      officeRates[officeName] = buySellByCurrency;
    }
  }
  return officeRates;
}

function parseRate(cellText) {
  const rateText = (cellText || "").replace(",", ".");
  if (!/^\d+(\.\d+)?$/.test(rateText)) {
    return null;
  }
  const rate = parseFloat(rateText);
  return rate > 0 ? rate : null;
}

function decodeHtml(htmlText) {
  return htmlText
    .replace(/&#x([0-9a-f]+);/gi, (entityText, hexCode) => String.fromCharCode(parseInt(hexCode, 16)))
    .replace(/&#(\d+);/g, (entityText, decimalCode) => String.fromCharCode(parseInt(decimalCode, 10)))
    .replace(/&nbsp;/g, " ")
    .replace(/&quot;/g, "\"")
    .replace(/&apos;/g, "'")
    .replace(/&lt;/g, "<")
    .replace(/&gt;/g, ">")
    .replace(/&amp;/g, "&");
}

// ---------- bnm.md ----------

// BNM's lei per unit for each currency on the day, or null when it is not published yet (the next day, before ~16:00).
async function loadOfficialRates(day, isPastDay) {
  const cacheName = "bnm-" + isoDayText(day);
  const cachedOfficialRates = readCache(cacheName);
  if (cachedOfficialRates) {
    return cachedOfficialRates;
  }
  try {
    const officialRequest = new Request(BNM_RATES_URL + bnmDayText(day));
    officialRequest.timeoutInterval = 20;
    const officialXml = await officialRequest.loadString();
    const officialRates = parseOfficialRates(officialXml, bnmDayText(day));
    // A published day never changes, so it is kept; "not yet" is asked again on the next refresh.
    if (officialRates) {
      writeCache(cacheName, officialRates);
    }
    return officialRates;
  } catch (officialLoadError) {
    return null;
  }
}

function parseOfficialRates(officialXml, dayText) {
  const rateListMatch = /<ValCurs[^>]*Date="([^"]+)"/.exec(officialXml);
  if (!rateListMatch || rateListMatch[1] !== dayText) {
    return null;
  }
  const officialRates = {};
  const currencyPattern = /<Valute[^>]*>([\s\S]*?)<\/Valute>/g;
  let currencyMatch;
  while ((currencyMatch = currencyPattern.exec(officialXml)) !== null) {
    const currencyXml = currencyMatch[1];
    const currencyCodeMatch = /<CharCode>([A-Z]{3})<\/CharCode>/.exec(currencyXml);
    const nominalMatch = /<Nominal>([\d.]+)<\/Nominal>/.exec(currencyXml);
    const valueMatch = /<Value>([\d.]+)<\/Value>/.exec(currencyXml);
    if (currencyCodeMatch && nominalMatch && valueMatch && parseFloat(nominalMatch[1]) > 0) {
      officialRates[currencyCodeMatch[1]] = parseFloat(valueMatch[1]) / parseFloat(nominalMatch[1]);
    }
  }
  return Object.keys(officialRates).length > 0 ? officialRates : null;
}

// ---------- what the widget shows ----------

function findShownOffice(todayOfficeRates, currency, officeNamePart) {
  const officeNamesWithCurrency = Object.keys(todayOfficeRates).filter((officeName) => todayOfficeRates[officeName][currency]);
  if (officeNamePart) {
    const wantedNamePart = officeNamePart.toLowerCase();
    const ownOfficeName = officeNamesWithCurrency.find((officeName) => officeName.toLowerCase().includes(wantedNamePart));
    if (ownOfficeName) {
      return { officeName: ownOfficeName, isOwnOffice: true };
    }
  }
  // The best office: the lowest sell (what a euro costs), then the highest buy.
  officeNamesWithCurrency.sort((firstOfficeName, secondOfficeName) => {
    const firstBuySell = todayOfficeRates[firstOfficeName][currency];
    const secondBuySell = todayOfficeRates[secondOfficeName][currency];
    return firstBuySell[1] - secondBuySell[1] || secondBuySell[0] - firstBuySell[0];
  });
  // Your own office does not trade this currency (or is missing today): the best one stands in.
  return officeNamesWithCurrency.length > 0 ? { officeName: officeNamesWithCurrency[0], isOwnOffice: false } : null;
}

async function loadRatesSnapshot() {
  const today = new Date();
  removeOldCache(today);
  const yesterday = addDays(today, -1);
  const rateDay = nextRateDay(today);
  const [todayOfficeRates, yesterdayOfficeRates, officialToday, officialNext] = await Promise.all([
    loadOfficeRates(today, true),
    loadOfficeRates(yesterday, false),
    loadOfficialRates(today, false),
    loadOfficialRates(rateDay, false),
  ]);
  if (!todayOfficeRates) {
    return null;
  }

  const currencySnapshots = [];
  for (const currency of shownCurrencies) {
    const shownOffice = findShownOffice(todayOfficeRates, currency, widgetSettings.officeNamePart);
    if (!shownOffice) {
      continue;
    }
    const shownOfficeName = shownOffice.officeName;
    const todayBuySell = todayOfficeRates[shownOfficeName][currency];
    const yesterdayBuySell = yesterdayOfficeRates && yesterdayOfficeRates[shownOfficeName]
      ? yesterdayOfficeRates[shownOfficeName][currency] || null
      : null;
    currencySnapshots.push({
      currency,
      officeName: shownOfficeName,
      officeLabel: (shownOffice.isOwnOffice ? "★ " : "") + shownOfficeName,
      buy: todayBuySell[0],
      sell: todayBuySell[1],
      yesterdayBuy: yesterdayBuySell ? yesterdayBuySell[0] : null,
      yesterdaySell: yesterdayBuySell ? yesterdayBuySell[1] : null,
      officialToday: officialToday ? officialToday[currency] || null : null,
      officialNext: officialNext ? officialNext[currency] || null : null,
    });
  }
  return {
    nextDayName: nextRateDayName(today, rateDay),
    currencySnapshots,
  };
}

// ---------- formatting ----------

function formatRate(rate) {
  return rate.toFixed(2);
}

function formatOfficialRate(rate) {
  return rate.toFixed(4);
}

// -1 down, 0 the same, 1 up, null unknown.
function changeDirection(todayRate, earlierRate, sameWithin) {
  if (todayRate === null || earlierRate === null || todayRate === undefined || earlierRate === undefined) {
    return null;
  }
  const rateChange = todayRate - earlierRate;
  return Math.abs(rateChange) < sameWithin ? 0 : Math.sign(rateChange);
}

function changeText(todayRate, earlierRate) {
  const direction = changeDirection(todayRate, earlierRate, 0.005);
  if (direction === null) {
    return "";
  }
  if (direction === 0) {
    return "=";
  }
  return (direction > 0 ? "▲" : "▼") + Math.abs(todayRate - earlierRate).toFixed(2).replace(/^0/, "");
}

function directionColor(direction) {
  if (direction > 0) {
    return UP_RED;
  }
  return direction < 0 ? DOWN_GREEN : SECONDARY_GREY;
}

function arrowText(direction) {
  if (direction > 0) {
    return "▲";
  }
  return direction < 0 ? "▼" : "=";
}

// ---------- drawing ----------

function addText(parentStack, textValue, fontSize, textColor, isBold) {
  const textElement = parentStack.addText(textValue);
  textElement.font = isBold ? Font.boldSystemFont(fontSize) : Font.systemFont(fontSize);
  textElement.textColor = textColor;
  textElement.lineLimit = 1;
  return textElement;
}

// The circle for BNM's next working day, as on the taskbar: shown once BNM has set it, red up, green down.
function addNextDayRing(parentStack, currencySnapshot) {
  const nextDirection = changeDirection(currencySnapshot.officialNext, currencySnapshot.officialToday, 0.00005);
  if (nextDirection === null) {
    return;
  }
  const ringStack = parentStack.addStack();
  ringStack.size = new Size(14, 14);
  ringStack.cornerRadius = 7;
  ringStack.borderWidth = 1.5;
  ringStack.borderColor = directionColor(nextDirection);
  ringStack.centerAlignContent();
  addText(ringStack, arrowText(nextDirection), 6, directionColor(nextDirection), true);
}

function addRateColumn(parentStack, yesterdayRate, todayRate, isSell, columnWidth, rateFontSize) {
  const rateColumn = parentStack.addStack();
  rateColumn.layoutVertically();
  rateColumn.size = new Size(columnWidth, 0);
  addText(rateColumn, yesterdayRate === null ? " " : formatRate(yesterdayRate), 10, SECONDARY_GREY, false);
  const todayText = addText(rateColumn, formatRate(todayRate), rateFontSize, isSell ? WHITE : BUY_GREY, isSell);
  todayText.minimumScaleFactor = 0.7;
  addText(rateColumn, changeText(todayRate, yesterdayRate) || " ", 11, directionColor(changeDirection(todayRate, yesterdayRate, 0.005)), true);
}

function addBnmLine(parentStack, currencySnapshot, nextDayName) {
  const bnmStack = parentStack.addStack();
  bnmStack.centerAlignContent();
  const nextDirection = changeDirection(currencySnapshot.officialNext, currencySnapshot.officialToday, 0.00005);
  if (nextDirection !== null) {
    addText(bnmStack, `BNM ${nextDayName} `, 10, SECONDARY_GREY, false);
    addText(bnmStack, arrowText(nextDirection), 10, directionColor(nextDirection), true);
    addText(bnmStack, " " + formatOfficialRate(currencySnapshot.officialNext), 10, SECONDARY_GREY, false);
  } else if (currencySnapshot.officialToday !== null) {
    addText(bnmStack, "BNM today " + formatOfficialRate(currencySnapshot.officialToday), 10, SECONDARY_GREY, false);
  }
}

function addCurrencyBlock(parentStack, currencySnapshot, nextDayName, columnWidth, rateFontSize, isBnmShown) {
  const currencyBlock = parentStack.addStack();
  currencyBlock.layoutVertically();

  const headerRow = currencyBlock.addStack();
  headerRow.centerAlignContent();
  addText(headerRow, currencySnapshot.currency, 12, TEAL, true);
  headerRow.addSpacer();
  addNextDayRing(headerRow, currencySnapshot);

  currencyBlock.addSpacer();
  const ratesRow = currencyBlock.addStack();
  ratesRow.spacing = 8;
  addRateColumn(ratesRow, currencySnapshot.yesterdayBuy, currencySnapshot.buy, false, columnWidth, rateFontSize);
  addRateColumn(ratesRow, currencySnapshot.yesterdaySell, currencySnapshot.sell, true, columnWidth, rateFontSize);
  currencyBlock.addSpacer();

  // "★ Deghest Filiala 3 (Buiucani)" is wider than a small widget: shrink it a little before it is cut.
  addText(currencyBlock, currencySnapshot.officeLabel, 11, BUY_GREY, false).minimumScaleFactor = 0.7;
  if (isBnmShown) {
    addBnmLine(currencyBlock, currencySnapshot, nextDayName);
  }
}

function newHomeScreenWidget() {
  const homeWidget = new ListWidget();
  const backgroundGradient = new LinearGradient();
  backgroundGradient.colors = [new Color("#22453D"), new Color("#171B1A")];
  backgroundGradient.locations = [0, 0.6];
  homeWidget.backgroundGradient = backgroundGradient;
  homeWidget.setPadding(13, 14, 13, 14);
  return homeWidget;
}

function drawSmall(ratesSnapshot) {
  const smallWidget = newHomeScreenWidget();
  addCurrencyBlock(smallWidget, ratesSnapshot.currencySnapshots[0], ratesSnapshot.nextDayName, 61, 21, true);
  return smallWidget;
}

function drawMedium(ratesSnapshot) {
  const mediumWidget = newHomeScreenWidget();
  const currenciesRow = mediumWidget.addStack();
  currenciesRow.spacing = 18;
  for (const currencySnapshot of ratesSnapshot.currencySnapshots) {
    addCurrencyBlock(currenciesRow, currencySnapshot, ratesSnapshot.nextDayName, 66, 19, true);
  }
  return mediumWidget;
}

// The lock screen draws in one tint, so the direction is told by the arrow alone.
function drawLockScreenBox(ratesSnapshot) {
  const currencySnapshot = ratesSnapshot.currencySnapshots[0];
  const boxWidget = new ListWidget();
  boxWidget.addAccessoryWidgetBackground = true;
  boxWidget.setPadding(4, 8, 4, 8);
  const ratesText = addText(boxWidget, `${currencySnapshot.currency} ${formatRate(currencySnapshot.buy)} · ${formatRate(currencySnapshot.sell)}`, 14, WHITE, true);
  ratesText.minimumScaleFactor = 0.7;
  if (currencySnapshot.yesterdaySell !== null) {
    const yesterdayText = addText(boxWidget, `was ${formatRate(currencySnapshot.yesterdayBuy)} · ${formatRate(currencySnapshot.yesterdaySell)}  ${changeText(currencySnapshot.sell, currencySnapshot.yesterdaySell)}`, 11, WHITE, false);
    yesterdayText.minimumScaleFactor = 0.7;
    yesterdayText.textOpacity = 0.8;
  }
  const nextDirection = changeDirection(currencySnapshot.officialNext, currencySnapshot.officialToday, 0.00005);
  const bnmText = nextDirection !== null
    ? `BNM ${ratesSnapshot.nextDayName} ${arrowText(nextDirection)} ${formatOfficialRate(currencySnapshot.officialNext)}`
    : currencySnapshot.officialToday !== null ? `BNM today ${formatOfficialRate(currencySnapshot.officialToday)}` : currencySnapshot.officeLabel;
  const bnmLine = addText(boxWidget, bnmText, 11, WHITE, false);
  bnmLine.minimumScaleFactor = 0.7;
  bnmLine.textOpacity = 0.8;
  return boxWidget;
}

function drawLockScreenLine(ratesSnapshot) {
  const currencySnapshot = ratesSnapshot.currencySnapshots[0];
  const lineWidget = new ListWidget();
  const currencyLabel = CURRENCY_SYMBOLS[currencySnapshot.currency] || currencySnapshot.currency;
  const sellChange = changeText(currencySnapshot.sell, currencySnapshot.yesterdaySell);
  lineWidget.addText(`${currencyLabel} ${formatRate(currencySnapshot.sell)}${sellChange ? " " + sellChange : ""} · ${currencySnapshot.officeLabel}`);
  return lineWidget;
}

function drawLockScreenCircle(ratesSnapshot) {
  const currencySnapshot = ratesSnapshot.currencySnapshots[0];
  const circleWidget = new ListWidget();
  circleWidget.addAccessoryWidgetBackground = true;
  const circleStack = circleWidget.addStack();
  circleStack.layoutVertically();
  const symbolText = addText(circleStack, CURRENCY_SYMBOLS[currencySnapshot.currency] || currencySnapshot.currency, 10, WHITE, false);
  symbolText.centerAlignText();
  const sellText = addText(circleStack, formatRate(currencySnapshot.sell), 13, WHITE, true);
  sellText.minimumScaleFactor = 0.6;
  sellText.centerAlignText();
  return circleWidget;
}

function drawMessage(messageText) {
  const messageWidget = widgetFamily.startsWith("accessory") ? new ListWidget() : newHomeScreenWidget();
  addText(messageWidget, "AirBar rates", 12, TEAL, true).lineLimit = 1;
  const detailText = addText(messageWidget, messageText, 11, SECONDARY_GREY, false);
  detailText.lineLimit = 3;
  return messageWidget;
}

async function buildWidget() {
  const ratesSnapshot = await loadRatesSnapshot();
  let ratesWidget;
  if (!ratesSnapshot) {
    ratesWidget = drawMessage("Can't reach curs.md. Tries again soon.");
  } else if (ratesSnapshot.currencySnapshots.length === 0) {
    ratesWidget = drawMessage(`No office lists ${widgetSettings.currency} today.`);
  } else if (widgetFamily === "accessoryRectangular") {
    ratesWidget = drawLockScreenBox(ratesSnapshot);
  } else if (widgetFamily === "accessoryInline") {
    ratesWidget = drawLockScreenLine(ratesSnapshot);
  } else if (widgetFamily === "accessoryCircular") {
    ratesWidget = drawLockScreenCircle(ratesSnapshot);
  } else if (widgetFamily === "medium" || widgetFamily === "large") {
    ratesWidget = drawMedium(ratesSnapshot);
  } else {
    ratesWidget = drawSmall(ratesSnapshot);
  }

  ratesWidget.url = CURS_MD_PAGE_URL;
  // Every 30 min; every 15 while BNM is about to set the next day's rate (15:30–17:00 on working days).
  const now = new Date();
  const isBnmHour = isWorkingDay(now) && (now.getHours() * 60 + now.getMinutes()) >= 15 * 60 + 30 && now.getHours() < 17;
  ratesWidget.refreshAfterDate = new Date(now.getTime() + (isBnmHour ? 15 : 30) * 60 * 1000);
  return ratesWidget;
}
