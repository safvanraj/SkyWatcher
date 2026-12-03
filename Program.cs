using System.Text.Json;

// ===== 1. SETUP =====
var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// Show the web page from the "wwwroot" folder (index.html)
app.UseDefaultFiles();
app.UseStaticFiles();

// ===== 2. MY LOCATION (change these to your own numbers!) =====
double myLatitude = 43.65;
double myLongitude = -79.38;

// How big is the "sky box" above me? 0.15 is roughly 15 km each way
double boxSize = 0.15;

// A messenger that talks to other APIs
HttpClient client = new HttpClient();
client.DefaultRequestHeaders.UserAgent.ParseAdd("SkyWatcher/1.0");

// ===== 3. WEATHER ENDPOINT: /api/weather =====
app.MapGet("/api/weather", async () =>
{
    try
    {
        string url = "https://api.open-meteo.com/v1/forecast"
            + "?latitude=" + myLatitude
            + "&longitude=" + myLongitude
            + "&current=temperature_2m,wind_speed_10m,relative_humidity_2m";

        string json = await client.GetStringAsync(url);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement current = doc.RootElement.GetProperty("current");

        return Results.Ok(new
        {
            temperature = current.GetProperty("temperature_2m").GetDouble(),
            wind = current.GetProperty("wind_speed_10m").GetDouble(),
            humidity = current.GetProperty("relative_humidity_2m").GetDouble(),
            time = current.GetProperty("time").GetString()
        });
    }
    catch (Exception ex)
    {
        return Results.Problem("Could not get weather: " + ex.Message);
    }
});

// ===== 4. FLIGHTS ENDPOINT: /api/flights =====
app.MapGet("/api/flights", async () =>
{
    try
    {
        string url = "https://opensky-network.org/api/states/all"
            + "?lamin=" + (myLatitude - boxSize)
            + "&lomin=" + (myLongitude - boxSize)
            + "&lamax=" + (myLatitude + boxSize)
            + "&lomax=" + (myLongitude + boxSize);

        string json = await client.GetStringAsync(url);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement states = doc.RootElement.GetProperty("states");

        List<object> flights = new List<object>();

        // "states" is empty (null) when there are no planes
        if (states.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement plane in states.EnumerateArray())
            {
                string callsign = plane[1].GetString()?.Trim() ?? "";
                string country = plane[2].GetString() ?? "";

                double altitude = 0;
                if (plane[7].ValueKind == JsonValueKind.Number)
                {
                    altitude = plane[7].GetDouble();          // metres
                }

                double speed = 0;
                if (plane[9].ValueKind == JsonValueKind.Number)
                {
                    speed = plane[9].GetDouble() * 3.6;      // m/s -> km/h
                }

                flights.Add(new
                {
                    callsign = callsign == "" ? "Unknown" : callsign,
                    country = country,
                    altitude = Math.Round(altitude),
                    speed = Math.Round(speed)
                });
            }
        }

        return Results.Ok(new { count = flights.Count, flights = flights });
    }
    catch (Exception ex)
    {
        return Results.Problem("Could not get flights: " + ex.Message);
    }
});

// ===== 5. START THE APP =====
app.Run();
