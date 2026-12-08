'use strict';

const BAR_HEIGHT = 84;
const PANEL_HEIGHT = 400;
const STATE_STORAGE_KEY = 'radio-widget-state-v1';
const CATALOG_STORAGE_KEY = 'radio-widget-catalog-v6';
const CATALOG_MAX_AGE_MS = 12 * 60 * 60 * 1000;
const NOW_PLAYING_INTERVAL_MS = 20000;
const STREAM_SLOW_RETRY_MS = 20000;
const RECORD_STATIONS_URL = 'https://www.radiorecord.ru/api/stations/';
const RECORD_NOW_PLAYING_URL = 'https://www.radiorecord.ru/api/stations/now/';
const KISS_STREAMS_URL = 'https://api.kissfm.md/api/v2/streams';
const KISS_NOW_PLAYING_URL = 'https://api.kissfm.md/api/v2/now-playing';
const DEFAULT_STATION_KEY = 'kiss:1';
const VOLUME_STEP = 0.04;
const GENRE_ACRONYMS = new Set(['EDM', 'DNB', "D'N'B", 'UK', 'R&B', 'RNB', 'IDM', 'EBM', 'MC', 'DJ']);

const hostBridge = window.chrome && window.chrome.webview ? window.chrome.webview : null;

const ui = {
  bar: document.getElementById('bar'),
  ambient: document.getElementById('ambient'),
  art: document.getElementById('art'),
  artImage: document.getElementById('artImage'),
  meta: document.getElementById('meta'),
  sourceDot: document.getElementById('sourceDot'),
  stationLine: document.querySelector('.station-line'),
  stationName: document.getElementById('stationName'),
  trackLine: document.getElementById('trackLine'),
  trackText: document.getElementById('trackText'),
  previousButton: document.getElementById('previousButton'),
  playButton: document.getElementById('playButton'),
  nextButton: document.getElementById('nextButton'),
  hideButton: document.getElementById('hideButton'),
  volume: document.getElementById('volume'),
  muteButton: document.getElementById('muteButton'),
  volumeTrack: document.getElementById('volumeTrack'),
  volumeFill: document.getElementById('volumeFill'),
  volumeValue: document.getElementById('volumeValue'),
  tabs: document.getElementById('tabs'),
  tabIndicator: document.getElementById('tabIndicator'),
  searchInput: document.getElementById('searchInput'),
  stationScroller: document.getElementById('stationScroller'),
  stationRows: document.getElementById('stationRows'),
  emptyNote: document.getElementById('emptyNote'),
  radioAudio: document.getElementById('radioAudio'),
};

const playerState = Object.assign(
  {
    stationKey: DEFAULT_STATION_KEY,
    lastStationKeyBySource: {},
    volumeLevel: 0.7,
    isMuted: false,
    favoriteKeys: [],
    activeTab: 'kiss',
    wasPlaying: false,
    isPanelOpen: false,
  },
  readStoredJson(STATE_STORAGE_KEY) || {},
);

const stationsBySource = { record: [], kiss: [] };
const stationsByKey = new Map();
let currentStation = null;
let currentTrack = null;
let wantsPlayback = false;
let streamFailureCount = 0;
let streamUrlIndex = 0;
let reconnectTimer = 0;
let nowPlayingTimer = 0;
let flashTimer = 0;
let isExpanded = false;
let keyboardRowIndex = -1;

/* ───────────── storage ───────────── */

function readStoredJson(storageKey) {
  try {
    const storedText = localStorage.getItem(storageKey);
    return storedText ? JSON.parse(storedText) : null;
  } catch {
    return null;
  }
}

function writeStoredJson(storageKey, storedValue) {
  try {
    localStorage.setItem(storageKey, JSON.stringify(storedValue));
  } catch {
    /* storage is a convenience only */
  }
}

function savePlayerState() {
  writeStoredJson(STATE_STORAGE_KEY, playerState);
}

/* ───────────── host bridge ───────────── */

const pendingHostFetches = new Map();
let nextHostRequestId = 1;

function postToHost(hostMessage) {
  if (hostBridge) hostBridge.postMessage(hostMessage);
}

function fetchViaHost(kind, url) {
  if (!hostBridge) {
    if (kind === 'icy') return Promise.resolve(null);
    return fetch(url).then((fetchReply) => fetchReply.text());
  }
  return new Promise((resolve, reject) => {
    const requestId = nextHostRequestId++;
    const timeoutHandle = setTimeout(() => {
      pendingHostFetches.delete(requestId);
      reject(new Error('timeout'));
    }, 25000);
    pendingHostFetches.set(requestId, { resolve, reject, timeoutHandle });
    hostBridge.postMessage({ type: 'fetch', kind, url, requestId });
  });
}

if (hostBridge) {
  hostBridge.addEventListener('message', (messageEvent) => {
    const hostMessage = messageEvent.data;
    if (hostMessage.type === 'fetched') {
      const pendingFetch = pendingHostFetches.get(hostMessage.requestId);
      if (!pendingFetch) return;
      pendingHostFetches.delete(hostMessage.requestId);
      clearTimeout(pendingFetch.timeoutHandle);
      if (hostMessage.ok) pendingFetch.resolve(hostMessage.text);
      else pendingFetch.reject(new Error(hostMessage.text));
    } else if (hostMessage.type === 'layout') {
      document.body.classList.toggle('grows-up', hostMessage.growsUp);
    } else if (hostMessage.type === 'command') {
      runHostCommand(hostMessage);
    }
  });
}

function runHostCommand(hostMessage) {
  switch (hostMessage.command) {
    case 'toggle':
      togglePlayback();
      break;
    case 'next':
      stepStation(1);
      break;
    case 'previous':
      stepStation(-1);
      break;
    case 'mute':
      toggleMute();
      break;
    case 'volumeStep':
      setVolumeLevel((playerState.isMuted ? 0 : playerState.volumeLevel) + VOLUME_STEP * hostMessage.delta);
      break;
    case 'collapse':
      if (isExpanded) setExpanded(false);
      else postToHost({ type: 'resize', height: BAR_HEIGHT, expanded: false });
      break;
    case 'expand':
      if (hostMessage.tab && playerState.activeTab !== hostMessage.tab) {
        playerState.activeTab = hostMessage.tab;
        savePlayerState();
        if (isExpanded) {
          positionTabIndicator();
          applyTabView();
        }
      }
      if (!isExpanded) setExpanded(true);
      else requestPlayerHeight();
      break;
    case 'source:record':
    case 'source:kiss':
      switchSource(hostMessage.command.slice('source:'.length));
      break;
  }
}

let currentTrackLabel = '';
let currentPlaybackStatus = 'paused';
let publishStatusTimer = 0;

function publishStatus() {
  clearTimeout(publishStatusTimer);
  publishStatusTimer = setTimeout(() => {
    if (!currentStation) return;
    const artworkUrl = (currentTrack && currentTrack.artworkUrl) || currentStation.logoUrl;
    const newReleaseSummary = typeof readNewReleaseSummary === 'function' ? readNewReleaseSummary() : { count: 0, label: '' };
    const songStatus = isSongActive() ? readSongStatus() : {};
    postToHost({
      type: 'status',
      stationTitle: currentStation.title,
      source: currentStation.source,
      trackLabel: currentTrackLabel,
      isPlaying: currentPlaybackStatus === 'playing',
      isLoading: currentPlaybackStatus === 'loading',
      volumePercent: Math.round(playerState.volumeLevel * 100),
      isMuted: playerState.isMuted || playerState.volumeLevel === 0,
      accentHex: currentStation.accentHex || '#3a3a44',
      artworkUrl,
      artworkIsLogo: !(currentTrack && currentTrack.artworkUrl) && !currentStation.logoIsArtwork,
      newReleaseCount: newReleaseSummary.count,
      newReleaseLabel: newReleaseSummary.label,
      ...songStatus,
    });
  }, 30);
}

function hslToHex(hue, saturation, lightness) {
  const saturationRatio = saturation / 100;
  const lightnessRatio = lightness / 100;
  const chroma = saturationRatio * Math.min(lightnessRatio, 1 - lightnessRatio);
  const channel = (offset) => {
    const position = (offset + hue / 30) % 12;
    const channelValue = lightnessRatio - chroma * Math.max(-1, Math.min(position - 3, 9 - position, 1));
    return Math.round(channelValue * 255).toString(16).padStart(2, '0');
  };
  return `#${channel(0)}${channel(8)}${channel(4)}`;
}

/* ───────────── catalog ───────────── */

function hueFromText(text) {
  let hash = 0;
  for (const character of text) hash = (hash * 31 + character.charCodeAt(0)) >>> 0;
  return hash % 360;
}

function normalizeRecordStation(recordStation) {
  const hue = hueFromText(recordStation.prefix || recordStation.title);
  const genreNames = (recordStation.genre || []).map((genreEntry) => genreEntry.name).filter(Boolean);
  // Genres are mostly Latin ("HOUSE", "D'N'B"); a few are Russian tags, which only feed search.
  const englishGenreNames = genreNames
    .filter((genreName) => /^[ -~]+$/.test(genreName))
    .map((genreName) => (GENRE_ACRONYMS.has(genreName.toUpperCase())
      ? genreName.toUpperCase()
      : genreName.charAt(0).toUpperCase() + genreName.slice(1).toLowerCase()));
  const streamUrls = [recordStation.stream_320, recordStation.stream_128, recordStation.stream_64].filter(Boolean);
  return {
    key: `record:${recordStation.id}`,
    source: 'record',
    id: recordStation.id,
    title: recordStation.title,
    subtitle: englishGenreNames.join(' · ') || 'Radio Record',
    searchText: `${recordStation.title} ${recordStation.tooltip || ''} ${genreNames.join(' ')}`.toLowerCase(),
    streamUrls,
    logoUrl: recordStation.icon_fill_white || '',
    logoIsArtwork: false,
    tileColor: recordStation.bg_color || `linear-gradient(135deg, hsl(${hue} 72% 52%), hsl(${(hue + 40) % 360} 70% 34%))`,
    accentColor: `hsl(${hue} 85% 62%)`,
    accentHex: hslToHex(hue, 76, 68),
  };
}

function normalizeKissStation(kissStream) {
  const branding = kissStream.branding || {};
  const coverUrl = branding.cover && branding.cover.url ? `${branding.cover.url}?w=160&h=160&c=1` : '';
  const brandColor = branding.bg_color || '#ff3131';
  return {
    key: `kiss:${kissStream.id}`,
    source: 'kiss',
    id: kissStream.id,
    title: kissStream.title,
    subtitle: kissStream.subtitle || 'Kiss FM Moldova',
    searchText: `${kissStream.title} ${kissStream.subtitle || ''} kiss`.toLowerCase(),
    streamUrls: [kissStream.urls && kissStream.urls.stream].filter(Boolean),
    logoUrl: coverUrl,
    logoIsArtwork: true,
    tileColor: brandColor,
    accentColor: brandColor,
    accentHex: brandColor,
  };
}

async function fetchCatalog() {
  const [recordOutcome, kissOutcome] = await Promise.allSettled([
    fetchViaHost('catalog', RECORD_STATIONS_URL),
    fetchViaHost('catalog', KISS_STREAMS_URL),
  ]);
  const freshCatalog = {};
  if (recordOutcome.status === 'fulfilled') {
    const recordCatalog = JSON.parse(recordOutcome.value);
    freshCatalog.record = recordCatalog.result.stations
      .slice()
      .sort((left, right) => (left.sort ?? 0) - (right.sort ?? 0))
      .map(normalizeRecordStation)
      .filter((station) => station.streamUrls.length > 0);
  }
  if (kissOutcome.status === 'fulfilled') {
    const kissCatalog = JSON.parse(kissOutcome.value);
    freshCatalog.kiss = kissCatalog.data
      .filter((kissStream) => !kissStream.is_hidden && kissStream.kind === 'audio')
      .map(normalizeKissStation)
      .filter((station) => station.streamUrls.length > 0);
  }
  return freshCatalog;
}

function applyCatalog(catalogStations) {
  for (const source of ['record', 'kiss']) {
    if (catalogStations[source] && catalogStations[source].length) stationsBySource[source] = catalogStations[source];
  }
  stationsByKey.clear();
  for (const station of [...stationsBySource.kiss, ...stationsBySource.record]) stationsByKey.set(station.key, station);
  playerState.favoriteKeys = playerState.favoriteKeys.filter((favoriteKey) => (
    stationsByKey.has(favoriteKey) || !(stationsBySource[favoriteKey.split(':')[0]] || []).length
  ));
  updateTabCounts();
  if (isExpanded) renderStationRows();
}

async function loadCatalog() {
  const cachedCatalog = readStoredJson(CATALOG_STORAGE_KEY);
  if (cachedCatalog && cachedCatalog.stations) {
    applyCatalog(cachedCatalog.stations);
    restoreStation();
  }
  const isCacheFresh = cachedCatalog && Date.now() - cachedCatalog.savedAt < CATALOG_MAX_AGE_MS;
  if (isCacheFresh) return;

  try {
    const freshCatalog = await fetchCatalog();
    if (!freshCatalog.record && !freshCatalog.kiss) throw new Error('no catalog');
    applyCatalog(freshCatalog);
    writeStoredJson(CATALOG_STORAGE_KEY, { savedAt: Date.now(), stations: stationsBySource });
    if (!currentStation) restoreStation();
  } catch {
    if (!currentStation) showTrackText('Couldn’t load stations. Retrying…', true);
    setTimeout(loadCatalog, 15000);
  }
}

function restoreStation() {
  if (currentStation) return;
  const savedStation = stationsByKey.get(playerState.stationKey)
    || stationsByKey.get(DEFAULT_STATION_KEY)
    || stationsBySource.kiss[0]
    || stationsBySource.record[0];
  if (savedStation) selectStation(savedStation, { autoplay: playerState.wasPlaying });
}

/* ───────────── now playing display ───────────── */

function setArtwork(imageUrl, isLogo) {
  const artImage = ui.artImage;
  if (artImage.dataset.source === imageUrl) return;
  artImage.dataset.source = imageUrl;
  artImage.classList.remove('is-loaded');
  artImage.classList.toggle('is-logo', isLogo);
  if (!imageUrl) {
    artImage.removeAttribute('src');
    return;
  }
  artImage.onload = () => artImage.classList.add('is-loaded');
  artImage.onerror = () => {
    if (!isLogo && currentStation) {
      artImage.dataset.source = '';
      setArtwork(currentStation.logoUrl, !currentStation.logoIsArtwork);
    }
  };
  artImage.src = imageUrl;
}

function showTrackText(text, isError = false) {
  ui.trackText.textContent = text;
  ui.trackLine.classList.toggle('is-error', isError);
  ui.trackLine.classList.remove('is-scrolling');
  requestAnimationFrame(() => {
    const overflowWidth = ui.trackText.scrollWidth - ui.trackLine.clientWidth;
    if (overflowWidth > 4) {
      ui.trackLine.style.setProperty('--marquee-distance', `${-overflowWidth}px`);
      ui.trackLine.style.setProperty('--marquee-duration', `${Math.max(8, overflowWidth / 18 + 6)}s`);
      ui.trackLine.classList.add('is-scrolling');
    }
  });
}

/** True while a song from the New tab is playing (or paused) in place of the radio. */
function isSongActive() {
  return typeof playingRelease !== 'undefined' && playingRelease !== null;
}

function renderCurrentStation() {
  if (isSongActive()) return;
  const station = currentStation;
  ui.stationName.textContent = station.title;
  ui.sourceDot.className = `source-dot ${station.source}`;
  ui.art.style.setProperty('--tile', station.tileColor);
  renderTrack();
}

function renderTrack() {
  if (isSongActive()) return;
  const station = currentStation;
  if (currentTrack && currentTrack.artworkUrl) setArtwork(currentTrack.artworkUrl, false);
  else setArtwork(station.logoUrl, !station.logoIsArtwork);

  const trackParts = currentTrack ? [currentTrack.artist, currentTrack.title].filter(Boolean) : [];
  const trackLabel = [...new Set(trackParts)].join(' — ');
  showTrackText(trackLabel || station.subtitle);
  currentTrackLabel = trackLabel;
  publishStatus();
  updateMediaSession(trackLabel);
}

function flashStationLine(text) {
  ui.stationName.textContent = text;
  ui.stationLine.classList.add('is-flash');
  clearTimeout(flashTimer);
  flashTimer = setTimeout(() => {
    ui.stationLine.classList.remove('is-flash');
    if (isSongActive()) ui.stationName.textContent = playingRelease.song;
    else if (currentStation) ui.stationName.textContent = currentStation.title;
  }, 1100);
}

function parseStreamTitle(streamTitle) {
  if (!streamTitle) return null;
  const separatorIndex = streamTitle.indexOf(' - ');
  if (separatorIndex < 0) return { artist: '', title: streamTitle, artworkUrl: '' };
  return {
    artist: streamTitle.slice(0, separatorIndex).trim(),
    title: streamTitle.slice(separatorIndex + 3).trim(),
    artworkUrl: '',
  };
}

async function fetchKissTrack(kissStation) {
  try {
    const nowPlayingCatalog = JSON.parse(await fetchViaHost('catalog', KISS_NOW_PLAYING_URL));
    const streamNowPlaying = nowPlayingCatalog.data.find((nowPlayingEntry) => nowPlayingEntry.stream_id === kissStation.id);
    const kissTrack = streamNowPlaying && streamNowPlaying.track;
    if (kissTrack && (kissTrack.artist || kissTrack.title)) {
      const coverUrl = kissTrack.cover && kissTrack.cover.url ? `${kissTrack.cover.url}?w=200&h=200&c=1` : '';
      return { artist: kissTrack.artist || '', title: kissTrack.title || '', artworkUrl: coverUrl };
    }
  } catch {
    /* fall back to the stream's own ICY title */
  }
  return parseStreamTitle(await fetchViaHost('icy', kissStation.streamUrls[0]));
}

async function refreshNowPlaying() {
  clearTimeout(nowPlayingTimer);
  const stationAtRequest = currentStation;
  if (!stationAtRequest) return;

  try {
    let fetchedTrack = null;
    if (stationAtRequest.source === 'record') {
      const nowPlayingText = await fetchViaHost('catalog', RECORD_NOW_PLAYING_URL);
      const nowPlayingCatalog = JSON.parse(nowPlayingText);
      const stationNowPlaying = nowPlayingCatalog.result.find((nowPlayingEntry) => nowPlayingEntry.id === stationAtRequest.id);
      const recordTrack = stationNowPlaying && stationNowPlaying.track;
      if (recordTrack && (recordTrack.artist || recordTrack.song)) {
        fetchedTrack = {
          artist: recordTrack.artist || '',
          title: recordTrack.song || '',
          artworkUrl: recordTrack.image200 || recordTrack.image100 || '',
        };
      }
    } else {
      fetchedTrack = await fetchKissTrack(stationAtRequest);
    }
    if (stationAtRequest === currentStation) {
      const hasChanged = JSON.stringify(fetchedTrack) !== JSON.stringify(currentTrack);
      currentTrack = fetchedTrack;
      if (hasChanged) renderTrack();
    }
  } catch {
    /* keep the last known track */
  }

  if (stationAtRequest === currentStation && wantsPlayback) {
    nowPlayingTimer = setTimeout(refreshNowPlaying, NOW_PLAYING_INTERVAL_MS);
  }
}

/* ───────────── playback ───────────── */

function setPlaybackStatus(playbackStatus) {
  document.body.classList.toggle('is-playing', playbackStatus === 'playing');
  document.body.classList.toggle('is-loading', playbackStatus === 'loading');
  if ('mediaSession' in navigator) {
    navigator.mediaSession.playbackState = playbackStatus === 'paused' ? 'paused' : 'playing';
  }
  currentPlaybackStatus = playbackStatus;
  publishStatus();
}

function selectStation(station, { autoplay }) {
  const isSameStation = currentStation === station;
  currentStation = station;
  currentTrack = null;
  playerState.stationKey = station.key;
  playerState.lastStationKeyBySource = { ...playerState.lastStationKeyBySource, [station.source]: station.key };
  savePlayerState();
  renderCurrentStation();
  markCurrentRow();
  if (autoplay) startPlayback();
  else if (!isSameStation) stopPlayback();
  refreshNowPlaying();
}

function startPlayback() {
  if (!currentStation) return;
  if (typeof pauseVideoForRadio === 'function') pauseVideoForRadio();
  wantsPlayback = true;
  playerState.wasPlaying = true;
  savePlayerState();
  streamFailureCount = 0;
  streamUrlIndex = 0;
  connectStream();
  refreshNowPlaying();
}

function connectStream() {
  clearTimeout(reconnectTimer);
  const streamUrls = currentStation.streamUrls;
  ui.radioAudio.src = streamUrls[streamUrlIndex % streamUrls.length];
  setPlaybackStatus('loading');
  applyVolume();
  ui.radioAudio.play().catch((playError) => {
    if (playError && playError.name === 'AbortError') return;
    handleStreamFailure();
  });
}

function handleStreamFailure() {
  if (!wantsPlayback) return;
  streamFailureCount += 1;
  streamUrlIndex += 1;
  if (streamFailureCount > 6) {
    // No internet or the station is down: keep trying slowly rather than giving up, and keep the wish to play,
    // so the radio starts by itself once the connection is back. Pause stops it.
    showTrackText(navigator.onLine ? 'Can’t reach the station. Retrying…' : 'No internet. Plays when it’s back…', true);
    clearTimeout(reconnectTimer);
    reconnectTimer = setTimeout(connectStream, STREAM_SLOW_RETRY_MS);
    return;
  }
  setPlaybackStatus('loading');
  clearTimeout(reconnectTimer);
  reconnectTimer = setTimeout(connectStream, Math.min(1000 * streamFailureCount, 5000));
}

function stopPlayback({ rememberStopped = true } = {}) {
  wantsPlayback = false;
  clearTimeout(reconnectTimer);
  clearTimeout(nowPlayingTimer);
  ui.radioAudio.pause();
  ui.radioAudio.removeAttribute('src');
  ui.radioAudio.load();
  setPlaybackStatus('paused');
  if (rememberStopped) {
    playerState.wasPlaying = false;
    savePlayerState();
  }
}

function togglePlayback() {
  if (isSongActive()) {
    toggleSong();
    return;
  }
  if (wantsPlayback) stopPlayback();
  else startPlayback();
}

function stepStation(direction) {
  if (isSongActive()) {
    stepSong(direction);
    return;
  }
  if (!currentStation) return;
  // Stay on the current side (Record or Kiss); within it, favourites first when the current station is one.
  const sourceFavoriteStations = playerState.favoriteKeys
    .map((favoriteKey) => stationsByKey.get(favoriteKey))
    .filter((favoriteStation) => favoriteStation && favoriteStation.source === currentStation.source);
  const navigationStations = sourceFavoriteStations.length > 1 && sourceFavoriteStations.includes(currentStation)
    ? sourceFavoriteStations
    : stationsBySource[currentStation.source];
  if (!navigationStations.length) return;
  const currentIndex = navigationStations.indexOf(currentStation);
  const nextIndex = (currentIndex + direction + navigationStations.length) % navigationStations.length;
  selectStation(navigationStations[nextIndex], { autoplay: true });
}

/** R | K: jump to the station last played on that side, or its first station. */
function switchSource(targetSource) {
  if (!stationsBySource[targetSource] || !stationsBySource[targetSource].length) return;
  if (currentStation && currentStation.source === targetSource) {
    if (!wantsPlayback) startPlayback();
    return;
  }
  const rememberedKey = (playerState.lastStationKeyBySource || {})[targetSource];
  const targetStation = stationsByKey.get(rememberedKey) || stationsBySource[targetSource][0];
  selectStation(targetStation, { autoplay: true });
}

ui.radioAudio.addEventListener('playing', () => {
  streamFailureCount = 0;
  setPlaybackStatus('playing');
});
ui.radioAudio.addEventListener('waiting', () => {
  if (wantsPlayback) setPlaybackStatus('loading');
});
ui.radioAudio.addEventListener('error', () => {
  if (ui.radioAudio.getAttribute('src')) handleStreamFailure();
});
ui.radioAudio.addEventListener('ended', handleStreamFailure);

window.addEventListener('online', () => {
  if (!currentStation) loadCatalog();
  if (wantsPlayback && streamFailureCount > 0) {
    streamFailureCount = 0;
    connectStream();
  }
});

/* ───────────── media session ───────────── */

function updateMediaSession(trackLabel) {
  if (!('mediaSession' in navigator) || !currentStation || isSongActive()) return;
  const artworkUrl = (currentTrack && currentTrack.artworkUrl) || (currentStation.logoIsArtwork ? currentStation.logoUrl : '');
  navigator.mediaSession.metadata = new MediaMetadata({
    title: trackLabel || currentStation.title,
    artist: currentStation.title,
    album: currentStation.source === 'record' ? 'Radio Record' : 'Kiss FM',
    artwork: artworkUrl ? [{ src: artworkUrl, sizes: '200x200' }] : [],
  });
}

if ('mediaSession' in navigator) {
  navigator.mediaSession.setActionHandler('play', () => (isSongActive() ? resumeSong() : startPlayback()));
  navigator.mediaSession.setActionHandler('pause', () => (isSongActive() ? pauseSong() : stopPlayback()));
  navigator.mediaSession.setActionHandler('stop', () => (isSongActive() ? pauseSong() : stopPlayback()));
  navigator.mediaSession.setActionHandler('previoustrack', () => stepStation(-1));
  navigator.mediaSession.setActionHandler('nexttrack', () => stepStation(1));
}

/* ───────────── volume ───────────── */

function applyVolume() {
  const volumeLevel = playerState.volumeLevel;
  ui.radioAudio.muted = playerState.isMuted;
  // Gentle perceptual curve: a squared curve made 10–15 % practically silent.
  ui.radioAudio.volume = Math.pow(volumeLevel, 1.5);
  const shownLevel = playerState.isMuted ? 0 : volumeLevel;
  ui.volumeFill.style.width = `${shownLevel * 100}%`;
  ui.volumeValue.textContent = String(Math.round(shownLevel * 100));
  document.body.classList.toggle('is-muted', playerState.isMuted || volumeLevel === 0);
  document.body.classList.toggle('is-quiet', volumeLevel < 0.45);
  if (typeof syncVideoVolume === 'function') syncVideoVolume();
  publishStatus();
}

function setVolumeLevel(requestedLevel) {
  playerState.volumeLevel = Math.min(1, Math.max(0, Math.round(requestedLevel * 100) / 100));
  playerState.isMuted = playerState.volumeLevel === 0;
  applyVolume();
  ui.volume.classList.add('is-flash');
  clearTimeout(setVolumeLevel.flashTimer);
  setVolumeLevel.flashTimer = setTimeout(() => ui.volume.classList.remove('is-flash'), 900);
  savePlayerState();
}

function toggleMute() {
  if (playerState.volumeLevel === 0) playerState.volumeLevel = 0.4;
  playerState.isMuted = !playerState.isMuted;
  applyVolume();
  savePlayerState();
}

function volumeLevelFromPointer(pointerEvent) {
  const trackBounds = ui.volumeTrack.getBoundingClientRect();
  return (pointerEvent.clientX - trackBounds.left) / trackBounds.width;
}

ui.volumeTrack.addEventListener('pointerdown', (pointerEvent) => {
  ui.volumeTrack.setPointerCapture(pointerEvent.pointerId);
  ui.volume.classList.add('is-dragging');
  setVolumeLevel(volumeLevelFromPointer(pointerEvent));
});
ui.volumeTrack.addEventListener('pointermove', (pointerEvent) => {
  if (ui.volumeTrack.hasPointerCapture(pointerEvent.pointerId)) setVolumeLevel(volumeLevelFromPointer(pointerEvent));
});
ui.volumeTrack.addEventListener('pointerup', () => ui.volume.classList.remove('is-dragging'));
ui.volumeTrack.addEventListener('lostpointercapture', () => ui.volume.classList.remove('is-dragging'));

ui.bar.addEventListener('wheel', (wheelEvent) => {
  wheelEvent.preventDefault();
  const baseLevel = playerState.isMuted ? 0 : playerState.volumeLevel;
  setVolumeLevel(baseLevel + (wheelEvent.deltaY < 0 ? VOLUME_STEP : -VOLUME_STEP));
}, { passive: false });

ui.muteButton.addEventListener('click', toggleMute);

/* ───────────── panel & station rows ───────────── */

function escapeHtml(text) {
  return String(text).replace(/[&<>"']/g, (character) => (
    { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[character]
  ));
}

const STAR_ICON = '<svg viewBox="0 0 24 24"><path d="M12 3.8l2.5 5.1 5.6.8-4 3.9.9 5.6-5-2.6-5 2.6.9-5.6-4-3.9 5.6-.8z"/></svg>';

function getVisibleStations() {
  const tabStations = playerState.activeTab === 'favorites'
    ? playerState.favoriteKeys.map((favoriteKey) => stationsByKey.get(favoriteKey)).filter(Boolean)
    : stationsBySource[playerState.activeTab] || [];
  const searchQuery = ui.searchInput.value.trim().toLowerCase();
  if (!searchQuery) return tabStations;
  return tabStations.filter((station) => (station.searchText || station.title.toLowerCase()).includes(searchQuery));
}

function renderStationRows() {
  const visibleStations = getVisibleStations();
  ui.stationRows.innerHTML = visibleStations.map((station) => {
    const isFavorite = playerState.favoriteKeys.includes(station.key);
    const tileImage = station.logoUrl
      ? `<img src="${escapeHtml(station.logoUrl)}" class="${station.logoIsArtwork ? '' : 'is-logo'}" loading="lazy" alt="" draggable="false">`
      : '';
    return `<li class="station-row${currentStation === station ? ' is-current' : ''}" data-key="${escapeHtml(station.key)}">
      <div class="row-tile" style="--tile:${escapeHtml(station.tileColor)}">${tileImage}</div>
      <div class="row-text">
        <div class="row-title">${escapeHtml(station.title)}</div>
        <div class="row-subtitle">${escapeHtml(station.subtitle)}</div>
      </div>
      <button class="row-star${isFavorite ? ' is-favorite' : ''}" title="${isFavorite ? 'Remove from favourites' : 'Add to favourites'}">${STAR_ICON}</button>
    </li>`;
  }).join('');

  keyboardRowIndex = -1;
  let emptyText = '';
  if (!visibleStations.length) {
    if (ui.searchInput.value.trim()) emptyText = 'No stations found.';
    else if (playerState.activeTab === 'favorites') emptyText = 'Tap ☆ next to a station to keep it here.<br>◀ ▶ then cycle through favourites only.';
    else emptyText = 'Loading stations…';
  }
  ui.emptyNote.innerHTML = emptyText;
  ui.emptyNote.classList.toggle('is-visible', Boolean(emptyText));
}

function markCurrentRow() {
  for (const stationRow of ui.stationRows.children) {
    stationRow.classList.toggle('is-current', currentStation && stationRow.dataset.key === currentStation.key);
  }
}

function updateTabCounts() {
}

function positionTabIndicator() {
  const activeTabButton = ui.tabs.querySelector(`[data-tab="${playerState.activeTab}"]`);
  if (!activeTabButton) return;
  for (const tabButton of ui.tabs.querySelectorAll('.tab')) tabButton.classList.toggle('is-active', tabButton === activeTabButton);
  ui.tabIndicator.style.width = `${activeTabButton.offsetWidth}px`;
  ui.tabIndicator.style.transform = `translateX(${activeTabButton.offsetLeft}px)`;
}

function setActiveTab(tabName) {
  playerState.activeTab = tabName;
  savePlayerState();
  positionTabIndicator();
  applyTabView();
  ui.stationScroller.scrollTop = 0;
  if (isExpanded) requestPlayerHeight();
}

/** Stations (★ / Record / Kiss FM) share the search and the station list; New has its own view. */
function applyTabView() {
  const isReleasesTab = playerState.activeTab === 'releases';
  document.body.classList.toggle('is-releases', isReleasesTab);
  if (isReleasesTab) {
    if (isExpanded && typeof handleReleasesTabShown === 'function') handleReleasesTabShown();
  } else {
    renderStationRows();
  }
}

function scrollCurrentRowIntoView() {
  const currentRow = ui.stationRows.querySelector('.is-current');
  if (currentRow) currentRow.scrollIntoView({ block: 'center' });
}

/**
 * Only the user opening or closing the list changes what the player opens with next time;
 * closing the popup (a click outside, Esc, −) leaves it as it was.
 */
function rememberPanelOpen(isPanelOpen) {
  if (playerState.isPanelOpen === isPanelOpen) return;
  playerState.isPanelOpen = isPanelOpen;
  savePlayerState();
  postToHost({ type: 'panelPreference', isOpen: isPanelOpen });
}

function setExpanded(shouldExpand) {
  isExpanded = shouldExpand;
  if (isExpanded) {
    const keepsOwnTab = playerState.activeTab === 'favorites' || playerState.activeTab === 'releases';
    if (currentStation && !keepsOwnTab) playerState.activeTab = currentStation.source;
    applyTabView();
  } else {
    ui.searchInput.value = '';
    ui.searchInput.blur();
  }
  document.body.classList.toggle('is-expanded', isExpanded);
  requestPlayerHeight();
  if (isExpanded) {
    requestAnimationFrame(() => {
      positionTabIndicator();
      scrollCurrentRowIntoView();
    });
  }
}

function requestPlayerHeight() {
  const playerHeight = isExpanded ? BAR_HEIGHT + PANEL_HEIGHT : BAR_HEIGHT;
  postToHost({ type: 'resize', height: playerHeight, expanded: isExpanded });
  if (!hostBridge) document.body.style.height = `${playerHeight}px`;
}

function toggleFavorite(stationKey) {
  const favoriteIndex = playerState.favoriteKeys.indexOf(stationKey);
  if (favoriteIndex >= 0) playerState.favoriteKeys.splice(favoriteIndex, 1);
  else playerState.favoriteKeys.push(stationKey);
  savePlayerState();
  updateTabCounts();
  const scrollPosition = ui.stationScroller.scrollTop;
  renderStationRows();
  ui.stationScroller.scrollTop = scrollPosition;
}

ui.stationRows.addEventListener('click', (clickEvent) => {
  const stationRow = clickEvent.target.closest('.station-row');
  if (!stationRow) return;
  if (clickEvent.target.closest('.row-star')) {
    toggleFavorite(stationRow.dataset.key);
    return;
  }
  const station = stationsByKey.get(stationRow.dataset.key);
  if (!station) return;
  if (station === currentStation && wantsPlayback) return;
  selectStation(station, { autoplay: true });
});

ui.tabs.addEventListener('click', (clickEvent) => {
  const tabButton = clickEvent.target.closest('.tab');
  if (tabButton) setActiveTab(tabButton.dataset.tab);
});

ui.searchInput.addEventListener('input', renderStationRows);

function moveKeyboardRow(direction) {
  const stationRowElements = ui.stationRows.children;
  if (!stationRowElements.length) return;
  if (stationRowElements[keyboardRowIndex]) stationRowElements[keyboardRowIndex].classList.remove('is-keyboard');
  keyboardRowIndex = Math.min(stationRowElements.length - 1, Math.max(0, keyboardRowIndex + direction));
  stationRowElements[keyboardRowIndex].classList.add('is-keyboard');
  stationRowElements[keyboardRowIndex].scrollIntoView({ block: 'nearest' });
}

/* ───────────── bar interactions & window drag ───────────── */

let dragOrigin = null;
let suppressNextClick = false;

ui.bar.addEventListener('mousedown', (mouseEvent) => {
  suppressNextClick = false;
  if (mouseEvent.button !== 0 || mouseEvent.target.closest('button, .volume')) {
    dragOrigin = null;
    return;
  }
  dragOrigin = { x: mouseEvent.screenX, y: mouseEvent.screenY };
});

window.addEventListener('mousemove', (mouseEvent) => {
  if (!dragOrigin || !(mouseEvent.buttons & 1)) return;
  if (Math.abs(mouseEvent.screenX - dragOrigin.x) + Math.abs(mouseEvent.screenY - dragOrigin.y) < 4) return;
  dragOrigin = null;
  suppressNextClick = true;
  postToHost({ type: 'drag' });
});

window.addEventListener('mouseup', () => { dragOrigin = null; });

function handleBarToggleClick() {
  if (suppressNextClick) {
    suppressNextClick = false;
    return;
  }
  setExpanded(!isExpanded);
  rememberPanelOpen(isExpanded);
}

ui.meta.addEventListener('click', handleBarToggleClick);
ui.art.addEventListener('click', handleBarToggleClick);
ui.playButton.addEventListener('click', togglePlayback);
ui.previousButton.addEventListener('click', () => stepStation(-1));
ui.nextButton.addEventListener('click', () => stepStation(1));
ui.hideButton.addEventListener('click', () => postToHost({ type: 'hide' }));

document.addEventListener('keydown', (keyEvent) => {
  const isTypingInSearch = document.activeElement === ui.searchInput;
  const isTypingElsewhere = !isTypingInSearch && document.activeElement && document.activeElement.matches('input, textarea');
  if (isTypingElsewhere) {
    if (keyEvent.key === 'Escape') document.activeElement.blur();
    return;
  }

  if (isTypingInSearch) {
    if (keyEvent.key === 'ArrowDown' || keyEvent.key === 'ArrowUp') {
      keyEvent.preventDefault();
      moveKeyboardRow(keyEvent.key === 'ArrowDown' ? 1 : -1);
    } else if (keyEvent.key === 'Enter') {
      const chosenRow = ui.stationRows.children[Math.max(0, keyboardRowIndex)];
      const chosenStation = chosenRow && stationsByKey.get(chosenRow.dataset.key);
      if (chosenStation) selectStation(chosenStation, { autoplay: true });
    } else if (keyEvent.key === 'Escape') {
      if (ui.searchInput.value) {
        ui.searchInput.value = '';
        renderStationRows();
      } else {
        ui.searchInput.blur();
      }
    }
    return;
  }

  switch (keyEvent.key) {
    case ' ':
      keyEvent.preventDefault();
      togglePlayback();
      break;
    case 'ArrowRight':
      stepStation(1);
      break;
    case 'ArrowLeft':
      stepStation(-1);
      break;
    case 'ArrowUp':
      keyEvent.preventDefault();
      setVolumeLevel((playerState.isMuted ? 0 : playerState.volumeLevel) + VOLUME_STEP);
      break;
    case 'ArrowDown':
      keyEvent.preventDefault();
      setVolumeLevel((playerState.isMuted ? 0 : playerState.volumeLevel) - VOLUME_STEP);
      break;
    case 'm':
    case 'M':
      toggleMute();
      break;
    case 'Escape':
      if (typeof handleReleasesEscape === 'function' && handleReleasesEscape()) break;
      postToHost({ type: 'hide' });
      break;
    case 'Tab':
      break;
    default:
      if (keyEvent.key.length === 1 && !keyEvent.ctrlKey && !keyEvent.altKey && !keyEvent.metaKey) {
        if (playerState.activeTab === 'releases') setActiveTab(currentStation ? currentStation.source : 'kiss');
        if (!isExpanded) {
          setExpanded(true);
          rememberPanelOpen(true);
        }
        ui.searchInput.focus();
      }
  }
});

/* ───────────── start ───────────── */

applyVolume();
updateTabCounts();
setExpanded(false);
postToHost({ type: 'panelPreference', isOpen: playerState.isPanelOpen });
loadCatalog();
