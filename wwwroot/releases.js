'use strict';

/* New releases: the latest songs from music labels' and followed artists' YouTube channels.
   Feeds come through the host (no API key, Shorts already flagged); songs play through the bar, from a small YouTube player in the cover tile. */

const RELEASE_CACHE_KEY = 'airbar-releases-v2';
const RELEASE_STATE_KEY = 'airbar-release-state-v1';
const RELEASE_REFRESH_MS = 60 * 60 * 1000;
const RELEASE_NEW_DAYS = 7;
const DAY_MS = 24 * 60 * 60 * 1000;
const LABEL_CHANNELS = [
  { channelId: 'UCXH2R1015c-YCZ2PO-0kanQ', title: 'Global Records' },
  { channelId: 'UC3_0uwT-iWRQCEYEd5qSFcA', title: 'Universal Music Romania' },
  { channelId: 'UC6oZDJZhFSFjSSHpzkyr03g', title: 'MediaPro Music' },
  { channelId: 'UCV-iSZdmPWV9pq-t-dlYzQg', title: 'Roton' },
];
const NOT_A_SONG_PATTERN = /#shorts?\b|\blive\b|\bteaser\b|\btrailer\b|behind the scenes|making of|\bpodcast\b|\binterview\b|\bkaraoke\b|\bmix\s+20\d\d\b|\breaction\b/i;
const RELEASE_KIND_PATTERNS = [
  [/full\s+album/i, 'Full album'],
  [/lyric(al)?\s+(video|motion)|\blyrics?\b/i, 'Lyric video'],
  [/visuali[sz]er|\bvisual\b/i, 'Visualizer'],
  [/official\s+audio|\(audio\)/i, 'Audio'],
  [/official|videoclip|music\s+video/i, 'Official video'],
];

const releaseUi = {
  badge: document.getElementById('newReleaseBadge'),
  videoTitle: document.getElementById('videoTitle'),
  videoArtist: document.getElementById('videoArtist'),
  videoOpen: document.getElementById('videoOpen'),
  videoClose: document.getElementById('videoClose'),
  filters: document.getElementById('releaseFilters'),
  sort: document.getElementById('releaseSort'),
  followToggle: document.getElementById('followToggle'),
  scroller: document.getElementById('releaseScroller'),
  rows: document.getElementById('releaseRows'),
  emptyNote: document.getElementById('releaseEmptyNote'),
  followForm: document.getElementById('followForm'),
  followLink: document.getElementById('followLink'),
  followSubmit: document.getElementById('followSubmit'),
  followMessage: document.getElementById('followMessage'),
  followedChannelRows: document.getElementById('followedChannelRows'),
  labelChannelRows: document.getElementById('labelChannelRows'),
  followDone: document.getElementById('followDone'),
};

const releaseState = Object.assign(
  {
    // The artist the user pointed at when asking for this feature; removable like any other.
    followedChannels: [{ channelId: 'UCPm1DeaST-B6akwduEuJVyQ', title: 'EMAA' }],
    mutedLabelIds: [],
    seenVideoIds: [],
    filter: 'all',
    sort: 'newest',
  },
  readStoredJson(RELEASE_STATE_KEY) || {},
);

let releases = [];
let releasesLoadedAt = 0;
let isLoadingReleases = false;
let releaseLoadFailed = false;
let playingRelease = null;
let youtubePlayer = null;
let youtubeApiPromise = null;
let radioWasPlayingBeforeVideo = false;

function saveReleaseState() {
  writeStoredJson(RELEASE_STATE_KEY, releaseState);
}

/* ───────────── loading ───────────── */

function watchedChannels() {
  const watchedLabels = LABEL_CHANNELS.filter((labelChannel) => !releaseState.mutedLabelIds.includes(labelChannel.channelId));
  return [
    ...releaseState.followedChannels.map((followedChannel) => ({ ...followedChannel, isFollowed: true })),
    ...watchedLabels.map((labelChannel) => ({ ...labelChannel, isFollowed: false })),
  ];
}

/** "Artist - Song (Official Video)" → { artist, song, kind }; null for anything that is not a song. */
function parseReleaseTitle(uploadTitle) {
  if (NOT_A_SONG_PATTERN.test(uploadTitle)) return null;
  const separatorMatch = uploadTitle.match(/^(.+?)\s+[-–—]\s+(.+)$/);
  if (!separatorMatch) return null;
  const artist = separatorMatch[1].replace(/^@/, '').trim();
  const songWithDecorations = separatorMatch[2].trim();
  const kindEntry = RELEASE_KIND_PATTERNS.find(([kindPattern]) => kindPattern.test(songWithDecorations));
  const song = songWithDecorations
    .replace(/\s*[|｜].*$/, '')
    .replace(/\s*[([][^)\]]*(official|video|audio|lyric|visuali|videoclip|album|out now)[^)\]]*[)\]]/gi, '')
    .replace(/^["“„«']+|["”»']+$/g, '')
    .trim();
  if (!artist || !song) return null;
  return { artist: tidyArtistName(artist), song, kind: kindEntry ? kindEntry[1] : 'Video' };
}

/** Channel-style names read as names: "AlexVelea" → "Alex Velea", "zodierofficial" → "Zodier", "LiviuTeodorescu." → "Liviu Teodorescu". */
function tidyArtistName(rawArtist) {
  const tidiedArtist = rawArtist
    .replace(/[.\s]+$/, '')
    .replace(/(?<=\S)\s*(official|oficial)$/i, '')
    .replace(/(\p{Ll})(\p{Lu})/gu, '$1 $2')
    .trim();
  if (!tidiedArtist) return rawArtist;
  return tidiedArtist === tidiedArtist.toLowerCase()
    ? tidiedArtist.charAt(0).toUpperCase() + tidiedArtist.slice(1)
    : tidiedArtist;
}

async function fetchChannelReleases(watchedChannel) {
  const feedReply = JSON.parse(await fetchViaHost('youtubeFeed', watchedChannel.channelId));
  const channelTitle = watchedChannel.title || feedReply.channelTitle;
  return feedReply.uploads
    .filter((feedUpload) => !feedUpload.isShort)
    .map((feedUpload) => {
      const parsedTitle = parseReleaseTitle(feedUpload.title);
      if (!parsedTitle) return null;
      return {
        videoId: feedUpload.videoId,
        artist: parsedTitle.artist,
        song: parsedTitle.song,
        kind: parsedTitle.kind,
        publishedAt: feedUpload.publishedAt,
        views: feedUpload.views,
        channelId: watchedChannel.channelId,
        channelTitle,
        isFollowed: watchedChannel.isFollowed,
      };
    })
    .filter(Boolean);
}

async function refreshReleases() {
  if (isLoadingReleases || !hostBridge) return;
  isLoadingReleases = true;
  renderReleases();
  const channelOutcomes = await Promise.allSettled(watchedChannels().map(fetchChannelReleases));
  const releasesByVideoId = new Map();
  for (const channelOutcome of channelOutcomes) {
    if (channelOutcome.status !== 'fulfilled') continue;
    for (const channelRelease of channelOutcome.value) {
      if (!releasesByVideoId.has(channelRelease.videoId)) releasesByVideoId.set(channelRelease.videoId, channelRelease);
    }
  }
  const everyChannelFailed = channelOutcomes.length > 0 && channelOutcomes.every((channelOutcome) => channelOutcome.status === 'rejected');
  isLoadingReleases = false;
  releaseLoadFailed = everyChannelFailed;
  if (!everyChannelFailed) {
    releases = [...releasesByVideoId.values()];
    releasesLoadedAt = Date.now();
    writeStoredJson(RELEASE_CACHE_KEY, { savedAt: releasesLoadedAt, releases });
    const knownVideoIds = new Set(releases.map((release) => release.videoId));
    releaseState.seenVideoIds = releaseState.seenVideoIds.filter((seenVideoId) => knownVideoIds.has(seenVideoId));
    saveReleaseState();
  }
  if (isReleasesTabOpen()) markReleasesSeen();
  renderReleases();
  publishStatus();
}

window.addEventListener('online', () => {
  if (releaseLoadFailed) refreshReleases();
});

function loadReleases() {
  const cachedReleases = readStoredJson(RELEASE_CACHE_KEY);
  if (cachedReleases && Array.isArray(cachedReleases.releases)) {
    releases = cachedReleases.releases;
    releasesLoadedAt = cachedReleases.savedAt || 0;
    renderReleases();
    publishStatus();
  }
  if (Date.now() - releasesLoadedAt > RELEASE_REFRESH_MS) refreshReleases();
  setInterval(() => {
    if (Date.now() - releasesLoadedAt > RELEASE_REFRESH_MS) refreshReleases();
  }, 10 * 60 * 1000);
}

/* ───────────── new-song signal (taskbar dot, tab badge) ───────────── */

const NEWEST_SORT_ICON = '<svg viewBox="0 0 24 24"><circle cx="12" cy="12" r="8"/><path d="M12 8v4l2.5 2"/></svg>';
const POPULAR_SORT_ICON = '<svg viewBox="0 0 24 24"><path d="M5 19V13M12 19V6M19 19v-9"/></svg>';
let releasesUnseenWhenOpened = new Set();

function isNewRelease(release) {
  return Date.now() - release.publishedAt <= RELEASE_NEW_DAYS * DAY_MS;
}

function unseenNewReleases() {
  return releases
    .filter((release) => isNewRelease(release) && !releaseState.seenVideoIds.includes(release.videoId))
    .sort((firstRelease, secondRelease) => secondRelease.publishedAt - firstRelease.publishedAt);
}

/** Read by app.js when it reports status to the taskbar widget. */
function readNewReleaseSummary() {
  const unseenReleases = unseenNewReleases();
  return {
    count: unseenReleases.length,
    label: unseenReleases.length ? `${unseenReleases[0].artist} – ${unseenReleases[0].song}` : '',
  };
}

function markReleasesSeen() {
  const unseenReleases = unseenNewReleases();
  if (!unseenReleases.length) return;
  releaseState.seenVideoIds.push(...unseenReleases.map((release) => release.videoId));
  saveReleaseState();
  renderReleaseBadge();
  publishStatus();
}

/** A dot, not a number: it only says there is something you have not seen, like the dot on the taskbar tile. */
function renderReleaseBadge() {
  const unseenCount = unseenNewReleases().length;
  releaseUi.badge.classList.toggle('is-visible', unseenCount > 0);
  releaseUi.badge.title = unseenCount === 1 ? '1 new song' : `${unseenCount} new songs`;
}

/* ───────────── list ───────────── */

function isReleasesTabOpen() {
  return isExpanded && playerState.activeTab === 'releases';
}

function formatViews(viewCount) {
  if (viewCount >= 1000000) return `${(viewCount / 1000000).toFixed(1).replace('.0', '')}M views`;
  if (viewCount >= 100000) return `${Math.round(viewCount / 1000)}K views`;
  if (viewCount >= 1000) return `${(viewCount / 1000).toFixed(1).replace('.0', '')}K views`;
  return `${viewCount} views`;
}

function formatAge(publishedAt) {
  const ageDays = Math.floor((Date.now() - publishedAt) / DAY_MS);
  if (ageDays <= 0) return 'today';
  if (ageDays === 1) return 'yesterday';
  if (ageDays < 14) return `${ageDays} days ago`;
  return `${Math.round(ageDays / 7)} weeks ago`;
}

function visibleReleases() {
  return releases
    .filter((release) => releaseState.filter === 'all' || (releaseState.filter === 'following' ? release.isFollowed : !release.isFollowed))
    .sort((firstRelease, secondRelease) => (releaseState.sort === 'popular'
      ? secondRelease.views - firstRelease.views
      : secondRelease.publishedAt - firstRelease.publishedAt));
}

function renderReleases() {
  renderReleaseBadge();
  const releaseCountByFilter = {
    all: releases.length,
    following: releases.filter((release) => release.isFollowed).length,
    labels: releases.filter((release) => !release.isFollowed).length,
  };
  for (const filterChip of releaseUi.filters.querySelectorAll('.chip')) {
    filterChip.classList.toggle('is-active', filterChip.dataset.filter === releaseState.filter);
    filterChip.title = `${releaseCountByFilter[filterChip.dataset.filter]} songs in the last 30 days`;
  }
  const isPopularFirst = releaseState.sort === 'popular';
  releaseUi.sort.innerHTML = isPopularFirst ? POPULAR_SORT_ICON : NEWEST_SORT_ICON;
  releaseUi.sort.title = isPopularFirst ? 'Most viewed first · click for newest first' : 'Newest first · click for most viewed first';
  releaseUi.sort.setAttribute('aria-label', releaseUi.sort.title);

  const shownReleases = visibleReleases();
  releaseUi.rows.innerHTML = shownReleases.map((release) => {
    const isPlaying = playingRelease && playingRelease.videoId === release.videoId;
    const artistLine = [release.artist, formatAge(release.publishedAt), formatViews(release.views)].join(' · ');
    const rowTitle = `${release.artist} – ${release.song}\n${release.kind} · ${release.channelTitle}`;
    const isUnseen = releasesUnseenWhenOpened.has(release.videoId);
    return `<li class="release-row${isPlaying ? ' is-playing' : ''}" data-video-id="${escapeHtml(release.videoId)}" title="${escapeHtml(rowTitle)}">
      <div class="release-thumb">
        <img src="https://i.ytimg.com/vi/${escapeHtml(release.videoId)}/mqdefault.jpg" loading="lazy" alt="" draggable="false">
      </div>
      <div class="release-text">
        <div class="release-song">${escapeHtml(release.song)}</div>
        <div class="release-meta">${escapeHtml(artistLine)}</div>
      </div>
      ${isUnseen ? '<span class="release-unseen" aria-label="new"></span>' : '<span></span>'}
    </li>`;
  }).join('');

  let emptyText = '';
  if (!shownReleases.length) {
    if (isLoadingReleases) emptyText = 'Looking for new songs…';
    else if (releaseLoadFailed) emptyText = 'Couldn’t reach YouTube. Trying again later.';
    else if (releaseState.filter === 'following' && !releaseState.followedChannels.length) emptyText = 'Follow an artist to see their new songs here.';
    else emptyText = 'No new songs in the last 30 days.';
  }
  releaseUi.emptyNote.textContent = emptyText;
  releaseUi.emptyNote.classList.toggle('is-visible', Boolean(emptyText));
}

releaseUi.filters.addEventListener('click', (clickEvent) => {
  const filterChip = clickEvent.target.closest('.chip');
  if (!filterChip) return;
  releaseState.filter = filterChip.dataset.filter;
  saveReleaseState();
  renderReleases();
  releaseUi.scroller.scrollTop = 0;
});

releaseUi.sort.addEventListener('click', () => {
  releaseState.sort = releaseState.sort === 'popular' ? 'newest' : 'popular';
  saveReleaseState();
  renderReleases();
  releaseUi.scroller.scrollTop = 0;
});

releaseUi.rows.addEventListener('click', (clickEvent) => {
  const releaseRow = clickEvent.target.closest('.release-row');
  const chosenRelease = releaseRow && releases.find((release) => release.videoId === releaseRow.dataset.videoId);
  if (chosenRelease) playRelease(chosenRelease);
});

/* ───────────── song playback ─────────────
   A song plays like a station: the bar shows it, ⏯ ⏮ ⏭ and the taskbar controls drive it,
   and the YouTube player sits small in the cover tile. */

const SONG_ACCENT = '#a78bfa';

function loadYoutubeApi() {
  if (window.YT && window.YT.Player) return Promise.resolve(window.YT);
  if (!youtubeApiPromise) {
    youtubeApiPromise = new Promise((resolve, reject) => {
      window.onYouTubeIframeAPIReady = () => resolve(window.YT);
      const apiScript = document.createElement('script');
      apiScript.src = 'https://www.youtube.com/iframe_api';
      apiScript.onerror = () => {
        youtubeApiPromise = null;
        reject(new Error('YouTube player unavailable'));
      };
      document.head.appendChild(apiScript);
    });
  }
  return youtubeApiPromise;
}

function songThumbnailUrl(release) {
  return `https://i.ytimg.com/vi/${encodeURIComponent(release.videoId)}/hqdefault.jpg`;
}

function showSongInBar(release) {
  ui.stationName.textContent = release.song;
  ui.sourceDot.className = 'source-dot youtube';
  ui.art.style.setProperty('--tile', '#000');
  setArtwork(songThumbnailUrl(release), false);
  showTrackText(release.artist);
  if ('mediaSession' in navigator) {
    navigator.mediaSession.metadata = new MediaMetadata({
      title: release.song,
      artist: release.artist,
      album: release.channelTitle,
      artwork: [{ src: songThumbnailUrl(release), sizes: '480x360' }],
    });
  }
}

/** Read by app.js: what the taskbar widget shows while a song plays. */
function readSongStatus() {
  return {
    stationTitle: playingRelease.song,
    source: 'youtube',
    trackLabel: playingRelease.artist,
    accentHex: SONG_ACCENT,
    artworkUrl: songThumbnailUrl(playingRelease),
    artworkIsLogo: false,
  };
}

function showSongProblem(problemText) {
  releaseUi.videoArtist.textContent = problemText;
  showTrackText(problemText, true);
  setPlaybackStatus('paused');
}

async function playRelease(release) {
  if (!playingRelease) radioWasPlayingBeforeVideo = wantsPlayback;
  if (wantsPlayback) stopPlayback({ rememberStopped: false });
  playingRelease = release;
  document.body.classList.add('is-watching');
  releaseUi.videoTitle.textContent = release.song;
  releaseUi.videoArtist.textContent = `${release.artist} · ${release.channelTitle}`;
  releaseUi.videoOpen.href = `https://www.youtube.com/watch?v=${encodeURIComponent(release.videoId)}`;
  showSongInBar(release);
  setPlaybackStatus('loading');
  renderReleases();

  try {
    const youtubeApi = await loadYoutubeApi();
    if (playingRelease !== release) return;
    if (youtubePlayer && youtubePlayer.loadVideoById) {
      youtubePlayer.loadVideoById(release.videoId);
      syncVideoVolume();
      return;
    }
    youtubePlayer = new youtubeApi.Player('videoPlayer', {
      videoId: release.videoId,
      playerVars: { autoplay: 1, playsinline: 1, rel: 0, controls: 0, disablekb: 1, origin: location.origin },
      events: {
        onReady: (readyEvent) => {
          syncVideoVolume();
          readyEvent.target.playVideo();
        },
        onStateChange: (stateEvent) => {
          if (!playingRelease) return;
          const playerStates = youtubeApi.PlayerState;
          if (stateEvent.data === playerStates.PLAYING) setPlaybackStatus('playing');
          else if (stateEvent.data === playerStates.PAUSED) setPlaybackStatus('paused');
          else if (stateEvent.data === playerStates.BUFFERING) setPlaybackStatus('loading');
          else if (stateEvent.data === playerStates.ENDED) playFollowingSong();
        },
        onError: () => showSongProblem('This song can’t play here · open it on YouTube ↗'),
      },
    });
  } catch {
    showSongProblem('YouTube player didn’t load · open it on YouTube ↗');
  }
}

/** When a song ends, the next one in the list plays; after the last one the radio comes back. */
function playFollowingSong() {
  const listedReleases = visibleReleases();
  const playingIndex = listedReleases.findIndex((release) => release.videoId === playingRelease.videoId);
  const followingRelease = playingIndex >= 0 ? listedReleases[playingIndex + 1] : null;
  if (followingRelease) playRelease(followingRelease);
  else closeVideo({ resumeRadio: true });
}

/** ⏮ ⏭ while a song plays: move through the list as it is shown. */
function stepSong(direction) {
  const listedReleases = visibleReleases();
  if (!listedReleases.length) return;
  const playingIndex = listedReleases.findIndex((release) => release.videoId === playingRelease.videoId);
  const steppedIndex = (Math.max(0, playingIndex) + direction + listedReleases.length) % listedReleases.length;
  playRelease(listedReleases[steppedIndex]);
}

function pauseSong() {
  try {
    if (youtubePlayer && youtubePlayer.pauseVideo) youtubePlayer.pauseVideo();
  } catch {
    /* the player may still be loading */
  }
}

function resumeSong() {
  try {
    if (youtubePlayer && youtubePlayer.playVideo) youtubePlayer.playVideo();
  } catch {
    /* the player may still be loading */
  }
}

function toggleSong() {
  if (currentPlaybackStatus === 'paused') resumeSong();
  else pauseSong();
}

function closeVideo({ resumeRadio }) {
  if (!playingRelease) return;
  try {
    if (youtubePlayer && youtubePlayer.stopVideo) youtubePlayer.stopVideo();
  } catch {
    /* the player may still be loading */
  }
  playingRelease = null;
  document.body.classList.remove('is-watching');
  setPlaybackStatus('paused');
  if (currentStation) renderCurrentStation();
  renderReleases();
  const shouldResumeRadio = resumeRadio && radioWasPlayingBeforeVideo;
  radioWasPlayingBeforeVideo = false;
  if (shouldResumeRadio) startPlayback();
}

/** Called by app.js before the radio starts: one sound at a time. */
function pauseVideoForRadio() {
  if (!playingRelease) return;
  radioWasPlayingBeforeVideo = false;
  closeVideo({ resumeRadio: false });
}

/** Called by app.js whenever the volume changes, so the song follows AirBar's volume. */
function syncVideoVolume() {
  if (!youtubePlayer || !youtubePlayer.setVolume) return;
  try {
    youtubePlayer.setVolume(Math.round(Math.pow(playerState.isMuted ? 0 : playerState.volumeLevel, 1.5) * 100));
  } catch {
    /* not ready yet; onReady syncs again */
  }
}

releaseUi.videoClose.addEventListener('click', () => closeVideo({ resumeRadio: true }));
releaseUi.videoOpen.addEventListener('click', pauseSong);

/* ───────────── follow ───────────── */

function setFollowing(isFollowing) {
  document.body.classList.toggle('is-following', isFollowing);
  if (isFollowing) {
    renderChannels();
    releaseUi.followMessage.textContent = '';
    releaseUi.followMessage.classList.remove('is-error');
    requestAnimationFrame(() => releaseUi.followLink.focus());
  }
}

function renderChannels() {
  const releaseCountByChannel = new Map();
  for (const release of releases) releaseCountByChannel.set(release.channelId, (releaseCountByChannel.get(release.channelId) || 0) + 1);
  const songCountNote = (channelId) => {
    const songCount = releaseCountByChannel.get(channelId) || 0;
    return songCount === 1 ? '1 song' : `${songCount} songs`;
  };

  releaseUi.followedChannelRows.innerHTML = releaseState.followedChannels.length
    ? releaseState.followedChannels.map((followedChannel) => `<li class="channel-row">
        <span class="channel-name">${escapeHtml(followedChannel.title)}</span>
        <span class="channel-note">${songCountNote(followedChannel.channelId)}</span>
        <button class="channel-remove" data-unfollow="${escapeHtml(followedChannel.channelId)}">Remove</button>
      </li>`).join('')
    : '<li class="channel-empty">No artists yet.</li>';

  releaseUi.labelChannelRows.innerHTML = LABEL_CHANNELS.map((labelChannel) => {
    const isWatched = !releaseState.mutedLabelIds.includes(labelChannel.channelId);
    return `<li class="channel-row">
      <label>
        <input type="checkbox" data-label="${escapeHtml(labelChannel.channelId)}"${isWatched ? ' checked' : ''}>
        <span class="channel-name">${escapeHtml(labelChannel.title)}</span>
      </label>
      <span class="channel-note">${isWatched ? songCountNote(labelChannel.channelId) : 'off'}</span>
    </li>`;
  }).join('');
}

releaseUi.followToggle.addEventListener('click', () => setFollowing(true));
releaseUi.followDone.addEventListener('click', () => setFollowing(false));

releaseUi.followForm.addEventListener('submit', async (submitEvent) => {
  submitEvent.preventDefault();
  const pastedLink = releaseUi.followLink.value.trim();
  if (!pastedLink) return;
  releaseUi.followSubmit.disabled = true;
  releaseUi.followMessage.classList.remove('is-error');
  releaseUi.followMessage.textContent = 'Finding the channel…';
  try {
    const resolvedChannel = JSON.parse(await fetchViaHost('youtubeChannel', pastedLink));
    const isAlreadyFollowed = releaseState.followedChannels.some((followedChannel) => followedChannel.channelId === resolvedChannel.channelId);
    if (isAlreadyFollowed) {
      releaseUi.followMessage.textContent = `Already following ${resolvedChannel.channelTitle}.`;
    } else {
      releaseState.followedChannels.push({ channelId: resolvedChannel.channelId, title: resolvedChannel.channelTitle });
      saveReleaseState();
      releaseUi.followMessage.textContent = `Following ${resolvedChannel.channelTitle}. Their new songs will show up here.`;
      releaseUi.followLink.value = '';
      renderChannels();
      releasesLoadedAt = 0;
      refreshReleases();
    }
  } catch {
    releaseUi.followMessage.classList.add('is-error');
    releaseUi.followMessage.textContent = 'That doesn’t look like a YouTube link to a song or channel.';
  } finally {
    releaseUi.followSubmit.disabled = false;
  }
});

releaseUi.followedChannelRows.addEventListener('click', (clickEvent) => {
  const removeButton = clickEvent.target.closest('[data-unfollow]');
  if (!removeButton) return;
  releaseState.followedChannels = releaseState.followedChannels.filter((followedChannel) => followedChannel.channelId !== removeButton.dataset.unfollow);
  releases = releases.filter((release) => release.channelId !== removeButton.dataset.unfollow);
  saveReleaseState();
  renderChannels();
  renderReleases();
  publishStatus();
});

releaseUi.labelChannelRows.addEventListener('change', (changeEvent) => {
  const labelCheckbox = changeEvent.target.closest('[data-label]');
  if (!labelCheckbox) return;
  const labelChannelId = labelCheckbox.dataset.label;
  releaseState.mutedLabelIds = releaseState.mutedLabelIds.filter((mutedLabelId) => mutedLabelId !== labelChannelId);
  if (!labelCheckbox.checked) {
    releaseState.mutedLabelIds.push(labelChannelId);
    releases = releases.filter((release) => release.channelId !== labelChannelId);
    renderReleases();
    publishStatus();
  } else {
    releasesLoadedAt = 0;
    refreshReleases();
  }
  saveReleaseState();
  renderChannels();
});

/* ───────────── tab hooks (called from app.js) ───────────── */

function handleReleasesTabShown() {
  // Songs still unseen at this moment keep their dot while the tab is open, though they count as seen from now on.
  releasesUnseenWhenOpened = new Set(unseenNewReleases().map((release) => release.videoId));
  renderReleases();
  markReleasesSeen();
  if (Date.now() - releasesLoadedAt > RELEASE_REFRESH_MS) refreshReleases();
}

/** Escape inside the New tab: leave the follow panel first. */
function handleReleasesEscape() {
  if (document.body.classList.contains('is-following')) {
    setFollowing(false);
    return true;
  }
  return false;
}

loadReleases();
