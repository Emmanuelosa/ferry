using System.Text.Json;

namespace Ferry.Core;

public sealed class Settings
{
    public string DeviceName { get; set; } = Names.Clean(Environment.MachineName);
    public string SaveFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Ferry");
    public string Theme { get; set; } = "dark";
    /// <summary>Device ID to name, for devices whose files are accepted without asking.</summary>
    public Dictionary<string, string> Trusted { get; set; } = [];
    /// <summary>Addresses the user typed in, tried again at each start.</summary>
    public List<string> Addresses { get; set; } = [];

    public static T Read<T>(string path) where T : new()
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonSerializerOptions.Web) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public static void Write<T>(string path, T value)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
        File.Move(temp, path, overwrite: true);
    }
}
