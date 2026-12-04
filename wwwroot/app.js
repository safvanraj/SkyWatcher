// ============================================================
//  SkyWatcher - web page code (runs in the browser)
// ============================================================

const DEFAULT_PLACE = { name: "Toronto, Ontario, Canada", lat: 43.65, lon: -79.38 };
const REFRESH_SECONDS = 60;

const $ = (id) => document.getElementById(id);

// ---------- State ----------
let place = loadStartPlace();             // the place we are watching
let imperial = localStorage.getItem("units") === "imperial";
let showGround = localStorage.getItem("showGround") === "yes";
let lastRefresh = 0;                      // time of the last refresh (ms)
let loadId = 0;                           // stops old answers from overwriting new ones
let lastWeather = null, lastFlights = null;
let selectedIcao = null;

// ============================================================
//  Units and formatting
// ============================================================
const fmt = {
  temp: (c) => imperial ? `${Math.round(c * 9 / 5 + 32)}°F` : `${Math.round(c)}°C`,
  speed: (kmh) => kmh == null ? "–" : imperial ? `${Math.round(kmh / 1.609344)} mph` : `${Math.round(kmh)} km/h`,
  alt: (m) => m == null ? "–" : imperial ? `${Math.round(m * 3.28084).toLocaleString()} ft` : `${Math.round(m).toLocaleString()} m`,
  dist: (km) => imperial ? `${(km / 1.609344).toFixed(1)} mi` : `${km.toFixed(1)} km`,
};

const COMPASS = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];
const compass = (deg) => COMPASS[Math.round(((deg % 360) + 360) % 360 / 45) % 8];

// WMO weather codes -> words and an emoji
function describeWeather(code, isDay) {
  const table = {
    0: ["Clear sky", isDay ? "☀️" : "🌙"], 1: ["Mainly clear", isDay ? "🌤️" : "🌙"],
    2: ["Partly cloudy", "⛅"], 3: ["Overcast", "☁️"], 45: ["Fog", "🌫️"], 48: ["Freezing fog", "🌫️"],
    51: ["Light drizzle", "🌦️"], 53: ["Drizzle", "🌦️"], 55: ["Heavy drizzle", "🌧️"],
    56: ["Freezing drizzle", "🌧️"], 57: ["Freezing drizzle", "🌧️"],
    61: ["Light rain", "🌦️"], 63: ["Rain", "🌧️"], 65: ["Heavy rain", "🌧️"],
    66: ["Freezing rain", "🌧️"], 67: ["Freezing rain", "🌧️"],
    71: ["Light snow", "🌨️"], 73: ["Snow", "❄️"], 75: ["Heavy snow", "❄️"], 77: ["Snow grains", "🌨️"],
    80: ["Rain showers", "🌦️"], 81: ["Rain showers", "🌧️"], 82: ["Violent rain showers", "⛈️"],
    85: ["Snow showers", "🌨️"], 86: ["Heavy snow showers", "❄️"],
    95: ["Thunderstorm", "⛈️"], 96: ["Thunderstorm with hail", "⛈️"], 99: ["Thunderstorm with hail", "⛈️"],
  };
  const [text, icon] = table[code] || ["Unknown", "🌡️"];
  return { text, icon };
}

// "CA" -> 🇨🇦
function flag(countryCode) {
  if (!countryCode || countryCode.length !== 2) return "📍";
  return String.fromCodePoint(...[...countryCode.toUpperCase()].map(c => 0x1F1E6 + c.charCodeAt(0) - 65));
}

// Small helper to build HTML elements safely (text is never treated as HTML)
function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  Object.assign(node, props);
  for (const child of children) node.append(child);
  return node;
}

// ============================================================
//  Where to start: link (?lat=&lon=&name=) > last visit > Toronto
// ============================================================
function loadStartPlace() {
  const q = new URLSearchParams(location.search);
  const lat = parseFloat(q.get("lat")), lon = parseFloat(q.get("lon"));
  if (isFinite(lat) && isFinite(lon) && Math.abs(lat) <= 90 && Math.abs(lon) <= 180)
    return { name: q.get("name") || `${lat.toFixed(2)}, ${lon.toFixed(2)}`, lat, lon };

  try {
    const saved = JSON.parse(localStorage.getItem("place"));
    if (saved && isFinite(saved.lat) && isFinite(saved.lon)) return saved;
  } catch { /* nothing saved */ }

  return DEFAULT_PLACE;
}

function setPlace(newPlace) {
  place = newPlace;
  localStorage.setItem("place", JSON.stringify(place));

  // Put the place in the address bar, so the link can be shared
  const q = new URLSearchParams({ lat: place.lat.toFixed(4), lon: place.lon.toFixed(4), name: place.name });
  history.replaceState(null, "", "?" + q.toString());

  selectedIcao = null;

  // New place: clear the old place's numbers and show "loading" placeholders
  lastWeather = null;
  lastFlights = null;
  $("weather-body").replaceChildren(el("div", { className: "skeleton", style: "height: 96px" }));
  for (const id of ["plane-count", "closest", "highest"]) $(id).textContent = "…";
  $("flight-rows").replaceChildren(el("tr", {}, el("td", { colSpan: 6, className: "muted", textContent: "Looking for planes…" })));
  $("status").textContent = "Loading…";

  refresh();
}

// ============================================================
//  Loading data
// ============================================================
async function getJson(url) {
  let response;
  try {
    // Never wait forever: give up after 20 seconds
    response = await fetch(url, { signal: AbortSignal.timeout(20000) });
  } catch {
    throw new Error(navigator.onLine ? "The server is taking too long to answer. Please try again." : "You are offline.");
  }
  let data = null;
  try { data = await response.json(); } catch { /* not JSON */ }
  if (!response.ok) throw new Error((data && data.error) || "Something went wrong. Please try again.");
  return data;
}

async function refresh() {
  const id = ++loadId;
  lastRefresh = Date.now();
  $("place-name").textContent = place.name;
  document.title = `SkyWatcher – ${place.name.split(",")[0]}`;

  // Show the map at the new place right away (planes are added when they arrive)
  if (!lastFlights) drawMap([]);

  // Weather and planes load side by side; each one is shown as soon as it arrives,
  // so a slow flight service never holds up the weather.
  // "id !== loadId" means the user picked another place meanwhile: ignore old answers.
  const query = `lat=${place.lat}&lon=${place.lon}`;

  const weatherDone = getJson("/api/weather?" + query)
    .then(w => { if (id === loadId) { lastWeather = w; showWeather(); } })
    .catch(e => { if (id === loadId) showWeatherError(e.message); });

  const flightsDone = getJson("/api/flights?" + query)
    .then(f => { if (id === loadId) { lastFlights = f; showFlights(); } })
    .catch(e => { if (id === loadId) showFlightsError(e.message); });

  await Promise.all([weatherDone, flightsDone]);
  if (id !== loadId) return;
  showBanner();
  updateStatus();
}

// ============================================================
//  Showing the weather
// ============================================================
function showWeather() {
  const w = lastWeather;
  const { text, icon } = describeWeather(w.weatherCode, w.isDay);
  const localTime = w.localTime ? new Date(w.localTime).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }) : "–";

  // The wind comes FROM windDirection, so the arrow points the other way (where it blows)
  const arrow = el("span", { className: "wind-arrow", textContent: "↑", title: `from ${compass(w.windDirection)}` });
  arrow.style.transform = `rotate(${w.windDirection + 180}deg)`;

  const details = el("dl", { className: "weather-details" },
    el("dt", { textContent: "Wind" }), el("dd", {}, `${fmt.speed(w.windSpeed)} `, arrow, ` ${compass(w.windDirection)}`),
    el("dt", { textContent: "Humidity" }), el("dd", { textContent: `${Math.round(w.humidity)}%` }),
    el("dt", { textContent: "Local time" }), el("dd", { textContent: localTime }),
  );

  $("weather-body").replaceChildren(
    el("div", { className: "weather-icon", textContent: icon, ariaHidden: "true" }),
    el("div", { className: "weather-main" },
      el("div", { className: "temp", textContent: fmt.temp(w.temperature) }),
      el("div", { className: "desc", textContent: text }),
      el("div", { className: "feels", textContent: `Feels like ${fmt.temp(w.feelsLike)}` })),
    details,
  );
}

function showWeatherError(message) {
  const retry = el("button", { className: "btn", textContent: "Try again", onclick: refresh });
  $("weather-body").replaceChildren(el("div", { className: "error-box" }, message, el("br"), retry));
}

// ============================================================
//  Showing the planes (summary, map and table)
// ============================================================
function showFlights() {
  const all = lastFlights.flights;
  const flying = all.filter(f => !f.onGround);
  const grounded = all.length - flying.length;

  // "Show planes on the ground" checkbox (airports can have dozens of parked planes)
  $("ground-toggle").hidden = grounded === 0;
  $("ground-count").textContent = grounded;
  const shown = showGround ? all : flying;

  $("plane-count").textContent = flying.length;
  $("closest").textContent = flying.length ? fmt.dist(flying[0].distanceKm) : "–";
  const highest = flying.reduce((max, f) => (f.altitudeM ?? -1) > (max?.altitudeM ?? -1) ? f : max, null);
  $("highest").textContent = highest && highest.altitudeM != null ? fmt.alt(highest.altitudeM) : "–";

  drawMap(shown);
  drawTable(shown, grounded);
}

function showFlightsError(message) {
  for (const id of ["plane-count", "closest", "highest"]) $(id).textContent = "–";
  $("flight-rows").replaceChildren(el("tr", {}, el("td", { colSpan: 6, className: "muted", textContent: message })));
  drawMap([]);
}

// "B77L · HL8005", or the country when the source gives that instead
function aircraftText(f) {
  const parts = [f.aircraftType, f.registration].filter(Boolean);
  return parts.length ? parts.join(" · ") : (f.country || "–");
}

function drawTable(flights, grounded = 0) {
  if (flights.length === 0) {
    const text = grounded > 0
      ? `No planes in the air right now. ${grounded} on the ground — tick the box above to see them.`
      : "No planes near this place right now. 🌙";
    $("flight-rows").replaceChildren(el("tr", {}, el("td", { colSpan: 6, className: "muted", textContent: text })));
    return;
  }

  const rows = flights.map(f => {
    const climb = f.onGround ? el("span", { className: "muted", textContent: "on ground" })
      : f.verticalRate > 1 ? el("span", { className: "climb", textContent: "▲ climbing" })
      : f.verticalRate < -1 ? el("span", { className: "descend", textContent: "▼ descending" })
      : el("span", { className: "muted", textContent: "level" });

    const heading = el("span", { className: "heading-arrow", textContent: "↑" });
    if (f.heading != null) heading.style.transform = `rotate(${f.heading}deg)`;

    const row = el("tr", {},
      el("td", {}, el("span", { className: "callsign", textContent: f.callsign }), el("span", { className: "icao", textContent: f.icao24 })),
      el("td", { textContent: aircraftText(f) }),
      el("td", { className: "num", textContent: f.onGround ? "–" : fmt.alt(f.altitudeM) }),
      el("td", { className: "num", textContent: fmt.speed(f.speedKmh) }),
      el("td", {}, f.heading != null ? heading : "", f.heading != null ? ` ${compass(f.heading)} · ` : "", climb),
      el("td", { className: "num", textContent: fmt.dist(f.distanceKm) }),
    );
    row.dataset.icao = f.icao24;
    row.classList.toggle("selected", f.icao24 === selectedIcao);
    row.addEventListener("click", () => selectPlane(f.icao24, true));
    return row;
  });
  $("flight-rows").replaceChildren(...rows);
}

// ---------- Map ----------
let map = null, homeMarker = null, areaCircle = null;
const planeLayer = L.layerGroup();
const planeMarkers = new Map();   // icao24 -> marker

// A simple plane shape pointing up (north); we rotate it to the plane's heading
const PLANE_SVG = `<svg viewBox="0 0 24 24" aria-hidden="true"><path fill="#38bdf8" stroke="#0b1222" stroke-width="0.8"
  d="M12 2c.8 0 1.3.9 1.3 2v5.2l7.7 4.4v2l-7.7-2.3v4.6l2.2 1.6v1.6L12 20.2l-3.5.9v-1.6l2.2-1.6v-4.6L3 15.6v-2l7.7-4.4V4c0-1.1.5-2 1.3-2z"/></svg>`;

function ensureMap() {
  if (map) return;
  map = L.map("map", { worldCopyJump: true });
  // Free OpenStreetMap tiles; style.css darkens them to match the page ("night mode")
  L.tileLayer("https://tile.openstreetmap.org/{z}/{x}/{y}.png", {
    maxZoom: 18,
    attribution: '© <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors',
  }).addTo(map);
  planeLayer.addTo(map);
}

function drawMap(flights) {
  ensureMap();

  // The chosen place and the ~50 km area we watch
  const center = [place.lat, place.lon];
  if (!homeMarker) {
    homeMarker = L.marker(center, { icon: L.divIcon({ className: "home-icon", html: "📍", iconSize: [24, 24], iconAnchor: [12, 22] }), zIndexOffset: -100 }).addTo(map);
    areaCircle = L.circle(center, { radius: 50000, color: "#38bdf8", weight: 1, fillOpacity: 0.04, dashArray: "4 6" }).addTo(map);
    map.setView(center, 9);
  } else if (!homeMarker.getLatLng().equals(center)) {
    homeMarker.setLatLng(center);
    areaCircle.setLatLng(center);
    map.setView(center, 9);
  }
  homeMarker.bindPopup(place.name);

  // Redraw the planes
  planeLayer.clearLayers();
  planeMarkers.clear();
  for (const f of flights) {
    const icon = L.divIcon({
      className: "plane-icon" + (f.onGround ? " ground" : "") + (f.icao24 === selectedIcao ? " selected" : ""),
      html: `<div style="transform: rotate(${f.heading ?? 0}deg)">${PLANE_SVG}</div>`,
      iconSize: [30, 30], iconAnchor: [15, 15],
    });

    const popup = el("div", {},
      el("strong", { textContent: f.callsign }), ` (${f.icao24})`, el("br"),
      aircraftText(f), el("br"),
      f.onGround ? "On the ground" : `${fmt.alt(f.altitudeM)} · ${fmt.speed(f.speedKmh)}`, el("br"),
      `${fmt.dist(f.distanceKm)} away`);

    const marker = L.marker([f.lat, f.lon], { icon, title: f.callsign }).bindPopup(popup);
    marker.on("click", () => selectPlane(f.icao24, false));
    marker.addTo(planeLayer);
    planeMarkers.set(f.icao24, marker);
  }

  // The map may have been sized while hidden; let Leaflet re-measure
  setTimeout(() => map.invalidateSize(), 50);
}

function selectPlane(icao, fromTable) {
  selectedIcao = icao;
  document.querySelectorAll("#flight-rows tr").forEach(r => r.classList.toggle("selected", r.dataset.icao === icao));

  const marker = planeMarkers.get(icao);
  if (marker && fromTable) {
    map.setView(marker.getLatLng(), Math.max(map.getZoom(), 10));
    marker.openPopup();
    $("map").scrollIntoView({ behavior: "smooth", block: "center" });
  }
}

// ============================================================
//  Status line, banner and auto-refresh
// ============================================================
function updateStatus() {
  if (!lastRefresh) return;
  const left = Math.max(0, REFRESH_SECONDS - Math.round((Date.now() - lastRefresh) / 1000));
  const when = lastFlights?.fetchedAtUtc ? new Date(lastFlights.fetchedAtUtc).toLocaleTimeString() : "–";
  const sources = [lastWeather?.source && `weather: ${lastWeather.source}`, lastFlights?.source && `planes: ${lastFlights.source}`]
    .filter(Boolean).join(", ");
  $("status").textContent = document.hidden
    ? "Paused while this tab is hidden."
    : `Planes as of ${when} · next update in ${left} s` + (sources ? ` · ${sources}` : "");
}

function showBanner() {
  const notes = [];
  if (!navigator.onLine) notes.push("You are offline. Showing the last data we loaded.");
  if (lastFlights?.stale && lastFlights.notice) notes.push(lastFlights.notice);
  if (lastWeather?.stale) notes.push("The weather service is busy, so the weather shown may be a little old.");
  $("banner").textContent = notes.join(" ");
  $("banner").hidden = notes.length === 0;
}

// Every second: update the countdown, and refresh when it reaches zero.
// When the tab is hidden we stop refreshing (saves the free services' daily limits).
setInterval(() => {
  if (document.hidden) return;
  if (Date.now() - lastRefresh >= REFRESH_SECONDS * 1000) refresh();
  else updateStatus();
}, 1000);

document.addEventListener("visibilitychange", updateStatus);
window.addEventListener("online", refresh);
window.addEventListener("offline", showBanner);

// ============================================================
//  Buttons: my location, units
// ============================================================
$("locate-btn").addEventListener("click", () => {
  const button = $("locate-btn");
  if (!navigator.geolocation) { alert("Your browser can't share its location. Please search for a city instead."); return; }

  button.disabled = true;
  button.textContent = "📍 Finding you…";
  navigator.geolocation.getCurrentPosition(
    (pos) => {
      button.disabled = false;
      button.textContent = "📍 Use my location";
      setPlace({ name: "My location", lat: pos.coords.latitude, lon: pos.coords.longitude });
    },
    () => {
      button.disabled = false;
      button.textContent = "📍 Use my location";
      alert("We couldn't get your location (permission was denied or it timed out). Please search for a city instead.");
    },
    { timeout: 10000, maximumAge: 600000 });
});

$("ground-check").checked = showGround;
$("ground-check").addEventListener("change", (e) => {
  showGround = e.target.checked;
  localStorage.setItem("showGround", showGround ? "yes" : "no");
  if (lastFlights) showFlights();
});

function showUnitsButton() { $("units-btn").textContent = imperial ? "°F · mph" : "°C · km/h"; }
$("units-btn").addEventListener("click", () => {
  imperial = !imperial;
  localStorage.setItem("units", imperial ? "imperial" : "metric");
  showUnitsButton();
  if (lastWeather) showWeather();
  if (lastFlights) showFlights();
});

// ============================================================
//  City search with suggestions
// ============================================================
(function setupSearch() {
  const input = $("place-input");
  const list = $("place-list");
  let items = [], active = -1, timer = null, request = null;

  const close = () => {
    list.hidden = true;
    input.setAttribute("aria-expanded", "false");
    input.removeAttribute("aria-activedescendant");
    active = -1;
  };

  const choose = (i) => {
    const p = items[i];
    if (!p) return;
    input.value = "";
    input.blur();
    close();
    setPlace({ name: p.label, lat: p.lat, lon: p.lon });
  };

  const highlight = (i) => {
    const lis = list.querySelectorAll("li[role=option]");
    if (!lis.length) return;
    active = (i + lis.length) % lis.length;
    lis.forEach((li, n) => li.classList.toggle("active", n === active));
    lis[active].scrollIntoView({ block: "nearest" });
    input.setAttribute("aria-activedescendant", lis[active].id);
  };

  const show = (places) => {
    items = places;
    active = -1;
    if (places.length === 0) {
      list.replaceChildren(el("li", { className: "empty", textContent: "No matching city found." }));
    } else {
      list.replaceChildren(...places.map((p, i) => {
        const where = [p.region, p.country].filter(x => x && x !== p.name).join(", ");
        const li = el("li", { id: `place-${i}` },
          el("span", { className: "flag", textContent: flag(p.countryCode) }),
          el("span", {}, el("div", { className: "city", textContent: p.name }), el("div", { className: "where", textContent: where })));
        li.setAttribute("role", "option");
        li.addEventListener("mousedown", (e) => { e.preventDefault(); choose(i); });
        return li;
      }));
    }
    list.hidden = false;
    input.setAttribute("aria-expanded", "true");
  };

  input.addEventListener("input", () => {
    clearTimeout(timer);
    const text = input.value.trim();
    if (text.length < 2) { close(); return; }

    timer = setTimeout(async () => {
      if (request) request.abort();
      request = new AbortController();
      try {
        const response = await fetch("/api/places?q=" + encodeURIComponent(text), { signal: request.signal });
        const places = await response.json();
        if (document.activeElement === input) show(places);
      } catch { /* cancelled or offline */ }
    }, 250);
  });

  input.addEventListener("keydown", (e) => {
    if (list.hidden) return;
    if (e.key === "ArrowDown") { e.preventDefault(); highlight(active + 1); }
    else if (e.key === "ArrowUp") { e.preventDefault(); highlight(active - 1); }
    else if (e.key === "Enter") { e.preventDefault(); choose(active >= 0 ? active : 0); }
    else if (e.key === "Escape") close();
  });

  input.addEventListener("blur", close);
})();

// ============================================================
//  Start
// ============================================================
showUnitsButton();
setPlace(place);
