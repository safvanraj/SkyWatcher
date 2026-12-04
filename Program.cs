// =====================================================================
//  SkyWatcher - live weather and the planes flying above any place
//
//  GET /api/weather?lat=..&lon=..   current weather      (Open-Meteo)
//  GET /api/flights?lat=..&lon=..   planes within ~50 km  (OpenSky Network)
//  GET /api/places?q=toro           city suggestions     (Open-Meteo Geocoding)
//  GET /health                      "ok" (used by the hosting platform)
//
//  All free services, no API keys. Answers are cached so that many visitors
//  share a few calls, and if a service fails we show the last good data.
// =====================================================================

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

// One HttpClient setup for all outside services
builder.Services.AddHttpClient("api", client =>
{
    // Don't let a slow outside service keep the visitor waiting: give up after 8 s
    // and show the last good data instead
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("SkyWatcher/2.0 (+https://github.com/safvanraj/SkyWatcher)");
});

// SkyService holds the caches, so there is exactly one shared copy
builder.Services.AddSingleton<SkyService>();

var app = builder.Build();

// Serve the web page (wwwroot/index.html, style.css, app.js)
app.UseDefaultFiles();
app.UseStaticFiles();

// ---------------------------------------------------------------------
//  Endpoints
// ---------------------------------------------------------------------
app.MapGet("/api/weather", async (double? lat, double? lon, SkyService sky) =>
{
    var place = GeoPoint.FromQuery(lat, lon);
    if (place is null) return BadLocation();

    var weather = await sky.GetWeatherAsync(place);
    return weather is null
        ? Error(502, "Weather is not available right now. Please try again in a minute.")
        : Results.Ok(weather);
});

app.MapGet("/api/flights", async (double? lat, double? lon, SkyService sky) =>
{
    var place = GeoPoint.FromQuery(lat, lon);
    if (place is null) return BadLocation();

    var (flights, problem) = await sky.GetFlightsAsync(place);
    return flights is null ? Error(503, problem!) : Results.Ok(flights);
});

app.MapGet("/api/places", async (string? q, SkyService sky) =>
{
    // Wait until the user has typed at least 2 letters
    if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2)
        return Results.Ok(Array.Empty<PlaceSuggestion>());

    return Results.Ok(await sky.SuggestPlacesAsync(q.Trim()));
});

// Health check for the hosting platform, plus how each outside service is doing
app.MapGet("/health", (SkyService sky) => Results.Ok(new { status = "ok", sources = sky.Status }));

// Warm up: as soon as the server starts, load the default place (Toronto),
// so the first visitor gets an instant answer instead of waiting for the services.
app.Lifetime.ApplicationStarted.Register(() =>
    _ = Task.Run(() => app.Services.GetRequiredService<SkyService>().WarmUpAsync(new GeoPoint(43.65, -79.38))));

app.Run();

// Every error looks the same: { "error": "message" }
static IResult Error(int statusCode, string message) =>
    Results.Json(new { error = message }, statusCode: statusCode);

static IResult BadLocation() =>
    Error(400, "Please give a valid location: lat between -90 and 90, lon between -180 and 180.");


// =====================================================================
//  Data shapes (records = simple "data boxes"; sent to the page as JSON)
// =====================================================================

// A point on Earth. Rounded to 2 decimals (about 1 km) so nearby requests share the cache.
record GeoPoint(double Lat, double Lon)
{
    public static GeoPoint? FromQuery(double? lat, double? lon)
    {
        // No location given -> Toronto, the app's home town
        if (lat is null && lon is null) return new GeoPoint(43.65, -79.38);
        if (lat is null || lon is null) return null;
        if (lat is < -90 or > 90 || lon is < -180 or > 180) return null;
        return new GeoPoint(Math.Round(lat.Value, 2), Math.Round(lon.Value, 2));
    }

    public string Key => string.Create(CultureInfo.InvariantCulture, $"{Lat:F2},{Lon:F2}");
}

record WeatherReport(
    double Temperature,     // °C
    double FeelsLike,       // °C
    double Humidity,        // %
    double WindSpeed,       // km/h
    double WindDirection,   // degrees, where the wind comes FROM (0 = north)
    int WeatherCode,        // WMO code, e.g. 0 = clear sky, 61 = rain
    bool IsDay,
    string LocalTime,       // e.g. "2026-12-04T14:30" in the place's own time zone
    string TimeZone,        // e.g. "America/Toronto"
    DateTime FetchedAtUtc,
    bool Stale,             // true = the services failed, this is older saved data
    string Source);         // which service answered, e.g. "Open-Meteo"

record Flight(
    string Callsign,
    string Icao24,          // the plane's unique radio address
    string Country,         // country the plane is registered in ("" if the source doesn't say)
    string AircraftType,    // e.g. "A320", "B77L" ("" if unknown)
    string Registration,    // e.g. "C-FJZS" ("" if unknown)
    double Lat,
    double Lon,
    double? AltitudeM,
    double? SpeedKmh,
    double? Heading,        // degrees, 0 = flying north
    double? VerticalRate,   // m/s, + climbing, - descending
    bool OnGround,
    double DistanceKm);     // from the chosen place

record FlightReport(
    int Count,
    List<Flight> Flights,
    double RadiusKm,
    DateTime FetchedAtUtc,
    bool Stale,
    string? Notice,         // explains why the data is old, if it is
    string Source);         // which service answered, e.g. "adsb.lol"

// How each outside service is doing (shown on /health, to see problems quickly)
record SourceStatus(bool Ok, string? LastError, DateTime CheckedAtUtc);

record PlaceSuggestion(string Label, string Name, string Region, string Country, string CountryCode, double Lat, double Lon);

// A saved answer and when we got it
record Cached<T>(T Value, DateTime SavedAtUtc);


// =====================================================================
//  SkyService: talks to the outside services, with caches and fallbacks
// =====================================================================
class SkyService(IHttpClientFactory httpFactory, ILogger<SkyService> log, IConfiguration config)
{
    // Sources can be switched off with a setting, e.g. the environment variable
    //   DisabledSources=Open-Meteo,adsb.lol
    // Useful to test the backups, or to stop using a service that misbehaves.
    readonly HashSet<string> disabled = (config["DisabledSources"] ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    void ThrowIfDisabled(string source)
    {
        if (disabled.Contains(source)) throw new HttpRequestException($"{source} is switched off (DisabledSources setting)");
    }

    // Every kind of data has two sources, so one service being down (or blocking the
    // shared addresses of cloud hosts) doesn't break the app:
    //   weather: Open-Meteo, then MET Norway
    //   flights: adsb.lol,   then OpenSky Network
    //
    // How long a saved answer is "fresh". Weather models update about every 15 minutes.
    // Flights: the free services have daily limits shared by the whole server,
    // so all visitors looking at the same area share one call every 2 minutes.
    static readonly TimeSpan WeatherFresh = TimeSpan.FromMinutes(10);
    static readonly TimeSpan FlightsFresh = TimeSpan.FromMinutes(2);
    static readonly TimeSpan KeepOldDataFor = TimeSpan.FromHours(6);   // used only as a fallback
    const int MaxCachedPlaces = 500;                                    // keeps memory small

    const double BoxHalfLat = 0.45;   // ~50 km north and south of the place

    readonly ConcurrentDictionary<string, Cached<WeatherReport>> weatherCache = new();
    readonly ConcurrentDictionary<string, Cached<FlightReport>> flightCache = new();

    // One outside call at a time per service, so 50 visitors arriving together
    // cause one call, not 50 ("cache stampede" protection).
    readonly SemaphoreSlim weatherLine = new(1, 1);
    readonly SemaphoreSlim flightLine = new(1, 1);

    // When OpenSky says "too many requests", we stop asking until this time
    DateTime openSkyBlockedUntilUtc = DateTime.MinValue;

    HttpClient Http => httpFactory.CreateClient("api");

    // ---------------- Service status (for /health) ----------------
    readonly ConcurrentDictionary<string, SourceStatus> status = new();
    public IReadOnlyDictionary<string, SourceStatus> Status => status;

    void Mark(string source, Exception? error) =>
        status[source] = new SourceStatus(error is null, error is null ? null : Short(error), DateTime.UtcNow);

    // e.g. "HttpRequestException: Response status code does not indicate success: 429 (Too Many Requests)."
    static string Short(Exception ex) => ex is TaskCanceledException ? "Timed out" : $"{ex.GetType().Name}: {ex.Message}";

    // Places being refreshed in the background right now (so we start only one refresh each)
    readonly ConcurrentDictionary<string, byte> refreshing = new();

    // "Answer now, update in the background": if we have older data, the visitor gets it
    // instantly and a background task fetches the new data for the next refresh.
    void RefreshInBackground(string kind, GeoPoint p, Func<GeoPoint, Task> refresh)
    {
        string key = kind + ":" + p.Key;
        if (!refreshing.TryAdd(key, 0)) return;   // already refreshing
        _ = Task.Run(async () =>
        {
            try { await refresh(p); }
            catch (Exception ex) { log.LogWarning("Background refresh of {Key} failed: {Message}", key, ex.Message); }
            finally { refreshing.TryRemove(key, out _); }
        });
    }

    public async Task WarmUpAsync(GeoPoint p)
    {
        await LoadWeatherAsync(p);
        await LoadFlightsAsync(p);
        log.LogInformation("Warm-up done for {Place}", p.Key);
    }

    // ---------------- Weather ----------------
    public async Task<WeatherReport?> GetWeatherAsync(GeoPoint p)
    {
        if (TryFresh(weatherCache, p.Key, WeatherFresh, out var fresh)) return fresh;

        // Older data available: show it right away, update in the background
        if (TryOld(weatherCache, p.Key, out var old))
        {
            RefreshInBackground("weather", p, LoadWeatherAsync);
            return old;
        }
        return await LoadWeatherAsync(p);
    }

    async Task<WeatherReport?> LoadWeatherAsync(GeoPoint p)
    {
        await weatherLine.WaitAsync();
        try
        {
            if (TryFresh(weatherCache, p.Key, WeatherFresh, out var fresh)) return fresh;   // someone just got it

            // 1st choice: Open-Meteo
            try
            {
                ThrowIfDisabled("Open-Meteo");
                var report = await FetchOpenMeteoAsync(p);
                Mark("Open-Meteo", null);
                Save(weatherCache, p.Key, report);
                return report;
            }
            catch (Exception ex) when (IsServiceProblem(ex))
            {
                Mark("Open-Meteo", ex);
                log.LogWarning("Open-Meteo failed for {Place}: {Message}", p.Key, ex.Message);
            }

            // 2nd choice: MET Norway
            try
            {
                ThrowIfDisabled("MET Norway");
                var report = await FetchMetNorwayAsync(p);
                Mark("MET Norway", null);
                Save(weatherCache, p.Key, report);
                return report;
            }
            catch (Exception ex) when (IsServiceProblem(ex))
            {
                Mark("MET Norway", ex);
                log.LogWarning("MET Norway failed for {Place}: {Message}", p.Key, ex.Message);
            }

            // Both failed: older saved data if we have some
            return TryOld(weatherCache, p.Key, out var old) ? old with { Stale = true } : null;
        }
        finally { weatherLine.Release(); }
    }

    async Task<WeatherReport> FetchOpenMeteoAsync(GeoPoint p)
    {
        // Always format numbers with a dot (.) - on some PCs C# would write "43,65"
        string url = string.Create(CultureInfo.InvariantCulture,
            $"https://api.open-meteo.com/v1/forecast?latitude={p.Lat}&longitude={p.Lon}") +
            "&current=temperature_2m,apparent_temperature,relative_humidity_2m," +
            "wind_speed_10m,wind_direction_10m,weather_code,is_day&timezone=auto";

        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        var root = doc.RootElement;
        var c = root.GetProperty("current");

        return new WeatherReport(
            Temperature:   c.GetProperty("temperature_2m").GetDouble(),
            FeelsLike:     c.GetProperty("apparent_temperature").GetDouble(),
            Humidity:      c.GetProperty("relative_humidity_2m").GetDouble(),
            WindSpeed:     c.GetProperty("wind_speed_10m").GetDouble(),
            WindDirection: c.GetProperty("wind_direction_10m").GetDouble(),
            WeatherCode:   c.GetProperty("weather_code").GetInt32(),
            IsDay:         c.GetProperty("is_day").GetInt32() == 1,
            LocalTime:     c.GetProperty("time").GetString() ?? "",
            TimeZone:      root.TryGetProperty("timezone", out var tz) ? tz.GetString() ?? "" : "",
            FetchedAtUtc:  DateTime.UtcNow,
            Stale:         false,
            Source:        "Open-Meteo");
    }

    // Backup weather: MET Norway (the Norwegian Meteorological Institute), worldwide, free.
    // Their terms ask for at most 4 decimals in the position and an identifying User-Agent.
    async Task<WeatherReport> FetchMetNorwayAsync(GeoPoint p)
    {
        string url = string.Create(CultureInfo.InvariantCulture,
            $"https://api.met.no/weatherapi/locationforecast/2.0/compact?lat={p.Lat:F4}&lon={p.Lon:F4}");

        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        var now = doc.RootElement.GetProperty("properties").GetProperty("timeseries")[0].GetProperty("data");
        var d = now.GetProperty("instant").GetProperty("details");

        double temp = d.GetProperty("air_temperature").GetDouble();
        double humidity = d.GetProperty("relative_humidity").GetDouble();
        double windMs = d.GetProperty("wind_speed").GetDouble();

        // e.g. "partlycloudy_day", "rain", "lightsnowshowers_night"
        string symbol = "";
        foreach (var period in new[] { "next_1_hours", "next_6_hours" })
            if (symbol == "" && now.TryGetProperty(period, out var next))
                symbol = next.GetProperty("summary").GetProperty("symbol_code").GetString() ?? "";

        // MET doesn't give the time zone, so estimate day/night from the longitude
        double localHour = (DateTime.UtcNow.TimeOfDay.TotalHours + p.Lon / 15 + 24) % 24;
        bool isDay = symbol.EndsWith("_day") || (!symbol.EndsWith("_night") && !symbol.EndsWith("_polartwilight") && localHour is >= 6 and < 18);

        return new WeatherReport(
            Temperature:   temp,
            FeelsLike:     Math.Round(ApparentTemperature(temp, humidity, windMs), 1),
            Humidity:      humidity,
            WindSpeed:     Math.Round(windMs * 3.6, 1),                  // m/s -> km/h
            WindDirection: d.GetProperty("wind_from_direction").GetDouble(),
            WeatherCode:   MetSymbolToWmo(symbol),
            IsDay:         isDay,
            LocalTime:     "",                                           // unknown time zone: page shows "–"
            TimeZone:      "",
            FetchedAtUtc:  DateTime.UtcNow,
            Stale:         false,
            Source:        "MET Norway");
    }

    // "Feels like" (Australian apparent temperature formula; wind in m/s)
    static double ApparentTemperature(double tempC, double humidity, double windMs)
    {
        double vapourPressure = humidity / 100 * 6.105 * Math.Exp(17.27 * tempC / (237.7 + tempC));
        return tempC + 0.33 * vapourPressure - 0.70 * windMs - 4.00;
    }

    // MET Norway symbol -> the WMO weather code the page understands
    static int MetSymbolToWmo(string symbol)
    {
        string s = symbol.Split('_')[0];
        if (s.Contains("thunder")) return 95;
        return s switch
        {
            "clearsky" => 0, "fair" => 1, "partlycloudy" => 2, "cloudy" => 3, "fog" => 45,
            "lightrain" => 61, "rain" => 63, "heavyrain" => 65,
            "lightrainshowers" => 80, "rainshowers" => 81, "heavyrainshowers" => 82,
            "lightsleet" or "sleet" or "heavysleet" or "lightsleetshowers" or "sleetshowers" or "heavysleetshowers" => 66,
            "lightsnow" => 71, "snow" => 73, "heavysnow" => 75,
            "lightsnowshowers" or "snowshowers" => 85, "heavysnowshowers" => 86,
            _ => 3,
        };
    }

    // ---------------- Flights ----------------
    public async Task<(FlightReport? Report, string? Problem)> GetFlightsAsync(GeoPoint p)
    {
        if (TryFresh(flightCache, p.Key, FlightsFresh, out var fresh)) return (fresh, null);

        // Older planes available: show them right away, update in the background
        if (TryOld(flightCache, p.Key, out var old))
        {
            RefreshInBackground("flights", p, LoadFlightsAsync);
            return (old, null);
        }
        return await LoadFlightsAsync(p);
    }

    async Task<(FlightReport? Report, string? Problem)> LoadFlightsAsync(GeoPoint p)
    {
        await flightLine.WaitAsync();
        try
        {
            if (TryFresh(flightCache, p.Key, FlightsFresh, out var fresh)) return (fresh, null);

            // 1st choice: adsb.lol
            try
            {
                ThrowIfDisabled("adsb.lol");
                var report = await FetchAdsbLolAsync(p);
                Mark("adsb.lol", null);
                Save(flightCache, p.Key, report);
                return (report, null);
            }
            catch (Exception ex) when (IsServiceProblem(ex))
            {
                Mark("adsb.lol", ex);
                log.LogWarning("adsb.lol failed for {Place}: {Message}", p.Key, ex.Message);
            }

            // 2nd choice: OpenSky (unless it told us to pause)
            if (DateTime.UtcNow >= openSkyBlockedUntilUtc)
            {
                try
                {
                    ThrowIfDisabled("OpenSky");
                    var report = await FetchOpenSkyAsync(p);
                    Mark("OpenSky", null);
                    Save(flightCache, p.Key, report);
                    return (report, null);
                }
                catch (RateLimitedException ex)
                {
                    openSkyBlockedUntilUtc = DateTime.UtcNow + ex.RetryAfter;
                    Mark("OpenSky", ex);
                    log.LogWarning("OpenSky rate limit reached; pausing for {Wait}", ex.RetryAfter);
                }
                catch (Exception ex) when (IsServiceProblem(ex))
                {
                    Mark("OpenSky", ex);
                    log.LogWarning("OpenSky failed for {Place}: {Message}", p.Key, ex.Message);
                }
            }

            // Both failed: older saved data if we have some
            return Fallback(p, "The flight services are busy right now. Showing the last planes we saw.");
        }
        finally { flightLine.Release(); }
    }

    // Main flight source: adsb.lol, a free, open community network of receivers (ODbL data).
    // Ask for every aircraft within 27 nautical miles (~50 km) of the place.
    async Task<FlightReport> FetchAdsbLolAsync(GeoPoint p)
    {
        string url = string.Create(CultureInfo.InvariantCulture, $"https://api.adsb.lol/v2/point/{p.Lat:F4}/{p.Lon:F4}/27");
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));

        var flights = new List<Flight>();
        if (doc.RootElement.TryGetProperty("ac", out var aircraft) && aircraft.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in aircraft.EnumerateArray())
            {
                double? lat = Prop(a, "lat"), lon = Prop(a, "lon");
                if (lat is null || lon is null) continue;   // no position = can't show it

                // Altitude is in feet, or the word "ground"
                bool onGround = a.TryGetProperty("alt_baro", out var altBaro) && altBaro.ValueKind == JsonValueKind.String;
                double? altFt = onGround ? null : Prop(a, "alt_baro") ?? Prop(a, "alt_geom");
                double? rateFtMin = Prop(a, "baro_rate") ?? Prop(a, "geom_rate");
                string callsign = Text(a, "flight");

                flights.Add(new Flight(
                    Callsign:     callsign == "" ? (Text(a, "r") is { Length: > 0 } reg ? reg : "Unknown") : callsign,
                    Icao24:       Text(a, "hex").TrimStart('~'),
                    Country:      "",
                    AircraftType: Text(a, "t"),
                    Registration: Text(a, "r"),
                    Lat:          lat.Value,
                    Lon:          lon.Value,
                    AltitudeM:    Round(altFt * 0.3048),                  // ft -> m
                    SpeedKmh:     Round(Prop(a, "gs") * 1.852),          // knots -> km/h
                    Heading:      Round(Prop(a, "track") ?? Prop(a, "true_heading")),
                    VerticalRate: rateFtMin is double r ? Math.Round(r * 0.00508, 1) : null,   // ft/min -> m/s
                    OnGround:     onGround,
                    DistanceKm:   Math.Round(DistanceKm(p.Lat, p.Lon, lat.Value, lon.Value), 1)));
            }
        }

        flights.Sort((a, b) => a.DistanceKm.CompareTo(b.DistanceKm));   // closest first
        return new FlightReport(flights.Count, flights, RadiusKm: 50, DateTime.UtcNow, Stale: false, Notice: null, Source: "adsb.lol");
    }

    (FlightReport?, string?) Fallback(GeoPoint p, string notice) =>
        TryOld(flightCache, p.Key, out var old)
            ? (old with { Stale = true, Notice = notice }, null)
            : (null, notice);

    // Backup flight source: OpenSky Network (anonymous, ~400 requests per day)
    async Task<FlightReport> FetchOpenSkyAsync(GeoPoint p)
    {
        // A box about 100 km x 100 km around the place. Longitude lines get closer
        // together away from the equator, so the box is made wider there.
        double halfLon = Math.Min(BoxHalfLat / Math.Max(Math.Cos(p.Lat * Math.PI / 180), 0.2), 2.0);
        string url = string.Create(CultureInfo.InvariantCulture,
            $"https://opensky-network.org/api/states/all?lamin={p.Lat - BoxHalfLat:F4}&lomin={p.Lon - halfLon:F4}" +
            $"&lamax={p.Lat + BoxHalfLat:F4}&lomax={p.Lon + halfLon:F4}");

        using var response = await Http.GetAsync(url);

        if ((int)response.StatusCode == 429)
        {
            // OpenSky says how many seconds to wait; if not, wait 15 minutes
            var wait = TimeSpan.FromMinutes(15);
            if (response.Headers.TryGetValues("X-Rate-Limit-Retry-After-Seconds", out var values) &&
                double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var secs))
                wait = TimeSpan.FromSeconds(Math.Clamp(secs, 30, 24 * 3600));
            throw new RateLimitedException(wait);
        }
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var flights = new List<Flight>();

        // "states" is null when there are no planes in the box
        if (doc.RootElement.TryGetProperty("states", out var states) && states.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in states.EnumerateArray())
            {
                double? lat = Num(s, 6), lon = Num(s, 5);
                if (lat is null || lon is null) continue;   // no position = can't show it

                string callsign = Str(s, 1).Trim();
                double? speedMs = Num(s, 9);

                flights.Add(new Flight(
                    Callsign:     callsign == "" ? "Unknown" : callsign,
                    Icao24:       Str(s, 0),
                    Country:      Str(s, 2),
                    AircraftType: "",
                    Registration: "",
                    Lat:          lat.Value,
                    Lon:          lon.Value,
                    AltitudeM:    Round(Num(s, 7) ?? Num(s, 13)),          // barometric, else GPS altitude
                    SpeedKmh:     Round(speedMs * 3.6),                    // m/s -> km/h
                    Heading:      Round(Num(s, 10)),
                    VerticalRate: Num(s, 11) is double v ? Math.Round(v, 1) : null,
                    OnGround:     s.GetArrayLength() > 8 && s[8].ValueKind == JsonValueKind.True,
                    DistanceKm:   Math.Round(DistanceKm(p.Lat, p.Lon, lat.Value, lon.Value), 1)));
            }
        }

        flights.Sort((a, b) => a.DistanceKm.CompareTo(b.DistanceKm));   // closest first
        return new FlightReport(flights.Count, flights, RadiusKm: 50, DateTime.UtcNow, Stale: false, Notice: null, Source: "OpenSky Network");
    }

    // ---------------- City suggestions ----------------
    public async Task<List<PlaceSuggestion>> SuggestPlacesAsync(string query)
    {
        var list = new List<PlaceSuggestion>();
        try
        {
            string url = "https://geocoding-api.open-meteo.com/v1/search?count=10&language=en&format=json&name="
                         + Uri.EscapeDataString(query);
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
            if (!doc.RootElement.TryGetProperty("results", out var results)) return list;

            foreach (var r in results.EnumerateArray())
            {
                // Only populated places (GeoNames codes "PPL..."), not rivers or mountains
                if (!Text(r, "feature_code").StartsWith("PPL")) continue;

                string name = Text(r, "name"), region = Text(r, "admin1"), country = Text(r, "country");
                string label = string.Join(", ", new[] { name, region, country }.Where(x => x != "").Distinct());
                if (list.Any(s => s.Label == label)) continue;

                list.Add(new PlaceSuggestion(label, name, region, country, Text(r, "country_code"),
                    r.GetProperty("latitude").GetDouble(), r.GetProperty("longitude").GetDouble()));
                if (list.Count == 6) break;
            }
        }
        catch (Exception ex) when (IsServiceProblem(ex))
        {
            // Suggestions are only a helper: if they fail, the page just shows none
            log.LogWarning("Place suggestions failed: {Message}", ex.Message);
        }
        return list;
    }

    // ---------------- Small helpers ----------------
    static bool TryFresh<T>(ConcurrentDictionary<string, Cached<T>> cache, string key, TimeSpan maxAge, out T value)
    {
        if (cache.TryGetValue(key, out var c) && DateTime.UtcNow - c.SavedAtUtc < maxAge) { value = c.Value; return true; }
        value = default!;
        return false;
    }

    static bool TryOld<T>(ConcurrentDictionary<string, Cached<T>> cache, string key, out T value) =>
        TryFresh(cache, key, KeepOldDataFor, out value);

    static void Save<T>(ConcurrentDictionary<string, Cached<T>> cache, string key, T value)
    {
        if (cache.Count >= MaxCachedPlaces) cache.Clear();   // simple way to stop it growing forever
        cache[key] = new Cached<T>(value, DateTime.UtcNow);
    }

    static bool IsServiceProblem(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException;

    static double? Num(JsonElement arr, int i) =>
        arr.GetArrayLength() > i && arr[i].ValueKind == JsonValueKind.Number ? arr[i].GetDouble() : null;

    static string Str(JsonElement arr, int i) =>
        arr.GetArrayLength() > i && arr[i].ValueKind == JsonValueKind.String ? arr[i].GetString() ?? "" : "";

    static string Text(JsonElement e, string field) =>
        e.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    static double? Round(double? v) => v is null ? null : Math.Round(v.Value);

    static double? Prop(JsonElement e, string field) =>
        e.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    // Distance between two points on Earth (haversine formula), in km
    static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371;
        double dLat = (lat2 - lat1) * Math.PI / 180, dLon = (lon2 - lon1) * Math.PI / 180;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                   Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Sqrt(a));
    }
}

// Thrown when OpenSky answers "429 Too Many Requests"
class RateLimitedException(TimeSpan retryAfter) : Exception("Rate limited")
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}
