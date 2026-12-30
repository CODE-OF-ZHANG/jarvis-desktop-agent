using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public sealed class WeatherLiveInfo
    {
        public string Weather { get; set; }
        public string Temperature { get; set; }
        public string WindDirection { get; set; }
        public string WindPower { get; set; }
        public string Humidity { get; set; }
        public string ReportTime { get; set; }

        public WeatherLiveInfo()
        {
            Weather = "";
            Temperature = "";
            WindDirection = "";
            WindPower = "";
            Humidity = "";
            ReportTime = "";
        }
    }

    public sealed class WeatherDayForecast
    {
        public string Date { get; set; }
        public string Week { get; set; }
        public string DayWeather { get; set; }
        public string NightWeather { get; set; }
        public string DayTemp { get; set; }
        public string NightTemp { get; set; }
        public string DayWind { get; set; }
        public string NightWind { get; set; }

        public WeatherDayForecast()
        {
            Date = "";
            Week = "";
            DayWeather = "";
            NightWeather = "";
            DayTemp = "";
            NightTemp = "";
            DayWind = "";
            NightWind = "";
        }
    }

    public sealed class WeatherCacheDocument
    {
        public int Version { get; set; }
        public string Source { get; set; }
        public string City { get; set; }
        public string Adcode { get; set; }
        public string UpdatedAtUtc { get; set; }
        public string UpdatedAtLocal { get; set; }
        public string RawText { get; set; }
        public WeatherLiveInfo Live { get; set; }
        public List<WeatherDayForecast> Forecasts { get; set; }

        public WeatherCacheDocument()
        {
            Version = 1;
            Source = "amap_rest";
            City = "";
            Adcode = "";
            UpdatedAtUtc = "";
            UpdatedAtLocal = "";
            RawText = "";
            Live = new WeatherLiveInfo();
            Forecasts = new List<WeatherDayForecast>();
        }
    }

    public sealed class WeatherQueryResult
    {
        public bool Success { get; set; }
        public string City { get; set; }
        public bool IsDefaultCity { get; set; }
        public bool FromCache { get; set; }
        public bool IsStale { get; set; }
        public bool OfflineFallback { get; set; }
        public string Source { get; set; }
        public string UpdatedAtLocal { get; set; }
        public WeatherLiveInfo Live { get; set; }
        public List<WeatherDayForecast> Forecasts { get; set; }
        public string RawText { get; set; }
        public string ErrorMessage { get; set; }
        public string SpokenSummary { get; set; }

        public WeatherQueryResult()
        {
            City = "";
            Source = "";
            UpdatedAtLocal = "";
            Live = new WeatherLiveInfo();
            Forecasts = new List<WeatherDayForecast>();
            RawText = "";
            ErrorMessage = "";
            SpokenSummary = "";
        }
    }

    public interface IWeatherHttpTransport
    {
        string Get(string url, int timeoutMs);
        string PostJson(string url, string jsonBody, Dictionary<string, string> headers, int timeoutMs);
    }

    public sealed class HttpWeatherTransport : IWeatherHttpTransport
    {
        static HttpWeatherTransport()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch
            {
            }
        }

        public string Get(string url, int timeoutMs)
        {
            using (HttpClient client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
                HttpResponseMessage resp = client.GetAsync(url).GetAwaiter().GetResult();
                string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!resp.IsSuccessStatusCode)
                    throw new InvalidOperationException("HTTP " + (int)resp.StatusCode + ": " + Truncate(body, 200));
                return body;
            }
        }

        public string PostJson(string url, string jsonBody, Dictionary<string, string> headers, int timeoutMs)
        {
            using (HttpClient client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
                if (headers != null)
                {
                    foreach (KeyValuePair<string, string> kv in headers)
                    {
                        client.DefaultRequestHeaders.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }
                using (StringContent content = new StringContent(jsonBody ?? "{}", Encoding.UTF8, "application/json"))
                {
                    HttpResponseMessage resp = client.PostAsync(url, content).GetAwaiter().GetResult();
                    string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException("HTTP " + (int)resp.StatusCode + ": " + Truncate(body, 200));
                    return body;
                }
            }
        }

        private static string Truncate(string s, int max)
        {
            if (String.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
            return s.Substring(0, max) + "...";
        }
    }

    /// <summary>
    /// 高德地图 MCP (maps_weather) + 高德 Web 天气 API 适配器：
    /// - 默认城市定时刷新并原子写入助手数据目录下的 weather_cache.json
    /// - 临时查询外地城市仅驻留内存，绝不覆盖默认城市或共享缓存
    /// - 断网时回退共享缓存并明确说明缓存更新时间
    /// </summary>
    public sealed class WeatherMcpClient
    {
        private sealed class TempEntry
        {
            public WeatherCacheDocument Doc;
            public DateTime FetchedUtc;
        }

        private readonly string cacheFilePath;
        private readonly IWeatherHttpTransport transport;
        private readonly Func<DateTime> utcNowProvider;
        private readonly JavaScriptSerializer serializer;
        private readonly object gate = new object();
        private readonly Dictionary<string, TempEntry> tempCityCache =
            new Dictionary<string, TempEntry>(StringComparer.OrdinalIgnoreCase);

        public string CacheFilePath { get { return cacheFilePath; } }

        public WeatherMcpClient(string cacheFilePath, IWeatherHttpTransport transport)
            : this(cacheFilePath, transport, null)
        {
        }

        public WeatherMcpClient(string cacheFilePath, IWeatherHttpTransport transport, Func<DateTime> utcNowProvider)
        {
            this.cacheFilePath = String.IsNullOrWhiteSpace(cacheFilePath)
                ? new SettingsStore(null).WeatherCachePath
                : cacheFilePath;
            this.transport = transport ?? new HttpWeatherTransport();
            this.utcNowProvider = utcNowProvider != null ? utcNowProvider : delegate { return DateTime.UtcNow; };
            this.serializer = new JavaScriptSerializer();
            this.serializer.MaxJsonLength = 8 * 1024 * 1024;
        }

        public WeatherCacheDocument LoadSharedCache()
        {
            if (String.IsNullOrWhiteSpace(cacheFilePath) || !File.Exists(cacheFilePath))
                return null;
            try
            {
                string raw = File.ReadAllText(cacheFilePath, Encoding.UTF8);
                if (String.IsNullOrWhiteSpace(raw)) return null;
                WeatherCacheDocument doc = serializer.Deserialize<WeatherCacheDocument>(raw);
                if (doc == null || String.IsNullOrWhiteSpace(doc.City)) return null;
                if (doc.Live == null) doc.Live = new WeatherLiveInfo();
                if (doc.Forecasts == null) doc.Forecasts = new List<WeatherDayForecast>();
                return doc;
            }
            catch
            {
                return null;
            }
        }

        public void SaveSharedCache(WeatherCacheDocument doc)
        {
            if (doc == null) return;
            string json = SettingsStore.FormatJson(serializer.Serialize(doc));
            SettingsStore.WriteAllTextAtomic(cacheFilePath, json);
        }

        public bool RefreshDefaultCityIfDue(AssistantSettings settings, string amapApiKey)
        {
            if (settings == null) return false;
            if (String.IsNullOrWhiteSpace(settings.AmapMcpUrl) && String.IsNullOrWhiteSpace(amapApiKey))
                return false;

            string defaultCity = String.IsNullOrWhiteSpace(settings.DefaultCity) ? "杭州" : settings.DefaultCity.Trim();
            WeatherCacheDocument cached = LoadSharedCache();
            if (cached != null && NormalizeCity(cached.City) == NormalizeCity(defaultCity) &&
                IsCacheFresh(cached, settings.WeatherRefreshMinutes))
            {
                return false;
            }

            WeatherQueryResult res = QueryWeather(settings, amapApiKey, defaultCity, "today", true, false);
            return res.Success && !res.FromCache;
        }

        public WeatherQueryResult QueryWeather(
            AssistantSettings settings,
            string amapApiKey,
            string requestedCity,
            string dayHint,
            bool forceRefresh,
            bool offlineOnly)
        {
            AssistantSettings cfg = settings ?? new AssistantSettings();
            string defaultCity = String.IsNullOrWhiteSpace(cfg.DefaultCity) ? "杭州" : cfg.DefaultCity.Trim();
            bool isDefault = String.IsNullOrWhiteSpace(requestedCity) ||
                NormalizeCity(requestedCity) == NormalizeCity(defaultCity);
            string targetCity = isDefault ? defaultCity : requestedCity.Trim();
            string normalizedDay = String.IsNullOrWhiteSpace(dayHint) ? "today" : dayHint.Trim().ToLowerInvariant();

            if (isDefault)
            {
                return QueryDefaultCity(cfg, amapApiKey, defaultCity, normalizedDay, forceRefresh, offlineOnly);
            }
            return QueryTemporaryCity(cfg, amapApiKey, targetCity, normalizedDay, forceRefresh, offlineOnly);
        }

        private WeatherQueryResult QueryDefaultCity(
            AssistantSettings cfg,
            string amapApiKey,
            string defaultCity,
            string dayHint,
            bool forceRefresh,
            bool offlineOnly)
        {
            WeatherCacheDocument cached = LoadSharedCache();
            bool cacheMatches = cached != null && NormalizeCity(cached.City) == NormalizeCity(defaultCity);
            bool cacheFresh = cacheMatches && IsCacheFresh(cached, cfg.WeatherRefreshMinutes);

            if (!forceRefresh && cacheMatches && (cacheFresh || offlineOnly))
            {
                WeatherQueryResult hit = BuildResultFromDoc(cached, true, true, !cacheFresh, offlineOnly);
                hit.SpokenSummary = FormatSpokenSummary(hit, dayHint);
                return hit;
            }

            if (offlineOnly)
            {
                if (cacheMatches)
                {
                    WeatherQueryResult stale = BuildResultFromDoc(cached, true, true, true, true);
                    stale.SpokenSummary = FormatSpokenSummary(stale, dayHint);
                    return stale;
                }
                return new WeatherQueryResult
                {
                    Success = false,
                    City = defaultCity,
                    IsDefaultCity = true,
                    OfflineFallback = true,
                    ErrorMessage = "当前断网且本地没有" + defaultCity + "的天气缓存。",
                    SpokenSummary = "当前处于离线状态，本地还没有" + defaultCity + "的天气缓存。"
                };
            }

            string fetchError;
            WeatherCacheDocument fresh = TryFetchCityWeather(cfg, amapApiKey, defaultCity, out fetchError);
            if (fresh != null)
            {
                try { SaveSharedCache(fresh); } catch { }
                WeatherQueryResult liveRes = BuildResultFromDoc(fresh, true, false, false, false);
                liveRes.SpokenSummary = FormatSpokenSummary(liveRes, dayHint);
                return liveRes;
            }

            if (cacheMatches)
            {
                WeatherQueryResult fallback = BuildResultFromDoc(cached, true, true, true, true);
                fallback.ErrorMessage = fetchError;
                fallback.SpokenSummary = FormatSpokenSummary(fallback, dayHint);
                return fallback;
            }

            string hint = (String.IsNullOrWhiteSpace(cfg.AmapMcpUrl) && String.IsNullOrWhiteSpace(amapApiKey))
                ? "尚未配置高德天气 Key，请先执行 `DesktopAssistant.exe set-key --amap-key` 或配置环境变量 AMAP_API_KEY。"
                : ("获取" + defaultCity + "天气失败：" + fetchError);

            return new WeatherQueryResult
            {
                Success = false,
                City = defaultCity,
                IsDefaultCity = true,
                ErrorMessage = hint,
                SpokenSummary = hint
            };
        }

        private WeatherQueryResult QueryTemporaryCity(
            AssistantSettings cfg,
            string amapApiKey,
            string targetCity,
            string dayHint,
            bool forceRefresh,
            bool offlineOnly)
        {
            string key = NormalizeCity(targetCity);
            TempEntry mem = null;
            lock (gate)
            {
                TempEntry found;
                if (tempCityCache.TryGetValue(key, out found)) mem = found;
            }

            bool memFresh = mem != null && (utcNowProvider() - mem.FetchedUtc).TotalMinutes < 10.0;
            if (!forceRefresh && mem != null && (memFresh || offlineOnly))
            {
                WeatherQueryResult hit = BuildResultFromDoc(mem.Doc, false, true, !memFresh, offlineOnly);
                hit.SpokenSummary = FormatSpokenSummary(hit, dayHint);
                return hit;
            }

            if (offlineOnly)
            {
                return new WeatherQueryResult
                {
                    Success = false,
                    City = targetCity,
                    IsDefaultCity = false,
                    OfflineFallback = true,
                    ErrorMessage = "当前断网，无法查询" + targetCity + "的实时天气。",
                    SpokenSummary = "当前网络不可用，没法临时查询" + targetCity + "的天气。"
                };
            }

            string fetchError;
            WeatherCacheDocument fresh = TryFetchCityWeather(cfg, amapApiKey, targetCity, out fetchError);
            if (fresh != null)
            {
                lock (gate)
                {
                    if (tempCityCache.Count > 24) tempCityCache.Clear();
                    tempCityCache[key] = new TempEntry { Doc = fresh, FetchedUtc = utcNowProvider() };
                }
                // 外地临时查询严禁写入共享 weather_cache.json
                WeatherQueryResult res = BuildResultFromDoc(fresh, false, false, false, false);
                res.SpokenSummary = FormatSpokenSummary(res, dayHint);
                return res;
            }

            if (mem != null)
            {
                WeatherQueryResult stale = BuildResultFromDoc(mem.Doc, false, true, true, true);
                stale.ErrorMessage = fetchError;
                stale.SpokenSummary = FormatSpokenSummary(stale, dayHint);
                return stale;
            }

            string msg = (String.IsNullOrWhiteSpace(cfg.AmapMcpUrl) && String.IsNullOrWhiteSpace(amapApiKey))
                ? "尚未配置高德天气 Key，暂时查不到" + targetCity + "的天气。"
                : ("查询" + targetCity + "天气失败：" + fetchError);

            return new WeatherQueryResult
            {
                Success = false,
                City = targetCity,
                IsDefaultCity = false,
                ErrorMessage = msg,
                SpokenSummary = msg
            };
        }

        private WeatherCacheDocument TryFetchCityWeather(
            AssistantSettings cfg,
            string amapApiKey,
            string city,
            out string error)
        {
            error = "";
            if (!String.IsNullOrWhiteSpace(cfg.AmapMcpUrl))
            {
                try
                {
                    WeatherCacheDocument mcpDoc = FetchViaAmapMcp(cfg.AmapMcpUrl, amapApiKey, city);
                    if (mcpDoc != null) return mcpDoc;
                }
                catch (Exception ex)
                {
                    error = "MCP: " + ex.Message;
                }
            }

            if (!String.IsNullOrWhiteSpace(amapApiKey))
            {
                try
                {
                    return FetchViaAmapRest(amapApiKey.Trim(), city);
                }
                catch (Exception ex)
                {
                    error = String.IsNullOrEmpty(error) ? ex.Message : (error + "；REST: " + ex.Message);
                }
            }
            else if (String.IsNullOrEmpty(error))
            {
                error = "未配置高德 MCP URL 或高德 API Key";
            }

            return null;
        }

        private WeatherCacheDocument FetchViaAmapMcp(string mcpUrl, string amapApiKey, string city)
        {
            Dictionary<string, object> rpc = new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", 1 },
                { "method", "tools/call" },
                {
                    "params",
                    new Dictionary<string, object>
                    {
                        { "name", "maps_weather" },
                        { "arguments", new Dictionary<string, object> { { "city", city } } }
                    }
                }
            };
            Dictionary<string, string> headers = new Dictionary<string, string>();
            if (!String.IsNullOrWhiteSpace(amapApiKey))
                headers["Authorization"] = "Bearer " + amapApiKey.Trim();

            string body = transport.PostJson(mcpUrl, serializer.Serialize(rpc), headers, 10000);
            return ParseMcpWeatherResponse(body, city, utcNowProvider());
        }

        public WeatherCacheDocument ParseMcpWeatherResponse(string body, string fallbackCity, DateTime nowUtc)
        {
            if (String.IsNullOrWhiteSpace(body))
                throw new InvalidOperationException("高德 MCP 返回空响应");

            Dictionary<string, object> root = serializer.Deserialize<Dictionary<string, object>>(body);
            if (root == null) throw new InvalidOperationException("高德 MCP JSON 无效");

            object errObj;
            if (root.TryGetValue("error", out errObj) && errObj != null)
            {
                Dictionary<string, object> err = errObj as Dictionary<string, object>;
                string msg = err != null ? ReadStr(err, "message") : Convert.ToString(errObj);
                throw new InvalidOperationException("高德 MCP 错误：" + msg);
            }

            string innerText = "";
            object resObj;
            if (root.TryGetValue("result", out resObj))
            {
                Dictionary<string, object> res = resObj as Dictionary<string, object>;
                if (res != null)
                {
                    object contentObj;
                    if (res.TryGetValue("content", out contentObj) && contentObj != null)
                    {
                        IEnumerable items = contentObj as IEnumerable;
                        if (items != null)
                        {
                            foreach (object item in items)
                            {
                                Dictionary<string, object> block = item as Dictionary<string, object>;
                                if (block != null)
                                {
                                    string t = ReadStr(block, "text");
                                    if (!String.IsNullOrWhiteSpace(t))
                                    {
                                        innerText = t.Trim();
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            if (String.IsNullOrWhiteSpace(innerText))
                throw new InvalidOperationException("高德 MCP 响应缺少 content.text");

            WeatherCacheDocument doc = new WeatherCacheDocument
            {
                Version = 1,
                Source = "amap_mcp",
                City = fallbackCity,
                UpdatedAtUtc = nowUtc.ToString("o", CultureInfo.InvariantCulture),
                UpdatedAtLocal = nowUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                RawText = innerText
            };

            if (innerText.StartsWith("{", StringComparison.Ordinal))
            {
                try
                {
                    Dictionary<string, object> parsed = serializer.Deserialize<Dictionary<string, object>>(innerText);
                    if (parsed != null)
                    {
                        string parsedCity = ReadStr(parsed, "city");
                        if (!String.IsNullOrWhiteSpace(parsedCity)) doc.City = parsedCity;
                        PopulateFromAmapDict(doc, parsed);
                    }
                }
                catch
                {
                }
            }
            return doc;
        }

        private WeatherCacheDocument FetchViaAmapRest(string apiKey, string city)
        {
            string encCity = Uri.EscapeDataString(city);
            string baseUrl = String.Format(
                CultureInfo.InvariantCulture,
                "https://restapi.amap.com/v3/weather/weatherInfo?key={0}&city={1}&extensions=base&output=JSON",
                Uri.EscapeDataString(apiKey),
                encCity);
            string allUrl = String.Format(
                CultureInfo.InvariantCulture,
                "https://restapi.amap.com/v3/weather/weatherInfo?key={0}&city={1}&extensions=all&output=JSON",
                Uri.EscapeDataString(apiKey),
                encCity);

            string liveBody = transport.Get(baseUrl, 8000);
            string forecastBody = "";
            try { forecastBody = transport.Get(allUrl, 8000); } catch { }

            DateTime nowUtc = utcNowProvider();
            WeatherCacheDocument doc = new WeatherCacheDocument
            {
                Version = 1,
                Source = "amap_rest",
                City = city,
                UpdatedAtUtc = nowUtc.ToString("o", CultureInfo.InvariantCulture),
                UpdatedAtLocal = nowUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            };

            Dictionary<string, object> liveDict = serializer.Deserialize<Dictionary<string, object>>(liveBody);
            ValidateAmapStatus(liveDict);
            PopulateFromAmapDict(doc, liveDict);

            if (!String.IsNullOrWhiteSpace(forecastBody))
            {
                try
                {
                    Dictionary<string, object> allDict = serializer.Deserialize<Dictionary<string, object>>(forecastBody);
                    if (allDict != null && ReadStr(allDict, "status") == "1")
                        PopulateFromAmapDict(doc, allDict);
                }
                catch
                {
                }
            }

            if (String.IsNullOrWhiteSpace(doc.Live.Weather) && doc.Forecasts.Count == 0)
                throw new InvalidOperationException("高德天气未返回城市「" + city + "」的有效天气数据");

            return doc;
        }

        private static void ValidateAmapStatus(Dictionary<string, object> dict)
        {
            if (dict == null) throw new InvalidOperationException("高德天气返回空 JSON");
            string status = ReadStr(dict, "status");
            if (status != "1")
            {
                string info = ReadStr(dict, "info");
                string code = ReadStr(dict, "infocode");
                throw new InvalidOperationException("高德天气接口错误 [" + code + "] " + info);
            }
        }

        private static void PopulateFromAmapDict(WeatherCacheDocument doc, Dictionary<string, object> dict)
        {
            if (dict == null) return;

            object livesObj;
            if (dict.TryGetValue("lives", out livesObj))
            {
                Dictionary<string, object> firstLive = FirstDict(livesObj);
                if (firstLive != null)
                {
                    string c = ReadStr(firstLive, "city");
                    if (!String.IsNullOrWhiteSpace(c)) doc.City = c;
                    string ad = ReadStr(firstLive, "adcode");
                    if (!String.IsNullOrWhiteSpace(ad)) doc.Adcode = ad;
                    doc.Live.Weather = ReadStr(firstLive, "weather");
                    doc.Live.Temperature = ReadStr(firstLive, "temperature");
                    doc.Live.WindDirection = ReadStr(firstLive, "winddirection");
                    doc.Live.WindPower = ReadStr(firstLive, "windpower");
                    doc.Live.Humidity = ReadStr(firstLive, "humidity");
                    doc.Live.ReportTime = ReadStr(firstLive, "reporttime");
                }
            }

            object forecastsObj;
            if (dict.TryGetValue("forecasts", out forecastsObj))
            {
                Dictionary<string, object> firstFc = FirstDict(forecastsObj);
                if (firstFc != null)
                {
                    string c = ReadStr(firstFc, "city");
                    if (!String.IsNullOrWhiteSpace(c)) doc.City = c;
                    string ad = ReadStr(firstFc, "adcode");
                    if (!String.IsNullOrWhiteSpace(ad)) doc.Adcode = ad;
                    object castsObj;
                    if (firstFc.TryGetValue("casts", out castsObj))
                    {
                        PopulateCasts(doc, castsObj);
                    }
                }
            }
            else
            {
                object directCasts;
                if (dict.TryGetValue("casts", out directCasts))
                {
                    PopulateCasts(doc, directCasts);
                }
            }
        }

        private static void PopulateCasts(WeatherCacheDocument doc, object castsObj)
        {
            IEnumerable items = castsObj as IEnumerable;
            if (items == null) return;
            List<WeatherDayForecast> list = new List<WeatherDayForecast>();
            foreach (object raw in items)
            {
                Dictionary<string, object> row = raw as Dictionary<string, object>;
                if (row == null) continue;
                WeatherDayForecast f = new WeatherDayForecast
                {
                    Date = ReadStr(row, "date"),
                    Week = ReadStr(row, "week"),
                    DayWeather = ReadStr(row, "dayweather"),
                    NightWeather = ReadStr(row, "nightweather"),
                    DayTemp = ReadStr(row, "daytemp"),
                    NightTemp = ReadStr(row, "nighttemp"),
                    DayWind = ReadStr(row, "daywind"),
                    NightWind = ReadStr(row, "nightwind")
                };
                if (!String.IsNullOrWhiteSpace(f.Date) || !String.IsNullOrWhiteSpace(f.DayWeather))
                    list.Add(f);
            }
            if (list.Count > 0) doc.Forecasts = list;
        }

        private bool IsCacheFresh(WeatherCacheDocument doc, int refreshMinutes)
        {
            if (doc == null || String.IsNullOrWhiteSpace(doc.UpdatedAtUtc)) return false;
            DateTime updatedUtc;
            if (!DateTime.TryParse(doc.UpdatedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out updatedUtc))
                return false;
            return (utcNowProvider() - updatedUtc.ToUniversalTime()).TotalMinutes < Math.Max(5, refreshMinutes);
        }

        private static WeatherQueryResult BuildResultFromDoc(
            WeatherCacheDocument doc,
            bool isDefault,
            bool fromCache,
            bool isStale,
            bool offlineFallback)
        {
            return new WeatherQueryResult
            {
                Success = true,
                City = doc.City,
                IsDefaultCity = isDefault,
                FromCache = fromCache,
                IsStale = isStale,
                OfflineFallback = offlineFallback,
                Source = doc.Source,
                UpdatedAtLocal = doc.UpdatedAtLocal,
                Live = doc.Live ?? new WeatherLiveInfo(),
                Forecasts = doc.Forecasts != null ? new List<WeatherDayForecast>(doc.Forecasts) : new List<WeatherDayForecast>(),
                RawText = doc.RawText ?? ""
            };
        }

        public static string FormatSpokenSummary(WeatherQueryResult res, string dayHint)
        {
            if (res == null || !res.Success)
                return res != null && !String.IsNullOrWhiteSpace(res.ErrorMessage) ? res.ErrorMessage : "暂时没查到天气。";

            string prefix = "";
            if (res.OfflineFallback)
            {
                string ts = String.IsNullOrWhiteSpace(res.UpdatedAtLocal) ? "之前的" : res.UpdatedAtLocal;
                prefix = "当前网络不可用，按" + ts + "的缓存，";
            }

            string city = StripCitySuffix(res.City);
            string hint = (dayHint ?? "today").Trim().ToLowerInvariant();

            if ((hint == "tomorrow" || hint == "rain_tomorrow") && res.Forecasts.Count >= 2)
            {
                WeatherDayForecast f = res.Forecasts[1];
                string weatherDesc = f.DayWeather == f.NightWeather || String.IsNullOrEmpty(f.NightWeather)
                    ? f.DayWeather
                    : (f.DayWeather + "转" + f.NightWeather);
                bool willRain = (f.DayWeather ?? "").Contains("雨") || (f.NightWeather ?? "").Contains("雨");
                string rainNote = willRain ? "，出门记得带伞" : "，没有降雨预报";
                return String.Format("{0}明天{1}{2}，{3}到{4}度{5}。",
                    prefix, city, weatherDesc, f.NightTemp, f.DayTemp, rainNote);
            }

            if (hint == "day_after" && res.Forecasts.Count >= 3)
            {
                WeatherDayForecast f = res.Forecasts[2];
                return String.Format("{0}后天{1}{2}，{3}到{4}度。",
                    prefix, city, f.DayWeather, f.NightTemp, f.DayTemp);
            }

            if (hint == "forecast" && res.Forecasts.Count >= 2)
            {
                WeatherDayForecast today = res.Forecasts[0];
                WeatherDayForecast tmr = res.Forecasts[1];
                return String.Format("{0}{1}今天{2}{3}到{4}度，明天{5}{6}到{7}度。",
                    prefix, city, today.DayWeather, today.NightTemp, today.DayTemp, tmr.DayWeather, tmr.NightTemp, tmr.DayTemp);
            }

            if (res.Live != null && !String.IsNullOrWhiteSpace(res.Live.Weather))
            {
                StringBuilder sb = new StringBuilder();
                sb.Append(prefix).Append(city).Append("今天").Append(res.Live.Weather);
                if (!String.IsNullOrWhiteSpace(res.Live.Temperature))
                    sb.Append("，当前").Append(res.Live.Temperature).Append("度");
                if (res.Forecasts.Count >= 1 && !String.IsNullOrWhiteSpace(res.Forecasts[0].NightTemp) &&
                    !String.IsNullOrWhiteSpace(res.Forecasts[0].DayTemp))
                {
                    sb.Append("，全天").Append(res.Forecasts[0].NightTemp).Append("到").Append(res.Forecasts[0].DayTemp).Append("度");
                }
                if (!String.IsNullOrWhiteSpace(res.Live.WindDirection) && !String.IsNullOrWhiteSpace(res.Live.WindPower))
                {
                    sb.Append("，").Append(res.Live.WindDirection).Append("风").Append(res.Live.WindPower).Append("级");
                }
                sb.Append("。");
                return sb.ToString();
            }

            if (res.Forecasts.Count >= 1)
            {
                WeatherDayForecast f = res.Forecasts[0];
                return String.Format("{0}{1}今天{2}，{3}到{4}度。",
                    prefix, city, f.DayWeather, f.NightTemp, f.DayTemp);
            }

            if (!String.IsNullOrWhiteSpace(res.RawText))
            {
                string trimmed = res.RawText.Replace("\r", " ").Replace("\n", " ").Trim();
                if (trimmed.Length > 70) trimmed = trimmed.Substring(0, 70);
                return prefix + trimmed;
            }

            return prefix + city + "天气数据暂时为空。";
        }

        public static string NormalizeCity(string city)
        {
            if (String.IsNullOrWhiteSpace(city)) return "";
            string c = city.Trim();
            if (c.EndsWith("市", StringComparison.Ordinal) && c.Length > 1)
                c = c.Substring(0, c.Length - 1);
            return c.ToLowerInvariant();
        }

        private static string StripCitySuffix(string city)
        {
            if (String.IsNullOrWhiteSpace(city)) return "";
            string c = city.Trim();
            if (c.EndsWith("市", StringComparison.Ordinal) && c.Length > 1)
                return c.Substring(0, c.Length - 1);
            return c;
        }

        private static Dictionary<string, object> FirstDict(object listObj)
        {
            IEnumerable items = listObj as IEnumerable;
            if (items == null) return null;
            foreach (object item in items)
            {
                Dictionary<string, object> d = item as Dictionary<string, object>;
                if (d != null) return d;
            }
            return null;
        }

        private static string ReadStr(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
                return Convert.ToString(v, CultureInfo.InvariantCulture).Trim();
            return "";
        }
    }
}
