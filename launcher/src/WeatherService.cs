// CleanFrame-style weather for Quiet Home, via the free Open-Meteo API.
//
// Location is read from a local "weather-config.json" next to the launcher
// resources ({ "latitude": <-90..90>, "longitude": <-180..180> }). If the file
// is missing or an empty object, weather stays disabled and NO network request
// is ever made. This mirrors the CleanFrame web launcher's weather.js.
//
// Privacy / platform notes:
//  * Coordinates are supplied by the owner in a local file; there is no IP
//    geolocation and no account involved. weather-config.json is gitignored.
//  * The request carries no identifying headers; the default .NET User-Agent is
//    generic and no referrer/credentials are sent.
//  * The host container must grant http://tizen.org/privilege/internet. Without
//    it HttpClient throws and weather simply stays hidden (never breaks Home).
//  * Excluded entirely from the UNPRIVILEGED_LITE build (no network there).
#if !UNPRIVILEGED_LITE
using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

sealed class WeatherService
{
 public sealed class Period
 {
  public string Time;        // e.g. "9 AM", local to the forecast location
  public int Temperature;    // whole degrees C
  public string Icon;        // weather-icon symbol (day/night resolved)
  public double RainMm;      // total over the 6h slice
  public bool Wet;           // any rain/drizzle/shower code in the slice
 }

 public sealed class Snapshot
 {
  public int Temperature;    // current, whole degrees C
  public string Icon;        // current icon symbol (day/night resolved)
  public string Forecast;    // e.g. "Overcast · H 7°  L 2°"
  public long ExpiresMs;     // unix ms after which this snapshot is stale
  public Period[] Periods;   // up to 4 six-hour slices (may be empty)
 }

 // WMO weather-interpretation codes -> (description, base icon symbol).
 static readonly System.Collections.Generic.Dictionary<int,(string Desc,string Icon)> Conditions =
  new System.Collections.Generic.Dictionary<int,(string,string)>
 {
  {0,("Clear","sun")},{1,("Mostly clear","sun")},{2,("Partly cloudy","partly")},
  {3,("Overcast","cloud")},{45,("Fog","fog")},{48,("Freezing fog","fog")},
  {51,("Light drizzle","drizzle")},{53,("Drizzle","drizzle")},{55,("Heavy drizzle","drizzle")},
  {56,("Freezing drizzle","drizzle")},{57,("Freezing drizzle","drizzle")},
  {61,("Light rain","rain")},{63,("Rain","rain")},{65,("Heavy rain","rain")},
  {66,("Freezing rain","rain")},{67,("Freezing rain","rain")},
  {71,("Light snow","snow")},{73,("Snow","snow")},{75,("Heavy snow","snow")},
  {77,("Snow grains","snow")},{80,("Rain showers","showers")},{81,("Rain showers","showers")},
  {82,("Heavy rain showers","showers")},{85,("Snow showers","snow")},{86,("Heavy snow showers","snow")},
  {95,("Thunderstorm","storm")},{96,("Thunderstorm with hail","storm")},
  {97,("Heavy thunderstorm","storm")},{99,("Thunderstorm with hail","storm")}
 };

 const long RefreshDelayMs = 10 * 60 * 1000;
 const long MaxAgeMs       = 30 * 60 * 1000;

 static readonly HttpClient Http = BuildClient();
 static HttpClient BuildClient(){ var h=new HttpClient(); h.Timeout=TimeSpan.FromSeconds(8); return h; }

 readonly object gate = new object();
 Snapshot latest;              // guarded by gate
 int version;                  // guarded by gate; bumped on every change
 double lat, lon;
 bool enabled;
 long lastAttemptMs;
 CancellationTokenSource cts;

 public bool Enabled { get { return enabled; } }

 // Latest non-expired snapshot, or null. Safe to call from the UI thread.
 public Snapshot Current { get { lock(gate){ return (latest!=null && NowMs()<latest.ExpiresMs) ? latest : null; } } }
 public int Version { get { lock(gate){ return version; } } }

 static long NowMs(){ return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
 static string Inv(double v){ return v.ToString("0.####", CultureInfo.InvariantCulture); }

 // Load coordinates; never throws.
 public void Configure(string root)
 {
  enabled=false;
  try{
   string path = Path.Combine(root, "weather-config.json");
   if(!File.Exists(path)) return;
   string txt = File.ReadAllText(path);
   if(txt.Length>4096) return;
   using(var doc = JsonDocument.Parse(txt)){
    var r = doc.RootElement;
    if(r.ValueKind!=JsonValueKind.Object) return;
    if(!r.TryGetProperty("latitude",out var la) || !r.TryGetProperty("longitude",out var lo)) return;
    if(la.ValueKind!=JsonValueKind.Number || lo.ValueKind!=JsonValueKind.Number) return;
    double a=la.GetDouble(), o=lo.GetDouble();
    if(double.IsNaN(a)||double.IsNaN(o)||a< -90||a>90||o< -180||o>180) return;
    lat=a; lon=o; enabled=true;
   }
  }catch{ enabled=false; }
 }

 // Idempotent: cancels any prior loop and starts a fresh one. The refresh
 // throttle (lastAttemptMs) keeps repeated Start() calls from refetching.
 public void Start()
 {
  if(!enabled) return;
  Stop();
  cts=new CancellationTokenSource();
  var token=cts.Token;
  Task.Run(()=>Loop(token));
 }

 public void Stop()
 {
  try{ cts?.Cancel(); }catch{}
  cts=null;
 }

 async Task Loop(CancellationToken token)
 {
  while(!token.IsCancellationRequested){
   bool due;
   lock(gate){ due = latest==null || (NowMs()-lastAttemptMs)>=RefreshDelayMs; }
   if(due){
    lock(gate){ lastAttemptMs=NowMs(); }
    try{ await RefreshOnce(token); }
    catch(Exception ex){ DebugLog.Warn("Weather","refresh failed",ex); /* keep last snapshot until it expires */ }
   }
   try{ await Task.Delay(TimeSpan.FromSeconds(60), token); }
   catch{ break; }
  }
 }

 async Task RefreshOnce(CancellationToken token)
 {
  string url = "https://api.open-meteo.com/v1/forecast?latitude="+Inv(lat)+"&longitude="+Inv(lon)
   +"&current=temperature_2m,weather_code,is_day"
   +"&daily=temperature_2m_max,temperature_2m_min,weather_code"
   +"&hourly=temperature_2m,weather_code,is_day,rain,showers"
   +"&temperature_unit=celsius&timezone=auto&forecast_days=1&forecast_hours=25&timeformat=unixtime";
  string json = await Http.GetStringAsync(url, token);
  var snap = Parse(json, NowMs());
  if(snap!=null){ lock(gate){ latest=snap; version++; } }
 }

 static bool TryCode(int code, out string icon, out string desc)
 {
  icon=null; desc=null;
  if(!Conditions.TryGetValue(code, out var c)) return false;
  icon=c.Icon; desc=c.Desc; return true;
 }

 static string Resolve(string icon, bool day)
 {
  if(day) return icon;
  if(icon=="sun") return "moon";
  if(icon=="partly") return "nightPartly";
  return icon;
 }

 static Snapshot Parse(string json, long nowMs)
 {
  try{
   using(var doc=JsonDocument.Parse(json)){
    var root=doc.RootElement;
    var cur=root.GetProperty("current");
    var daily=root.GetProperty("daily");
    long offset = root.GetProperty("utc_offset_seconds").GetInt64();

    double temp = cur.GetProperty("temperature_2m").GetDouble();
    int code = cur.GetProperty("weather_code").GetInt32();
    int isDay = cur.GetProperty("is_day").GetInt32();
    long obsSec = cur.GetProperty("time").GetInt64();
    if(temp< -100||temp>70) return null;
    if(!TryCode(code, out var curIcon, out var _)) return null;

    double high = daily.GetProperty("temperature_2m_max")[0].GetDouble();
    double low  = daily.GetProperty("temperature_2m_min")[0].GetDouble();
    int dailyCode = daily.GetProperty("weather_code")[0].GetInt32();
    if(high< -100||high>70||low< -100||low>70||low>high) return null;
    if(!TryCode(dailyCode, out var _, out var dailyDesc)) return null;

    long obsMs = obsSec*1000;
    if(nowMs-obsMs >= MaxAgeMs) return null;                 // too old
    if(obsMs-nowMs > 15*60*1000) return null;                // implausibly future

    // Expire at the earlier of (observation + maxAge) and the end of the local day.
    long day = (long)Math.Floor((nowMs/1000.0 + offset)/86400.0);
    long endOfDayMs = ((day+1)*86400 - offset)*1000;
    long expires = Math.Min(Math.Min(nowMs,obsMs)+MaxAgeMs, endOfDayMs);

    var snap=new Snapshot{
     Temperature=(int)Math.Round(temp),
     Icon=Resolve(curIcon, isDay!=0),
     Forecast=dailyDesc+" · H "+(int)Math.Round(high)+"°  L "+(int)Math.Round(low)+"°",
     ExpiresMs=expires,
     Periods=ParsePeriods(root, offset)
    };
    return snap;
   }
  }catch{ return null; }
 }

 static WeatherService.Period[] ParsePeriods(JsonElement root, long offset)
 {
  try{
   if(!root.TryGetProperty("hourly", out var h)) return new Period[0];
   var time=h.GetProperty("time");
   var t2m=h.GetProperty("temperature_2m");
   var wc=h.GetProperty("weather_code");
   var day=h.GetProperty("is_day");
   var rain=h.GetProperty("rain");
   var showers=h.GetProperty("showers");
   if(time.GetArrayLength()<25 || t2m.GetArrayLength()<25 || wc.GetArrayLength()<25 ||
      day.GetArrayLength()<25 || rain.GetArrayLength()<25 || showers.GetArrayLength()<25)
    return new Period[0];

   var list=new System.Collections.Generic.List<Period>();
   for(int start=0; start<24; start+=6){
    double temp=t2m[start].GetDouble();
    int code=wc[start].GetInt32();
    int isDay=day[start].GetInt32();
    if(temp< -100||temp>70) return new Period[0];
    if(!TryCode(code, out var icon, out var _)) return new Period[0];

    double total=0; bool wet=false;
    for(int i=start; i<start+6; i++){
     // Open-Meteo reports accumulation for the hour ENDING at each timestamp.
     double rr=rain[i+1].GetDouble(), sh=showers[i+1].GetDouble();
     int cc=wc[i].GetInt32();
     if(rr<0||rr>2000||sh<0||sh>2000) return new Period[0];
     total+=rr+sh;
     if((cc>=51&&cc<=67)||(cc>=80&&cc<=82)) wet=true;
    }

    long localSec=time[start].GetInt64()+offset;
    int hour24=(int)(((localSec/3600)%24+24)%24);
    int h12=hour24%12; if(h12==0) h12=12;
    string label=h12+(hour24<12?" AM":" PM");

    list.Add(new Period{ Time=label, Temperature=(int)Math.Round(temp),
     Icon=Resolve(icon, isDay!=0), RainMm=total, Wet=wet });
   }
   return list.ToArray();
  }catch{ return new Period[0]; }
 }
}
#endif
