using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace DirectCast;

enum CastMode { Automatic, UltraLowLatency, Balanced, HighQuality, BatterySaver }

sealed class TrustedPhone
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Key { get; set; } = ""; // DPAPI-protected, base64
    [System.Text.Json.Serialization.JsonIgnore] public bool Temporary { get; set; }
}

sealed class Settings
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PairDeck");
    static readonly string Old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DirectCast", "settings.json"); // the app's name before 5.0
    static readonly string File_ = Path.Combine(Dir, "settings.json");

    public string PcId { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    public string NetNumber { get; set; } = RandomNumberGenerator.GetInt32(100, 1000).ToString();
    public CastMode Mode { get; set; } = CastMode.Automatic;
    public int Resolution { get; set; } = -1; // -1 = from mode, 0 = native, otherwise the short side
    public int Fps { get; set; }              // 0 = from mode
    public bool H265 { get; set; }
    public bool Audio { get; set; } = true;
    public double Volume { get; set; } = 1;
    public bool ClipboardSync { get; set; }
    public bool RememberDevices { get; set; } = true;
    public string CablePhone { get; set; } = ""; // the only phone PairDeck may reach by wireless debugging
    public string Theme { get; set; } = "System";
    public Dictionary<string, string> Shortcuts { get; set; } = DefaultShortcuts();
    public List<TrustedPhone> Phones { get; set; } = [];

    public static Dictionary<string, string> DefaultShortcuts() => new()
    { ["Home"] = "F2", ["Back"] = "F3", ["Recents"] = "F4", ["Reconnect"] = "F5", ["FullScreen"] = "F11" };

    /// <summary>Copies the settings and paired phones saved before the rename, once. The old file is left alone.</summary>
    internal static void BringOver(string old, string now)
    {
        if (File.Exists(now) || !File.Exists(old)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(now)!);
        File.Copy(old, now);
    }

    public static Settings Load()
    {
        try
        {
            BringOver(Old, File_);
            if (File.Exists(File_))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_))!;
                foreach (var (k, v) in DefaultShortcuts()) s.Shortcuts.TryAdd(k, v);
                return s;
            }
        }
        catch (Exception e)
        {
            Log.Write("settings unreadable, keeping a copy: " + e.Message);
            try { File.Copy(File_, File_ + ".bad", true); } catch (IOException) { }
        }
        var n = new Settings();
        n.Save();
        return n;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var tmp = File_ + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Persistent()));
            File.Move(tmp, File_, true);
        }
        catch (Exception e) { Log.Write("settings not saved: " + e.Message); }
    }

    Settings Persistent()
    {
        var c = (Settings)MemberwiseClone();
        c.Phones = Phones.Where(p => !p.Temporary).ToList();
        return c;
    }

    public string? SecretFor(byte[] phoneId)
    {
        var p = Phones.Find(x => x.Id == Convert.ToHexString(phoneId));
        if (p == null) return null;
        try { return Convert.ToHexString(ProtectedData.Unprotect(Convert.FromBase64String(p.Key), null, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { return null; }
    }

    public byte[] Trust(byte[] phoneId, string name)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var id = Convert.ToHexString(phoneId);
        Phones.RemoveAll(x => x.Id == id);
        Phones.Add(new() { Id = id, Name = name, Key = Convert.ToBase64String(ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser)), Temporary = !RememberDevices });
        Save();
        return key;
    }

    /// <summary>Turns the chosen mode and overrides into encoder limits. shortSide 0 = native.</summary>
    public (int ShortSide, int Fps, int MaxKbps, bool Adaptive) Resolve()
    {
        var (s, f, k, a) = Mode switch
        {
            CastMode.UltraLowLatency => (720, 60, 8000, true),
            CastMode.Balanced => (1080, 60, 10000, true),
            CastMode.HighQuality => (0, 60, 24000, false),
            CastMode.BatterySaver => (480, 30, 2000, true),
            _ => (1080, 60, 14000, true)
        };
        return (Resolution < 0 ? s : Resolution, Fps == 0 ? f : Fps, k, a);
    }
}

/// <summary>Local diagnostic log. Never receives typed text, clipboard contents, codes or keys.</summary>
static class Log
{
    static readonly object L = new();
    public static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PairDeck", "log.txt");

    public static void Write(string m)
    {
        lock (L)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 1 << 20) File.Move(FilePath, FilePath + ".old", true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {m}\r\n");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
