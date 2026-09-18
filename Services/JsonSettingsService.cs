using System;
using System.IO;
using System.Text.Json;
using playroom.Models;

namespace playroom.Services;

/// <summary>
/// Stores preferences that belong to this installation of the app.
/// </summary>
public sealed class JsonSettingsService
{
    private const string SettingsFileName = "settings.json";
    private const string AppFolderName = "playroom";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _settingsPath;

    public JsonSettingsService()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName,
            SettingsFileName))
    {
    }

    // Keeping the path injectable makes this class easy to test without using a real profile folder.
    internal JsonSettingsService(string settingsPath)
    {
        _settingsPath = settingsPath;
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new AppSettings();
            }

            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath))
                ?? new AppSettings();
        }
        catch (IOException)
        {
            return new AppSettings();
        }
        catch (UnauthorizedAccessException)
        {
            return new AppSettings();
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(_settingsPath);

        if (string.IsNullOrEmpty(directory))
        {
            throw new InvalidOperationException("The settings path must include a directory.");
        }

        Directory.CreateDirectory(directory);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, SerializerOptions));
    }
}
