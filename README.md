# SkyWatcher 🌤️✈️

**Live weather and the planes flying above any place in the world, on a map.**

Search any city (or use your own location) to see the current weather and every aircraft within about 50 km: on a live map, pointing the way it's flying, with altitude, speed and whether it's climbing or descending.

![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-Minimal%20API-239120?logo=csharp&logoColor=white)
![Leaflet](https://img.shields.io/badge/Map-Leaflet-199900?logo=leaflet&logoColor=white)
![No API keys](https://img.shields.io/badge/API%20keys-none%20needed-brightgreen)

## Features

**Experience**
- 🔎 **Any place on Earth**: city search with suggestions as you type (biggest cities first; arrow keys and Enter work), or 📍 **Use my location**
- 🗺️ **Live map** of the planes around you. Each plane points in its direction of travel, and clicking a row in the table flies the map to that plane.
- 🌦️ **Rich weather**: conditions with an icon, temperature, "feels like", wind speed and direction, humidity, and local time
- ✈️ **Flight details**: callsign, aircraft type and registration (e.g. `A21N · G-TNEI`), altitude, speed, heading, climbing/descending, and distance from you, closest first
- 🛬 Planes parked at airports are hidden by default, with a checkbox to show them
- 🔁 **Units**: switch between °C, km/h and m, or °F, mph and ft
- 🔗 **Shareable links**: the address bar holds the place (`?lat=…&lon=…&name=…`), and your last place and units are remembered
- 📱 Works on phones and desktops, dark theme, keyboard and screen-reader friendly

**Robustness**
- 🔀 **Two sources for everything**: weather from Open-Meteo, falling back to MET Norway; flights from adsb.lol, falling back to OpenSky. Free services sometimes block the shared addresses of cloud hosts, so one failing source never breaks the app.
- ⚡ **Server-side caching**: weather is kept for 10 minutes and flights for 2 minutes per place, so many visitors share one call
- 🚦 **Rate-limit aware**: OpenSky (the backup) allows about 400 requests per day for anonymous use. The app respects its `429 Too Many Requests` answer and `X-Rate-Limit-Retry-After-Seconds` header, and pauses calls until then.
- 🧯 **Graceful fallback**: if a service is down or rate-limited, the app shows the last good data with a clear notice instead of an error
- 🧍‍♂️🧍‍♀️ **Stampede protection**: when many visitors ask for the same place at once, only one call goes out (tested: 10 simultaneous visitors cause 1 OpenSky request)
- ⏸️ Auto-refresh pauses while the browser tab is hidden, which saves the free services' daily limits
- 🛡️ Input validation on every endpoint, consistent `{ "error": "…" }` answers, safe DOM updates (no `innerHTML` with outside data), and culture-safe number formatting
- ❤️ `/health` endpoint for the hosting platform. It also shows each source's status and last error.
- 🔧 `DisabledSources` setting (e.g. `DisabledSources=Open-Meteo,adsb.lol`) switches sources off, to test the backups or skip a misbehaving service

## Tech stack

| Layer    | Technology |
|----------|------------|
| Backend  | ASP.NET Core 10 Minimal API, `IHttpClientFactory`, `ConcurrentDictionary` caches, `SemaphoreSlim` |
| Frontend | HTML, CSS and plain JavaScript, [Leaflet](https://leafletjs.com/) maps |
| Data     | Weather: [Open-Meteo](https://open-meteo.com/), with [MET Norway](https://api.met.no/) as backup · Aircraft: [adsb.lol](https://adsb.lol/), with [OpenSky Network](https://opensky-network.org/) as backup · City search: Open-Meteo Geocoding · Map: [OpenStreetMap](https://www.openstreetmap.org/) |
| Hosting  | Docker, [Render](https://render.com) free plan |

## Getting started

Prerequisite: the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
git clone https://github.com/safvanraj/SkyWatcher.git
cd SkyWatcher
dotnet run
```

Then open **http://localhost:5297**.

## API

| Method | Route | Returns |
|--------|-------|---------|
| GET | `/api/weather?lat=43.65&lon=-79.38` | Current weather at that point |
| GET | `/api/flights?lat=43.65&lon=-79.38` | Aircraft within ~50 km, closest first |
| GET | `/api/places?q=toro` | Up to 6 matching cities for the search box |
| GET | `/health` | `{ "status": "ok", "sources": { "adsb.lol": { "ok": true, … }, … } }` |

Without `lat` and `lon`, the weather and flight endpoints use Toronto. Invalid coordinates return `400`.

Example response from `/api/flights` (shortened):

```json
{
  "count": 52,
  "flights": [
    {
      "callsign": "WJA2128", "icao24": "c07fe9", "country": "",
      "aircraftType": "B38M", "registration": "C-FKAY",
      "lat": 43.7248, "lon": -79.4463,
      "altitudeM": 1730, "speedKmh": 474, "heading": 145, "verticalRate": 4.9,
      "onGround": false, "distanceKm": 9.9
    }
  ],
  "radiusKm": 50,
  "fetchedAtUtc": "2026-12-04T13:23:28Z",
  "stale": false,
  "notice": null,
  "source": "adsb.lol"
}
```

`stale: true` means the live service couldn't be reached and this is the last good data; `notice` explains why.

## How it works

```
Browser ──► /api/flights?lat&lon ──► SkyService
                                       ├─ fresh in cache (< 2 min)?        → answer instantly
                                       ├─ older data in cache?             → answer instantly, refresh in background
                                       ├─ wait in line (one call at a time per service)
                                       ├─ 1. adsb.lol: aircraft within 27 nm (~50 km)
                                       ├─ 2. if that fails: OpenSky ~100 × 100 km box
                                       │       (a 429 pauses OpenSky until Retry-After)
                                       └─ 3. if both fail: last good data (up to 6 h old) + notice
                                       ▼
Browser ◄── JSON ── map markers rotated to each plane's heading + table + stats
```

## Project structure

```
SkyWatcher/
├── Program.cs           # Endpoints, data records, SkyService (caching, rate limits, fallbacks)
├── SkyWatcher.csproj    # Project file (.NET 10)
├── Dockerfile           # Container build used by Render
├── render.yaml          # Render Blueprint (free web service, health check /health)
└── wwwroot/
    ├── index.html       # Page layout
    ├── style.css        # Dark theme, responsive layout
    └── app.js           # Search, geolocation, map, table, units, auto-refresh
```

## Deploy (free)

[![Deploy to Render](https://render.com/images/deploy-to-render-button.svg)](https://render.com/deploy?repo=https://github.com/safvanraj/SkyWatcher)

1. Sign in to [Render](https://render.com) with GitHub.
2. Click **New → Blueprint** and pick this repo (or use the button above).
3. Click **Deploy**.

On the free plan the app sleeps after 15 minutes with no visitors, and the first visit after that takes about a minute to wake it.

Or run it with Docker anywhere:

```bash
docker build -t skywatcher .
docker run -p 8080:8080 skywatcher
```

## Data sources and fair use

- Weather and city search: [Open-Meteo](https://open-meteo.com/) (free for non-commercial use, CC BY 4.0)
- Weather backup: [MET Norway](https://api.met.no/) Locationforecast (CC BY 4.0)
- Aircraft: [adsb.lol](https://adsb.lol/), open community ADS-B data (ODbL), with [The OpenSky Network](https://opensky-network.org/) anonymous REST API as backup. Their limits are shared by everyone using this server, which is why the app caches and backs off as described above.
- Map: © [OpenStreetMap](https://www.openstreetmap.org/copyright) contributors, shown with a dark CSS filter

## Author

**Mohmedsafvan Raj** · [@safvanraj](https://github.com/safvanraj)
