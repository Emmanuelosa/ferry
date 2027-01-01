namespace Ferry.Core;

/// <summary>Makes names that came from another device safe to show and to write to disk.</summary>
public static class Names
{
    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    public static string Clean(string? name)
    {
        var text = new string([.. (name ?? "").Where(c => !char.IsControl(c)
            && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]).Trim();
        if (text.Length > 40) text = text[..40];
        return text.Length == 0 ? "Unnamed PC" : text;
    }

    /// <summary>One path segment that is valid on Windows and can't climb out of its folder.</summary>
    public static string Segment(string raw)
    {
        var text = new string([.. raw.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c)]).TrimEnd('.', ' ').TrimStart(' ');
        if (text.Length > 200)
        {
            var ext = Path.GetExtension(text);
            if (ext.Length > 20) ext = "";
            text = text[..(200 - ext.Length)] + ext;
        }
        if (text.Length == 0) return "_";
        return Reserved.Contains(text.Split('.')[0].TrimEnd()) ? "_" + text : text;
    }

    public static string[] Segments(string relative)
    {
        var parts = relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Select(Segment).ToArray();
        return parts.Length == 0 ? ["_"] : parts;
    }

    /// <summary>"photo.jpg", then "photo (2).jpg", and so on, until nothing has that name.</summary>
    public static string Unique(string path)
    {
        if (!Path.Exists(path)) return path;
        var folder = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            var next = Path.Combine(folder, $"{stem} ({n}){ext}");
            if (!Path.Exists(next)) return next;
        }
    }
}
