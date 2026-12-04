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

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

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
    bool Stale);            // true = the service failed, this is older saved data

record Flight(
    string Callsign,
    string Icao24,          // the plane's unique radio address
    string Country,         // country the plane is registered in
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
    string? Notice);        // explains why the data is old, if it is

record PlaceSuggestion(string Label, string Name, string Region, string Country, string CountryCode, double Lat, double Lon);

// A saved answer and when we got it
record Cached<T>(T Value, DateTime SavedAtUtc);


// =====================================================================
//  SkyService: talks to the outside services, with caches and fallbacks
// =====================================================================
class SkyService(IHttpClientFactory httpFactory, ILogger<SkyService> log)
{
    // How long a saved answer is "fresh". Weather models update about every 15 minutes.
    // Flights: OpenSky gives anonymous users only ~400 requests per DAY for the whole
    // server, so all visitors looking at the same area share one call every 2 minutes.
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

            try
            {
                var report = await FetchWeatherAsync(p);
                Save(weatherCache, p.Key, report);
                return report;
            }
            catch (Exception ex) when (IsServiceProblem(ex))
            {
                log.LogWarning("Weather service failed for {Place}: {Message}", p.Key, ex.Message);
                // Fall back to older saved data if we have some
                return TryOld(weatherCache, p.Key, out var old) ? old with { Stale = true } : null;
            }
        }
        finally { weatherLine.Release(); }
    }

    async Task<WeatherReport> FetchWeatherAsync(GeoPoint p)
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
            Stale:         false);
    }

    // ---------------- Flights ----------------
    public async Task<(FlightReport? Report, string? Problem)> GetFlightsAsync(GeoPoint p)
    {
        if (TryFresh(flightCache, p.Key, FlightsFresh, out var fresh)) return (fresh, null);

        // Older planes available: show them right away, update in the background
        // (unless OpenSky asked us to pause; then the old data comes with a notice)
        if (DateTime.UtcNow >= openSkyBlockedUntilUtc && TryOld(flightCache, p.Key, out var old))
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

            // OpenSky told us to wait: don't ask again yet, use saved data instead
            if (DateTime.UtcNow < openSkyBlockedUntilUtc)
                return Fallback(p, $"The free flight service's daily limit was reached. Live flights return around {openSkyBlockedUntilUtc:HH:mm} UTC.");

            try
            {
                var report = await FetchFlightsAsync(p);
                Save(flightCache, p.Key, report);
                return (report, null);
            }
            catch (RateLimitedException ex)
            {
                openSkyBlockedUntilUtc = DateTime.UtcNow + ex.RetryAfter;
                log.LogWarning("OpenSky rate limit reached; pausing for {Wait}", ex.RetryAfter);
                return Fallback(p, $"The free flight service's daily limit was reached. Live flights return around {openSkyBlockedUntilUtc:HH:mm} UTC.");
            }
            catch (Exception ex) when (IsServiceProblem(ex))
            {
                log.LogWarning("Flight service failed for {Place}: {Message}", p.Key, ex.Message);
                return Fallback(p, "The flight service is busy right now. Showing the last planes we saw.");
            }
        }
        finally { flightLine.Release(); }
    }

    (FlightReport?, string?) Fallback(GeoPoint p, string notice) =>
        TryOld(flightCache, p.Key, out var old)
            ? (old with { Stale = true, Notice = notice }, null)
            : (null, notice);

    async Task<FlightReport> FetchFlightsAsync(GeoPoint p)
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
        return new FlightReport(flights.Count, flights, RadiusKm: 50, DateTime.UtcNow, Stale: false, Notice: null);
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
