using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentStart;

internal static class Storage
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Portable: always ./data next to the exe. There is deliberately no fallback to %AppData%, which would silently split the settings from
    /// the application folder; when ./data cannot be written <see cref="WriteError"/> says why and startup reports it.
    /// </summary>
    public static string DataDir { get; private set; } = Path.Combine(AppContext.BaseDirectory, "data");

    /// <summary>Null when <see cref="DataDir"/> is writable; otherwise a message for the user.</summary>
    public static string? WriteError { get; private set; } = CheckWritable(DataDir);

    /// <summary>Test hook: redirect all persistence to another directory.</summary>
    internal static void UseDirectory(string path)
    {
        Directory.CreateDirectory(path);
        DataDir = path;
        WriteError = null;
    }

    private static string? CheckWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".w");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return null;
        }
        catch (Exception ex)
        {
            return "FluentStart keeps all of its settings and data in a \"data\" folder next to FluentStart.exe, but it cannot write to:\n\n"
                 + dir + "\n\n" + ex.Message
                 + "\n\nMove the FluentStart folder to a location you can write to (for example a folder on another drive) and start it again.";
        }
    }

    public static T? Load<T>(string file) where T : class
    {
        try
        {
            string p = Path.Combine(DataDir, file);
            return File.Exists(p) ? JsonSerializer.Deserialize<T>(File.ReadAllText(p), Options) : null;
        }
        catch (Exception ex) { Log.Warn("Load failed: " + file, ex); return null; }
    }

    /// <summary>Reads a JSON file from an arbitrary path (used by import).</summary>
    public static T? LoadFrom<T>(string fullPath) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(fullPath), Options); }
        catch (Exception ex) { Log.Warn("LoadFrom failed: " + fullPath, ex); return null; }
    }

    /// <summary>Writes JSON to an arbitrary path (used by export).</summary>
    public static bool SaveTo<T>(string fullPath, T value)
    {
        try { File.WriteAllText(fullPath, JsonSerializer.Serialize(value, Options)); return true; }
        catch (Exception ex) { Log.Warn("SaveTo failed: " + fullPath, ex); return false; }
    }

    public static void Save<T>(string file, T value)
    {
        try
        {
            string p = Path.Combine(DataDir, file);
            string tmp = p + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
            File.Move(tmp, p, true);
        }
        catch (Exception ex) { Log.Warn("Save failed: " + file, ex); }
    }
}
