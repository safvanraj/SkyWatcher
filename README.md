# SkyWatcher 🌤️✈️

A small ASP.NET Core web app that shows the **current weather** and the **live aircraft flying overhead** for a chosen location. The page refreshes itself every minute.

![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-Minimal%20API-239120?logo=csharp&logoColor=white)
![No API keys](https://img.shields.io/badge/API%20keys-none%20needed-brightgreen)

## Features

- **Live weather**: temperature, wind speed and humidity from [Open-Meteo](https://open-meteo.com/)
- **Live flights**: every aircraft inside a box of about 15 km around your location, from the [OpenSky Network](https://opensky-network.org/), with callsign, country, altitude and speed
- **Auto-refresh**: the page updates every 60 seconds
- **No sign-up**: both data sources are free and need no API keys

## Tech stack

| Layer    | Technology                                  |
|----------|---------------------------------------------|
| Backend  | ASP.NET Core 10 (Minimal APIs), `HttpClient`, `System.Text.Json` |
| Frontend | Plain HTML, CSS and JavaScript (`fetch`)    |
| Data     | Open-Meteo forecast API, OpenSky Network REST API |

## Getting started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)

### Run it

```bash
git clone https://github.com/safvanraj/SkyWatcher.git
cd SkyWatcher
dotnet run
```

Then open **http://localhost:5297** in your browser.

## Configuration

The location is set at the top of [`Program.cs`](Program.cs):

```csharp
double myLatitude  = 43.65;   // Toronto, by default
double myLongitude = -79.38;
double boxSize     = 0.15;    // about 15 km in each direction
```

Change these numbers to watch the sky above any other place.

## API endpoints

| Method | Route          | Returns |
|--------|----------------|---------|
| GET    | `/api/weather` | `{ temperature, wind, humidity, time }` |
| GET    | `/api/flights` | `{ count, flights: [{ callsign, country, altitude, speed }] }` |

Example response from `/api/flights`:

```json
{
  "count": 2,
  "flights": [
    { "callsign": "FLE2617", "country": "Canada", "altitude": 2431, "speed": 395 },
    { "callsign": "POE2942", "country": "Canada", "altitude": 617,  "speed": 249 }
  ]
}
```

Altitude is in metres and speed in km/h.

## Project structure

```
SkyWatcher/
├── Program.cs              # App setup and the two API endpoints
├── SkyWatcher.csproj       # Project file (.NET 10)
├── Properties/
│   └── launchSettings.json # Local URLs and ports
└── wwwroot/
    └── index.html          # The web page (HTML, CSS and JS)
```

## How it works

1. The browser loads `index.html` from `wwwroot`.
2. The page calls `/api/weather` and `/api/flights` on this server.
3. The server calls Open-Meteo and OpenSky, keeps only the fields it needs, and returns clean JSON.
4. The page shows the results and repeats every 60 seconds.

## Data sources

- Weather: [Open-Meteo](https://open-meteo.com/) (free, no key, CC BY 4.0)
- Flights: [The OpenSky Network](https://opensky-network.org/). Anonymous access is rate-limited, so don't refresh much more often than once a minute.

## Deploy (free)

[![Deploy to Render](https://render.com/images/deploy-to-render-button.svg)](https://render.com/deploy?repo=https://github.com/safvanraj/SkyWatcher)

The repo includes a `Dockerfile` and a `render.yaml`, so it runs on [Render](https://render.com)'s free plan:

1. Sign in to Render with GitHub.
2. Click **New → Blueprint** and pick this repo (or use the button above).
3. Click **Deploy**. Every `git push` redeploys the app automatically.

On the free plan the app sleeps after 15 minutes with no visitors, and the first visit after that takes about a minute to wake it.

To run it with Docker anywhere else:

```bash
docker build -t skywatcher .
docker run -p 8080:8080 skywatcher
```

## Author

**Mohmedsafvan Raj** · [@safvanraj](https://github.com/safvanraj)
