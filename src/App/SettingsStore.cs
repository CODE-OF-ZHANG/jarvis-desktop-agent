using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace DesktopAssistant
{
    public sealed class AssistantSettings
    {
        public int Version { get; set; }
        public string WakeMode { get; set; }
        public string TextHotkey { get; set; }
        public string BriefingTime { get; set; }
        public bool ReadPrivateAloud { get; set; }
        public bool AllowPrivateCloudSpeech { get; set; }
        public string Hotkey { get; set; }
        public string StopHotkey { get; set; }
        public string PythonPath { get; set; }
        public string MiniMaxApiBase { get; set; }
        public string TtsModel { get; set; }
        public string VoiceId { get; set; }
        public double VoiceSpeed { get; set; }
        public double VoiceVol { get; set; }
        public int VoicePitch { get; set; }
        public string VoiceEmotion { get; set; }
        public string VoiceDesignPrompt { get; set; }
        public string VoiceDesignPreviewText { get; set; }
        public string VisionApiBase { get; set; }
        public string VisionModel { get; set; }
        public int ResumeDelayMs { get; set; }
        public List<string> WakeWords { get; set; }
        public string Persona { get; set; }
        public string ChatModel { get; set; }
        public string DefaultCity { get; set; }
        public string AmapMcpUrl { get; set; }
        public int WeatherRefreshMinutes { get; set; }
        public int SedentaryMinutes { get; set; }
        public bool EyeCareEnabled { get; set; }
        public int EyeCareMinutes { get; set; }
        public bool RemindersEnabled { get; set; }
        public bool EnableSoundEffects { get; set; }
        public bool MuteTts { get; set; }
        public bool FallbackSystemTts { get; set; }
        public string LastHolidayNotifyDate { get; set; }
        public bool EnableL2ScreenExplain { get; set; }
        public string ScreenExplainHotkey { get; set; }
        public bool EnableL2ActionAgent { get; set; }
        public string L2ActionBackend { get; set; }
        public string FreefallExecutablePath { get; set; }
        public string FreefallEndpointUrl { get; set; }
        public string FreefallProviderSpec { get; set; }
        public string FreefallMusicProviderSpec { get; set; }
        public string FreefallMusicApiBase { get; set; }
        public int FreefallMaxTurns { get; set; }
        public int FreefallIdleTimeoutSeconds { get; set; }
        public Dictionary<string, string> AppHotkeys { get; set; }

        public AssistantSettings()
        {
            Version = 1;
            WakeMode = "hotkey";
            TextHotkey = "Ctrl+Alt+Space";
            BriefingTime = "";
            Hotkey = "Ctrl+Alt+J";
            StopHotkey = "Ctrl+Alt+X";
            PythonPath = AssistantPaths.DetectDefaultPythonPath();
            MiniMaxApiBase = "https://api.minimax.cn/v1";
            TtsModel = "speech-2.8-hd";
            VoiceId = "";
            VoiceSpeed = 0.96;
            VoiceVol = 1.0;
            VoicePitch = 0;
            VoiceEmotion = "calm";
            VoiceDesignPrompt = "清冷、慵懒、略带高傲与微弱气声的年轻女性声线，普通话标准，语速从容不迫，咬字轻柔而有压迫感，带有一丝淡淡的戏谑与疏离感，音色通透干净。";
            VoiceDesignPreviewText = "嗯，我在。这么点小事也要特意叫我出来吗？说吧，今天又想让我帮你做什么。";
            VisionApiBase = "https://api.minimax.cn/v1";
            VisionModel = "MiniMax-M3.1-Flash";
            ResumeDelayMs = 250;
            WakeWords = new List<string> { "嘿贾维斯", "嗨贾维斯", "你好贾维斯", "贾维斯" };
            Persona = "tomie";
            ChatModel = "MiniMax-M3.1-Flash";
            DefaultCity = "杭州";
            AmapMcpUrl = "";
            WeatherRefreshMinutes = 30;
            SedentaryMinutes = 90;
            EyeCareEnabled = false;
            EyeCareMinutes = 45;
            RemindersEnabled = true;
            EnableSoundEffects = true;
            MuteTts = false;
            FallbackSystemTts = false;
            LastHolidayNotifyDate = "";
            EnableL2ScreenExplain = true;
            ScreenExplainHotkey = "Ctrl+Alt+K";
            EnableL2ActionAgent = true;
            L2ActionBackend = "auto";
            FreefallExecutablePath = "";
            FreefallEndpointUrl = "";
            FreefallProviderSpec = "openai-compatible:MiniMax-M3.1-Flash";
            FreefallMusicProviderSpec = "";
            FreefallMusicApiBase = "";
            FreefallMaxTurns = 10;
            FreefallIdleTimeoutSeconds = 180;
            AppHotkeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "微信", "Ctrl+Alt+W" }
            };
        }
    }

    public sealed class SettingsLoadResult
    {
        public AssistantSettings Settings { get; set; }
        public bool LoadedWithCorruption { get; set; }
        public bool FileExisted { get; set; }
        public string Message { get; set; }

        public SettingsLoadResult()
        {
            Settings = new AssistantSettings();
            Message = "";
        }
    }

    public sealed class SettingsSaveResult
    {
        public bool Saved { get; set; }
        public string ErrorMessage { get; set; }

        public SettingsSaveResult()
        {
            ErrorMessage = "";
        }
    }

    public sealed class SecretPayload
    {
        public string MiniMaxApiKey { get; set; }
        public string VisionApiKey { get; set; }
        public string MusicVisionApiKey { get; set; }
        public string AmapApiKey { get; set; }

        public SecretPayload()
        {
            MiniMaxApiKey = "";
            VisionApiKey = "";
            MusicVisionApiKey = "";
            AmapApiKey = "";
        }
    }

    public sealed class SettingsStore
    {
        private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("DesktopAssistant.Secrets.v1");

        public readonly string DataDirectory;
        public readonly string ConfigPath;
        public readonly string SecretPath;
        public readonly string AliasesPath;
        public readonly string RemindersPath;
        public readonly string VoiceCacheDirectory;

        private readonly JavaScriptSerializer serializer;
        private bool corruptedOriginalPreserved;

        public SettingsStore(string dataDirectory)
        {
            if (String.IsNullOrWhiteSpace(dataDirectory))
                dataDirectory = DefaultDataDirectory();

            AssistantPaths.RequireWritable(dataDirectory);
            DataDirectory = Path.GetFullPath(dataDirectory);
            ConfigPath = Path.Combine(DataDirectory, "settings.json");
            SecretPath = Path.Combine(DataDirectory, "secret.bin");
            AliasesPath = Path.Combine(DataDirectory, "app_aliases.json");
            RemindersPath = Path.Combine(DataDirectory, "reminders.json");
            VoiceCacheDirectory = Path.Combine(DataDirectory, "voice_cache");
            serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = 16 * 1024 * 1024;
        }

        public static string DefaultDataDirectory()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DesktopAssistant");
        }

        public string WeatherCachePath { get { return Path.Combine(DataDirectory, "weather_cache.json"); } }

        public SettingsLoadResult Load()
        {
            SettingsLoadResult result = new SettingsLoadResult();
            corruptedOriginalPreserved = false;

            if (!File.Exists(ConfigPath))
            {
                result.Settings = new AssistantSettings();
                result.FileExisted = false;
                return result;
            }

            result.FileExisted = true;
            try
            {
                string raw = File.ReadAllText(ConfigPath, Encoding.UTF8);
                if (String.IsNullOrWhiteSpace(raw))
                {
                    corruptedOriginalPreserved = true;
                    result.LoadedWithCorruption = true;
                    result.Message = "配置文件为空，已保留原文件并使用默认设置";
                    result.Settings = new AssistantSettings();
                    return result;
                }
                AssistantSettings parsed = serializer.Deserialize<AssistantSettings>(raw);
                if (parsed == null)
                {
                    corruptedOriginalPreserved = true;
                    result.LoadedWithCorruption = true;
                    result.Message = "配置文件格式异常，已保留原文件并使用默认设置";
                    result.Settings = new AssistantSettings();
                    return result;
                }
                Normalize(parsed);
                result.Settings = parsed;
                return result;
            }
            catch (Exception ex)
            {
                corruptedOriginalPreserved = true;
                result.LoadedWithCorruption = true;
                result.Message = "读取配置失败（已保留原文件，本次使用默认设置）：" + ex.Message;
                result.Settings = new AssistantSettings();
                return result;
            }
        }

        public SettingsSaveResult Save(AssistantSettings settings)
        {
            SettingsSaveResult result = new SettingsSaveResult();
            if (settings == null)
            {
                result.ErrorMessage = "设置对象为空";
                return result;
            }

            if (corruptedOriginalPreserved)
            {
                result.ErrorMessage = "原配置文件已损坏并被保留，请修复或移除后再保存";
                return result;
            }

            try
            {
                Normalize(settings);
                string json = FormatJson(serializer.Serialize(settings));
                WriteAllTextAtomic(ConfigPath, json);
                result.Saved = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Saved = false;
                result.ErrorMessage = "保存配置失败：" + ex.Message;
                return result;
            }
        }

        public SecretPayload LoadSecrets()
        {
            SecretPayload payload = new SecretPayload();
            if (File.Exists(SecretPath))
            {
                byte[] encrypted = File.ReadAllBytes(SecretPath);
                if (encrypted.Length > 0)
                {
                    byte[] plain = ProtectedData.Unprotect(encrypted, DpapiEntropy, DataProtectionScope.CurrentUser);
                    string json = Encoding.UTF8.GetString(plain);
                    SecretPayload parsed = serializer.Deserialize<SecretPayload>(json);
                    if (parsed != null)
                    {
                        payload.MiniMaxApiKey = parsed.MiniMaxApiKey ?? "";
                        payload.VisionApiKey = parsed.VisionApiKey ?? "";
                        payload.MusicVisionApiKey = parsed.MusicVisionApiKey ?? "";
                        payload.AmapApiKey = parsed.AmapApiKey ?? "";
                    }
                }
            }
            return payload;
        }

        public void SaveSecrets(SecretPayload payload)
        {
            if (payload == null) throw new ArgumentNullException("payload");
            AssistantPaths.RequireWritable(DataDirectory);
            Directory.CreateDirectory(DataDirectory);
            string json = serializer.Serialize(payload);
            byte[] plain = Encoding.UTF8.GetBytes(json);
            byte[] encrypted = ProtectedData.Protect(plain, DpapiEntropy, DataProtectionScope.CurrentUser);
            WriteAllBytesAtomic(SecretPath, encrypted);
        }

        public string ResolveMiniMaxApiKey()
        {
            string envKey = Environment.GetEnvironmentVariable("MINIMAX_API_KEY");
            if (!String.IsNullOrWhiteSpace(envKey)) return envKey.Trim();
            try
            {
                SecretPayload s = LoadSecrets();
                if (!String.IsNullOrWhiteSpace(s.MiniMaxApiKey)) return s.MiniMaxApiKey.Trim();
            }
            catch
            {
            }
            return "";
        }

        public string ResolveVisionApiKey()
        {
            string envKey = Environment.GetEnvironmentVariable("VISION_API_KEY");
            if (!String.IsNullOrWhiteSpace(envKey)) return envKey.Trim();
            try
            {
                SecretPayload s = LoadSecrets();
                if (!String.IsNullOrWhiteSpace(s.VisionApiKey)) return s.VisionApiKey.Trim();
            }
            catch
            {
            }
            return ResolveMiniMaxApiKey();
        }

        public string ResolveMusicVisionApiKey()
        {
            string envKey = Environment.GetEnvironmentVariable("MUSIC_VISION_API_KEY");
            if (!String.IsNullOrWhiteSpace(envKey)) return envKey.Trim();
            try
            {
                SecretPayload s = LoadSecrets();
                if (!String.IsNullOrWhiteSpace(s.MusicVisionApiKey)) return s.MusicVisionApiKey.Trim();
            }
            catch
            {
            }
            return ResolveVisionApiKey();
        }

        public string ResolveAmapApiKey()
        {
            string envKey = Environment.GetEnvironmentVariable("AMAP_API_KEY");
            if (!String.IsNullOrWhiteSpace(envKey)) return envKey.Trim();
            try
            {
                SecretPayload s = LoadSecrets();
                if (!String.IsNullOrWhiteSpace(s.AmapApiKey)) return s.AmapApiKey.Trim();
            }
            catch
            {
            }
            return "";
        }

        public static string MaskKey(string key)
        {
            if (String.IsNullOrWhiteSpace(key)) return "(未配置)";
            string trimmed = key.Trim();
            if (trimmed.Length <= 10) return "****";
            return trimmed.Substring(0, 6) + "..." + trimmed.Substring(trimmed.Length - 4);
        }

        public static void Normalize(AssistantSettings s)
        {
            AssistantSettings defaults = new AssistantSettings();
            if (s.Version <= 0) s.Version = 1;
            if (String.IsNullOrWhiteSpace(s.WakeMode)) s.WakeMode = defaults.WakeMode;
            string mode = s.WakeMode.Trim().ToLowerInvariant();
            if (mode != "voice" && mode != "hotkey" && mode != "off") mode = "voice";
            s.WakeMode = mode;

            if (String.IsNullOrWhiteSpace(s.TextHotkey)) s.TextHotkey = defaults.TextHotkey;
            if (String.IsNullOrWhiteSpace(s.Hotkey)) s.Hotkey = defaults.Hotkey;
            if (String.IsNullOrWhiteSpace(s.StopHotkey)) s.StopHotkey = defaults.StopHotkey;
            if (String.IsNullOrWhiteSpace(s.PythonPath)) s.PythonPath = defaults.PythonPath;
            if (String.IsNullOrWhiteSpace(s.MiniMaxApiBase)) s.MiniMaxApiBase = defaults.MiniMaxApiBase;
            s.MiniMaxApiBase = s.MiniMaxApiBase.Trim().TrimEnd('/');
            if (String.IsNullOrWhiteSpace(s.TtsModel)) s.TtsModel = defaults.TtsModel;
            if (s.VoiceId == null) s.VoiceId = "";
            if (double.IsNaN(s.VoiceSpeed) || s.VoiceSpeed < 0.5 || s.VoiceSpeed > 2.0) s.VoiceSpeed = defaults.VoiceSpeed;
            if (double.IsNaN(s.VoiceVol) || s.VoiceVol <= 0.0 || s.VoiceVol > 10.0) s.VoiceVol = defaults.VoiceVol;
            if (s.VoicePitch < -12 || s.VoicePitch > 12) s.VoicePitch = 0;
            if (String.IsNullOrWhiteSpace(s.VoiceEmotion)) s.VoiceEmotion = defaults.VoiceEmotion;
            if (String.IsNullOrWhiteSpace(s.VoiceDesignPrompt)) s.VoiceDesignPrompt = defaults.VoiceDesignPrompt;
            if (String.IsNullOrWhiteSpace(s.VoiceDesignPreviewText)) s.VoiceDesignPreviewText = defaults.VoiceDesignPreviewText;
            if (String.IsNullOrWhiteSpace(s.VisionApiBase)) s.VisionApiBase = defaults.VisionApiBase;
            s.VisionApiBase = s.VisionApiBase.Trim().TrimEnd('/');
            if (String.IsNullOrWhiteSpace(s.VisionModel)) s.VisionModel = defaults.VisionModel;
            if (s.ResumeDelayMs < 50 || s.ResumeDelayMs > 2000) s.ResumeDelayMs = defaults.ResumeDelayMs;
            if (s.WakeWords == null || s.WakeWords.Count == 0) s.WakeWords = defaults.WakeWords;

            string persona = String.IsNullOrWhiteSpace(s.Persona) ? defaults.Persona : s.Persona.Trim().ToLowerInvariant();
            if (persona != "tomie" && persona != "butler") persona = defaults.Persona;
            s.Persona = persona;

            if (String.IsNullOrWhiteSpace(s.ChatModel)) s.ChatModel = defaults.ChatModel;
            if (String.IsNullOrWhiteSpace(s.DefaultCity)) s.DefaultCity = defaults.DefaultCity;
            s.DefaultCity = s.DefaultCity.Trim();
            if (s.AmapMcpUrl == null) s.AmapMcpUrl = "";
            s.AmapMcpUrl = s.AmapMcpUrl.Trim();
            if (s.WeatherRefreshMinutes < 5 || s.WeatherRefreshMinutes > 360) s.WeatherRefreshMinutes = defaults.WeatherRefreshMinutes;
            if (s.SedentaryMinutes < 15 || s.SedentaryMinutes > 240) s.SedentaryMinutes = defaults.SedentaryMinutes;
            if (s.EyeCareMinutes < 15 || s.EyeCareMinutes > 180) s.EyeCareMinutes = defaults.EyeCareMinutes;
            if (s.LastHolidayNotifyDate == null) s.LastHolidayNotifyDate = "";
            if (String.IsNullOrWhiteSpace(s.ScreenExplainHotkey)) s.ScreenExplainHotkey = defaults.ScreenExplainHotkey;
            string backend = String.IsNullOrWhiteSpace(s.L2ActionBackend) ? defaults.L2ActionBackend : s.L2ActionBackend.Trim().ToLowerInvariant();
            if (backend != "auto" && backend != "freefall" && backend != "builtin") backend = defaults.L2ActionBackend;
            s.L2ActionBackend = backend;
            if (s.FreefallExecutablePath == null) s.FreefallExecutablePath = "";
            s.FreefallExecutablePath = s.FreefallExecutablePath.Trim();
            if (s.FreefallEndpointUrl == null) s.FreefallEndpointUrl = "";
            s.FreefallEndpointUrl = s.FreefallEndpointUrl.Trim();
            if (String.IsNullOrWhiteSpace(s.FreefallProviderSpec))
                s.FreefallProviderSpec = "openai-compatible:" + s.VisionModel;
            s.FreefallProviderSpec = s.FreefallProviderSpec.Trim();
            if (s.FreefallMusicProviderSpec == null) s.FreefallMusicProviderSpec = "";
            s.FreefallMusicProviderSpec = s.FreefallMusicProviderSpec.Trim();
            if (s.FreefallMusicApiBase == null) s.FreefallMusicApiBase = "";
            s.FreefallMusicApiBase = s.FreefallMusicApiBase.Trim().TrimEnd('/');
            if (s.FreefallMaxTurns < 2 || s.FreefallMaxTurns > 25) s.FreefallMaxTurns = defaults.FreefallMaxTurns;
            if (s.FreefallIdleTimeoutSeconds < 30 || s.FreefallIdleTimeoutSeconds > 1800) s.FreefallIdleTimeoutSeconds = defaults.FreefallIdleTimeoutSeconds;
            if (s.AppHotkeys == null)
            {
                s.AppHotkeys = new Dictionary<string, string>(defaults.AppHotkeys, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                Dictionary<string, string> normalizedHotkeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, string> kv in s.AppHotkeys)
                {
                    string k = (kv.Key ?? "").Trim();
                    string v = (kv.Value ?? "").Trim();
                    if (!String.IsNullOrEmpty(k) && !String.IsNullOrEmpty(v))
                        normalizedHotkeys[k] = v;
                }
                s.AppHotkeys = normalizedHotkeys;
            }
        }

        public static void WriteAllTextAtomic(string path, string content)
        {
            WriteAllBytesAtomic(path, new UTF8Encoding(false).GetBytes(content));
        }

        public static void WriteAllBytesAtomic(string path, byte[] bytes)
        {
            AssistantPaths.RequireWritable(path);
            string dir = Path.GetDirectoryName(path);
            if (!String.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string tmpPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush(true);
                }
                if (File.Exists(path))
                    File.Replace(tmpPath, path, null, true);
                else
                {
                    File.Move(tmpPath, path);
                }
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }

        public static string FormatJson(string json)
        {
            if (String.IsNullOrEmpty(json)) return "{}";
            StringBuilder sb = new StringBuilder(json.Length + 256);
            int indent = 0;
            bool inString = false;
            bool escape = false;
            for (int i = 0; i < json.Length; i++)
            {
                char ch = json[i];
                if (inString)
                {
                    sb.Append(ch);
                    if (escape) escape = false;
                    else if (ch == '\\') escape = true;
                    else if (ch == '"') inString = false;
                    continue;
                }

                switch (ch)
                {
                    case '"':
                        inString = true;
                        sb.Append(ch);
                        break;
                    case '{':
                    case '[':
                        sb.Append(ch);
                        if (i + 1 < json.Length && json[i + 1] != '}' && json[i + 1] != ']')
                        {
                            indent++;
                            AppendNewLine(sb, indent);
                        }
                        break;
                    case '}':
                    case ']':
                        if (i > 0 && json[i - 1] != '{' && json[i - 1] != '[')
                        {
                            indent = Math.Max(0, indent - 1);
                            AppendNewLine(sb, indent);
                        }
                        sb.Append(ch);
                        break;
                    case ',':
                        sb.Append(ch);
                        AppendNewLine(sb, indent);
                        break;
                    case ':':
                        sb.Append(": ");
                        break;
                    default:
                        if (!Char.IsWhiteSpace(ch)) sb.Append(ch);
                        break;
                }
            }
            return sb.ToString();
        }

        private static void AppendNewLine(StringBuilder sb, int indent)
        {
            sb.Append("\r\n");
            for (int i = 0; i < indent; i++) sb.Append("  ");
        }
    }
}
