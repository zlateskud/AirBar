# AirBar

A tiny strip of widgets that lives **inside the Windows 11 taskbar**: Claude usage, an internet-radio player and
today's best exchange rate in Moldova. Switch stations, play/pause, change the volume and see whether the euro went up or down
without opening anything.

It plays every station of [Radio Record](https://www.radiorecord.ru/) (117+) and [Kiss FM Moldova](https://www.kissfm.md/)
(Kiss FM, Magic FM, Rock FM, One FM and their themed streams).

<p>
  <img src="docs/airbar-taskbar.png" alt="AirBar in the taskbar: Claude usage, the radio and the exchange rate" width="440">
</p>

<table>
  <tr>
    <td valign="top"><img src="docs/airbar-claude.png" alt="Claude usage popup" width="300"></td>
    <td valign="top"><img src="docs/airbar-rates.png" alt="Exchange rates popup" width="300"></td>
  </tr>
  <tr>
    <td colspan="2"><img src="docs/airbar-player.png" alt="The player on its New tab" width="372"></td>
  </tr>
</table>

## Features

- **Lives in the taskbar.** A compact widget that docks in the free space on the left of the taskbar, next to other taskbar widgets. As apps open and the centred icons take more room, it switches to a compact layout (without R | K), and moves next to the clock only when even that does not fit.
- **One-click controls.** Previous, play/pause and next sit in a small capsule right in the taskbar.
- **R | K switch.** Flip between Radio Record and Kiss FM. Each side remembers the station you last played, and ⏮ ⏭ stay within the side you are on.
- **Volume from the mouse wheel.** Hover and scroll. A thin violet line along the bottom shows the level.
- **Full player on click.** It opens the way you left it: with the station list if you had it open, or just the bar if you had closed the list. It shows cover art, the track that is playing, a volume slider and every station, with search and ★ favourites. When the current station is a favourite, ◀ ▶ cycle only through that side's favourites.
- **One colour per widget.** Each tile sits on its own card, lit from the top in its colour and fading to neutral by mid-height, so the numbers stay on the calm half: terracotta for Claude, violet for the radio, teal for rates. The colour carries through the tile and its popup (the radio's equalizer, volume line and player accent are violet), while amber, red and blue keep one meaning everywhere: up or warning, critical, down.
- **New songs.** The player's **New** tab lists the latest songs from Romanian and Moldovan music labels (Global Records, Universal Music Romania, MediaPro Music, Roton) and from artists you follow. You can follow an artist by pasting any YouTube link of theirs. You can sort by newest or most viewed, and a click plays the full song through the player like a station: the bar and the taskbar widget show it, ⏯ ⏮ ⏭ control it, and the YouTube player sits small in the cover tile. When a song ends the next one plays, and after the last one the radio picks up again. Shorts, live clips and mixes are left out. A small dot on the taskbar widget tells you when something new has come out, and a click then opens the player right on the New tab.
- **Live "now playing" and cover art** from each broadcaster's own API, with ICY stream metadata as a fallback.
- **Remembers everything:** last station, volume, favourites and window position.
- **Keyboard shortcuts** in the player: `Space` play/pause, `←` `→` station, `↑` `↓` volume, `M` mute, type to search, `Esc` close.
- **Tray menu.** One line per widget, in the strip's order, each with a check: click it to show or hide that widget, hover for its settings. Then *In taskbar* (or a free-floating window), *Show on*, *Start with Windows* and *Exit*. Right-click any tile opens the same menu.
- **Media keys and the Windows media flyout** are hooked up through the Media Session API.
- **Exchange rate tile.** Today's best office in Moldova from [curs.md](https://www.curs.md/ro/curs_valutar_banci) (banks and exchange offices), with its two rates as on its exchange board: "20.07 · 20.10", cumpărare then vânzare, so the bigger number is always what a euro costs you. Both rates come from the same office; yesterday's two rates sit small right above today's, and each rate is followed by its own change since yesterday: red ▲.02 when it went up, green ▼.02 when it went down, grey = when it stayed. The best office has the lowest vânzare (then the highest cumpărare); or star your own office and switch between *Best office* and *My office*. A circle shows the next working day (tomorrow, or Monday from Friday on, since BNM sets Monday's rate on Friday and the weekend keeps Friday's): solid when BNM has already set that day's official rate (published around 16:00), dashed while it is only a lean, = for no signal; red for up, green for down. Scroll over it to switch EUR → USD → RON → GBP. A click opens the details: the office card, banks' typical rate, BNM today and tomorrow, the forecast, a board of the best offices (and yours), a search over all of them, and a 30-day chart.
- **An honest forecast.** Tested on 90 days of data: once BNM has set tomorrow's rate, banks' typical rate went the same way the next day 75% of the time (79% after larger moves); before that, yesterday's direction carried on only 57% of the time, and the tile says it is only a lean. AirBar also keeps score of its own forecasts and shows the record. It is a hint, not financial advice.
- **Claude usage tile.** The 5-hour session and the week as thin bars with the time to reset, the same numbers Claude Code's `/usage` shows. Bars turn amber from 60% (or when the current pace would hit the session limit before it resets) and red from 75%; a click opens the details: both limits as gauges, the pace per hour and when the session would run out, a chart of the current session, and per-model weekly limits. It reads Claude Code's own sign-in (`~/.claude/.credentials.json`) and sends the token only to api.anthropic.com; renewing it is left to Claude Code.
- **Multiple monitors.** Right-click → *Show on* picks the monitor: *Automatic* follows whichever taskbar hosts other taskbar widgets, so they sit together, and the main taskbar otherwise; or choose a display, which AirBar keeps while it is connected: unplug it and the strip moves to the main taskbar, plug it back and the strip returns.
- **Works offline too.** Started without internet, every widget keeps trying and fills in by itself once you are back online; a radio that was playing starts again on its own.
- Follows the light or dark taskbar theme and is per-monitor DPI aware.

## Install

Requirements: **Windows 11** (Windows 10 works with the floating window), the
[.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0) and the
[WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/), which Windows 11 already ships with.

```powershell
git clone https://github.com/zlateskud/AirBar.git
cd AirBar
dotnet publish -c Release -o "$env:LOCALAPPDATA\Programs\AirBar"
& "$env:LOCALAPPDATA\Programs\AirBar\AirBar.exe"
```

To have it start automatically, right-click the widget and choose **Start with Windows**.

## Using it

| In the taskbar | Does |
|---|---|
| ⏮ ⏯ ⏭ | Previous station, play / pause, next station |
| **R** / **K** | Switch to Radio Record / Kiss FM |
| Scroll | Volume (the station name briefly shows the level) |
| Middle-click | Mute |
| Click the station name | Open the full player with all stations |
| Right-click | Menu: ☑ *Claude usage*, ☑ *Radio*, ☑ *Exchange rates* (click to show or hide, hover for settings), then *In taskbar*, *Show on*, *Start with Windows* and *Exit* |
| Rates tile: scroll / click | Switch currency / open the details |
| Hover | Long station names scroll; the tooltip shows the current track |

## iPhone widget

The exchange rate tile also comes as an iPhone widget, made with the free [Scriptable](https://apps.apple.com/app/scriptable/id1405459188) app: [`ios/AirBarRates.js`](ios/AirBarRates.js).

- **Small (home screen):** like the taskbar tile: yesterday's two rates small above today's, each rate's change since yesterday, the office, and BNM's next working day.
- **Medium:** the same for EUR and USD side by side.
- **Lock screen:** a box under the clock (rates, yesterday's, BNM's next day) or a line above it.

To install: in Scriptable tap **+**, paste the script and name it *AirBar Rates*. Then long-press the home screen (or the lock screen → Customize), add a Scriptable widget and choose *AirBar Rates* as its script. It shows EUR at the office set in `MY_OFFICE` at the top of the script, marked ★; the widget's *Parameter* takes another currency (`USD`), another office (`EUR; Trust Exchange`, any part of its name) or `best` for the best office of the day. It reads curs.md and bnm.md straight from the phone; iOS refreshes it about every 15–30 minutes.

## How it works

| Part | What it does |
|---|---|
| `TaskbarHost.cs` | AirBar's strip in the taskbar: a WPF `HwndSource` created as a child window of `Shell_TrayWnd`, with per-pixel transparency. It finds the free slot between other embedded widgets and the Start button, lines the tiles up side by side, switches them to their compact layout when room runs out, follows the taskbar theme, and re-attaches itself if Explorer restarts. |
| `ITaskbarTile.cs` | What a tile gives the host: its view, its full, minimum and compact widths, and how it reacts to the light or dark taskbar. |
| `RadioTile.cs` | The mini player tile: equalizer and station name, previous / play-pause / next, the R \| K switch and the volume line. |
| `Usage/` | The Claude usage tile. `ClaudeUsageClient` reads Claude Code's sign-in and Anthropic's usage endpoint, `ClaudeUsageService` polls every 3 minutes (10 after a 429), keeps the last good reading and projects the session's pace, and `ClaudeUsageWindow` hosts `wwwroot/claude.html`. |
| `PopupWindow.cs` + `wwwroot/popup.css` | What every tile popup shares: opening above its tile on the right monitor, closing on focus loss or Esc, and one modern look (glass cards, display figures, a short entrance animation). |
| `Rates/` | The exchange rate tile. `ExchangeRatesClient` reads curs.md's table (any date) and BNM's official XML, `ExchangeRatesStore` caches past days on disk, `RatesForecaster` holds the tested forecast rules, `RatesService` refreshes (every 30 min; BNM's next-day rate every 15 min from 15:30) and builds what the tile and the popup show, and `RatesWindow` hosts `wwwroot/rates.html`. |
| `WidgetWindow.cs` | The full player: a borderless WPF window that hosts **WebView2**. The UI is plain HTML/CSS/JS in `wwwroot/`, and audio is played by Chromium's `<audio>` element. In taskbar mode the window is parked off screen rather than hidden, because WebView2 does not start media in a page that has never been visible. |
| `NetworkBridge.cs` | Fetches what the page can't fetch itself: the Radio Record API sends no CORS headers, and ICY titles are read from the raw stream. It also reads YouTube channel feeds for new songs (public RSS, no API key) and drops Shorts by checking whether `/shorts/<id>` answers or redirects. Requests are limited to an allow-list of hosts. |
| `wwwroot/releases.js` | The New tab: which channels to watch, turning upload titles into artist and song, the "new" badge and taskbar dot, following artists, and the embedded YouTube player. |
| `wwwroot/app.js` | The station catalogue (cached for 12 h), playback with reconnect and fallback bitrates, now-playing polling, favourites and the volume curve. It pushes a compact status to the taskbar widget. |

Run with `AIRBAR_DEVTOOLS=1` to enable the WebView2 DevTools.

## Disclaimer

AirBar is an unofficial client. It is not affiliated with or endorsed by Radio Record, Kiss FM Moldova, curs.md or the National Bank of Moldova.
All streams, station names, logos and metadata belong to their respective owners. They are loaded at runtime from the
broadcasters' public endpoints, and nothing is bundled or redistributed.

## License

[MIT](LICENSE)
