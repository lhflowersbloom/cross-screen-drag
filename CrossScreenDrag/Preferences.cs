using System.Text.Json;
using Microsoft.Win32;

namespace CrossScreenDrag;

internal sealed record Preferences
{
    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CrossScreenDrag");
    private static readonly string FileName = Path.Combine(Folder, "settings.json");
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "SeamDrag";
    private const string LegacyRunName = "CrossScreenDrag";

    public double OffsetMm { get; init; }
    public double GapMm { get; init; }
    public bool Animate { get; init; } = true;
    public string[] Excluded { get; init; } = [];

    internal static string[] Normalize(IEnumerable<string> names) => names
        .Select(name => name?.Trim() ?? "")
        .Select(name => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name)
        .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static Preferences Load()
    {
        if (!File.Exists(FileName)) return new();
        try
        {
            var p = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FileName)) ?? new();
            return p with { OffsetMm = Math.Clamp(p.OffsetMm, -60, 60), GapMm = Math.Clamp(p.GapMm, 0, 40), Excluded = Normalize(p.Excluded ?? []) };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.WriteLine($"配置读取失败，使用默认值：{ex.Message}");
            return new();
        }
    }

    internal void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FileName + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(FileName + ".tmp", FileName, true);
    }

    internal static bool Startup
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is string || key?.GetValue(LegacyRunName) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value)
            {
                key.SetValue(RunName, $"\"{Program.Executable}\" --tray");
                key.DeleteValue(LegacyRunName, false);
            }
            else
            {
                key.DeleteValue(RunName, false);
                key.DeleteValue(LegacyRunName, false);
            }
        }
    }

    internal static void RefreshStartupPathIfEnabled()
    {
        if (Path.GetFileNameWithoutExtension(Program.Executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return;
        using var readKey = Registry.CurrentUser.OpenSubKey(RunKey);
        if (readKey == null) return;
        bool hasNew = readKey.GetValue(RunName) is string;
        bool hasLegacy = readKey.GetValue(LegacyRunName) is string;
        if (!hasNew && !hasLegacy) return;
        string expected = $"\"{Program.Executable}\" --tray";
        if (readKey.GetValue(RunName) as string != expected || readKey.GetValue(LegacyRunName) != null)
        {
            using var writeKey = Registry.CurrentUser.CreateSubKey(RunKey);
            writeKey.SetValue(RunName, expected);
            writeKey.DeleteValue(LegacyRunName, false);
        }
    }
}
